using System.Text.Json.Nodes;
using FanControl.MCP.Engine;
using FanControl.MCP.Mcp;
using FanControl.MCP.Wizard;
using FanControl.Plugins;

namespace FanControl.MCP;

/// <summary>
/// FanControl plugin entry point. FanControl discovers it by reflection in "Plugins\FanControl.MCP.dll",
/// injects <see cref="IPluginLogger"/> through the constructor and drives the
/// Initialize → Load → (Update…) → Close life-cycle, possibly several times (refresh).
/// </summary>
public sealed class McpPlugin : IPlugin3, IEngineProvider
{
    private readonly IPluginLogger? _logger;
    private readonly IPluginDialog? _dialog;
    private UpdateChecker? _updates;
    private readonly object _sync = new();
    private PluginSettings? _settings;
    private List<VirtualSensor> _virtualSensors = [];
    private HttpServer? _server;
    private EngineBridge? _engine;
    private DateTime _lastLocateAttempt = DateTime.MinValue;
    private string _locateError = "not searched yet";
    private WizardContext? _wizard;
    private DateTime _nextStartAttemptUtc = DateTime.MinValue;
    private TimeSpan _startRetryDelay = TimeSpan.FromSeconds(2);
    private string? _lastStartError;
    private volatile bool _loaded;

    public McpPlugin(IPluginLogger logger)
    {
        _logger = logger;
    }

    /// <summary>Desktop app: FanControl also injects its message dialog (used for the update notice when Windows notifications fail).</summary>
    public McpPlugin(IPluginLogger logger, IPluginDialog dialog)
    {
        _logger = logger;
        _dialog = dialog;
    }

    /// <summary>Used by tests and by FanControl versions that do not inject a logger.</summary>
    public McpPlugin()
    {
    }

    public string Name => "MCP Server";

    /// <inheritdoc />
    /// <remarks>Raised by FanControl's contract only; the plugin itself never requests a refresh.
    /// FanControl's subscription to this event is also how the plugin finds the engine.</remarks>
    public event Action? RefreshRequested;

    public string Mode => EngineLocator.GetWpfApplication() is null ? "service" : "desktop";

    JsonObject? IEngineProvider.UpdateStatus => _updates?.ToJson();

    public void Initialize()
    {
        var dir = Path.GetDirectoryName(typeof(McpPlugin).Assembly.Location) ?? AppContext.BaseDirectory;
        _settings = PluginSettings.Load(dir, Log);
        _virtualSensors = Enumerable.Range(1, _settings.VirtualSensorCount).Select(i => new VirtualSensor(i)).ToList();
        if (_settings.CheckForUpdates && _updates is null)
        {
            var current = typeof(McpPlugin).Assembly.GetName().Version ?? new Version(0, 0, 0);
            _updates = new UpdateChecker(current, dir, Log, r => DesktopNotice.Show(
                "FanControl MCP " + r.Version.ToString(3),
                $"A new version of the FanControl MCP plugin is available (installed: {current.ToString(3)}).",
                r.Url, _dialog, Mode == "desktop", Log));
        }
    }

    public void Load(IPluginSensorsContainer container)
    {
        if (_settings is null) Initialize();
        container.TempSensors.AddRange(_virtualSensors);
        _loaded = true;
        StartServer();
        _updates?.Start(UpdateChecker.FirstCheckDelay);
    }

    public void Update()
    {
        // Values are read live from the engine on request. The only background work is retrying a failed
        // bind ("address already in use" while another process, such as a second or hung FanControl, still
        // holds the fixed port). FanControl calls Update() every tick from its control loop, so the check
        // that usually ends here takes no lock; StartServer() checks again under the lock.
        if (!_loaded || _server is not null || DateTime.UtcNow < _nextStartAttemptUtc) return;
        StartServer();
    }

    public void Close()
    {
        lock (_sync)
        {
            _loaded = false;
            _server?.Dispose();
            _server = null;
            _wizard?.Recorder.Dispose();
            _wizard = null;
            _engine = null;
            _lastLocateAttempt = DateTime.MinValue;
            _nextStartAttemptUtc = DateTime.MinValue;
            _startRetryDelay = TimeSpan.FromSeconds(2);
            _lastStartError = null;
        }
    }

    // ------------------------------------------------------------------ engine access

    EngineBridge? IEngineProvider.TryGetEngine(out string reason)
    {
        lock (_sync)
        {
            if (_engine is not null) { reason = ""; return _engine; }
            if (DateTime.UtcNow - _lastLocateAttempt < TimeSpan.FromSeconds(2)) { reason = _locateError; return null; }
            _lastLocateAttempt = DateTime.UtcNow;
            try
            {
                var engine = EngineLocator.Find([RefreshRequested, this, EngineLocator.GetWpfApplication()]);
                if (engine is null)
                {
                    _locateError = "FanControl's engine was not found in this process. If FanControl runs as a Windows service, the plugin lives in the service process; make sure FanControl has finished starting.";
                    reason = _locateError;
                    return null;
                }
                var dir = Path.GetDirectoryName(typeof(McpPlugin).Assembly.Location) ?? AppContext.BaseDirectory;
                _engine = new EngineBridge(engine, Path.Combine(dir, RestorePointStore.FileName), Log);
                reason = "";
                return _engine;
            }
            catch (Exception e)
            {
                // Typically TypeLoadException/MissingMethodException after a FanControl update changed internals.
                _locateError = $"Incompatible FanControl version ({e.GetType().Name}: {e.Message}). Virtual sensors still work.";
                Log(_locateError);
                reason = _locateError;
                return null;
            }
        }
    }

    // ------------------------------------------------------------------ server

    private void StartServer()
    {
        lock (_sync)
        {
            if (!_loaded || _server is not null || _settings is null) return;
            WizardContext? wizard = null;
            HttpServer? server = null;
            try
            {
                // Built on every attempt and kept only on success, so a failed attempt leaves nothing behind.
                var version = typeof(McpPlugin).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
                var dir = Path.GetDirectoryName(typeof(McpPlugin).Assembly.Location) ?? AppContext.BaseDirectory;
                wizard = new WizardContext(new SystemProfile(dir), new MeasurementRecorder(() => ((IEngineProvider)this).TryGetEngine(out _), Log,
                    Path.Combine(dir, MeasurementFile.FolderName))) { Log = Log };
                var tools = FanControlTools.Create(this, _settings, _virtualSensors).Concat(WizardTools.Create(this, _settings, wizard));
                var updates = _updates;
                var protocol = new McpProtocol(tools, "fancontrol-mcp", version, FanControlTools.Instructions, Log,
                    TuningSkill.Resources.Append(WizardTools.UiResource), TuningSkill.Prompts) { InstructionsNote = () => updates?.InstructionsNote() };
                server = new HttpServer(_settings.BindAddress, _settings.Port, _settings.AuthToken, protocol, Log);
                server.Start();
                _wizard = wizard;
                _server = server;
                _startRetryDelay = TimeSpan.FromSeconds(2);
                _lastStartError = null;
                Log($"MCP server listening on {server.Endpoint}");
            }
            catch (Exception e)
            {
                // Never let this escape: from Update() an exception would count as a failing backend, and
                // FanControl closes and drops a backend that keeps failing, virtual sensors included.
                server?.Dispose();
                wizard?.Recorder.Dispose();
                if (!string.Equals(_lastStartError, e.Message, StringComparison.Ordinal))
                {
                    Log($"Could not start MCP server on {_settings.BindAddress}:{_settings.Port}: {e.Message} (will retry)");
                    _lastStartError = e.Message;
                }
                _nextStartAttemptUtc = DateTime.UtcNow + _startRetryDelay;
                _startRetryDelay = TimeSpan.FromSeconds(Math.Min(60, _startRetryDelay.TotalSeconds * 2));
            }
        }
    }

    private void Log(string message)
    {
        try { _logger?.Log("[FanControl.MCP] " + message); } catch { }
        System.Diagnostics.Debug.WriteLine("[FanControl.MCP] " + message);
    }

    // Keeps the compiler from warning about the never-raised event while documenting why it exists.
    internal void RaiseRefreshRequested() => RefreshRequested?.Invoke();
}
