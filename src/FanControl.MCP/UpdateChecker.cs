using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FanControl.MCP;

/// <summary>
/// Looks up the newest published release on GitHub (shortly after start, then once a day) so the user and the AI client
/// learn about updates. Read-only: it never downloads or installs anything. Only GitHub's public API is contacted, with no
/// data but the plugin version in the User-Agent; turn it off with "checkForUpdates": false in FanControl.MCP.json.
/// A new version is announced once (log, and in the desktop app a Windows notification or FanControl dialog); get_status
/// and the MCP instructions mention it as long as it is newer than the running plugin.
/// </summary>
internal sealed class UpdateChecker : IDisposable
{
    public const string Repository = "huelsevoort/fancontrol-mcp";
    public const string StateFileName = "FanControl.MCP.update.json";
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    internal sealed record Release(Version Version, string Tag, string Url, DateTimeOffset? Published);

    private readonly Version _current;
    private readonly string? _statePath;
    private readonly Func<CancellationToken, Task<string>> _fetch;
    private readonly Action<string> _log;
    private readonly Action<Release>? _announce;
    private readonly object _lock = new();
    private Timer? _timer;
    private Release? _latest;
    private DateTime? _checkedUtc;
    private string? _error;
    private int _checking;

    public UpdateChecker(Version current, string? stateDirectory, Action<string> log, Action<Release>? announce = null,
        Func<CancellationToken, Task<string>>? fetch = null)
    {
        _current = new Version(current.Major, current.Minor, Math.Max(0, current.Build));
        _statePath = stateDirectory is null ? null : Path.Combine(stateDirectory, StateFileName);
        _log = log;
        _announce = announce;
        _fetch = fetch ?? FetchLatestJson;
    }

    /// <summary>Starts the background checks (first after <paramref name="firstDelay"/>, then every <see cref="CheckInterval"/>).</summary>
    public void Start(TimeSpan firstDelay)
    {
        lock (_lock)
        {
            _timer ??= new Timer(_ => _ = CheckAsync(), null, firstDelay, CheckInterval);
        }
    }

    /// <summary>One check; never throws. Returns the newer release, if any.</summary>
    public async Task<Release?> CheckAsync()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1) return null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var release = Parse(await _fetch(cts.Token).ConfigureAwait(false));
            Release? newer;
            lock (_lock)
            {
                _latest = release;
                _checkedUtc = DateTime.UtcNow;
                _error = null;
                newer = release.Version > _current ? release : null;
            }
            if (newer is not null && ShouldAnnounce(newer.Tag))
            {
                _log($"Update available: FanControl MCP {newer.Version.ToString(3)} (running {_current.ToString(3)}): {newer.Url}");
                try { _announce?.Invoke(newer); }
                catch (Exception e) { _log($"Update notification failed: {e.Message}"); }
            }
            return newer;
        }
        catch (Exception e)
        {
            lock (_lock) { _checkedUtc = DateTime.UtcNow; _error = e is OperationCanceledException ? "timed out" : e.Message; }
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
        }
    }

    /// <summary>For get_status.</summary>
    public JsonObject ToJson()
    {
        lock (_lock)
        {
            var o = new JsonObject
            {
                ["current"] = _current.ToString(3),
                ["latest"] = _latest?.Version.ToString(3),
                ["updateAvailable"] = _latest is not null && _latest.Version > _current,
                ["releaseUrl"] = _latest?.Url,
                ["checked"] = _checkedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            };
            if (_error is not null) o["error"] = _error;
            if (_checkedUtc is null) o["note"] = "Not checked yet (first check about a minute after FanControl starts).";
            return o;
        }
    }

    /// <summary>A sentence for the MCP instructions while a newer release exists, else null.</summary>
    public string? InstructionsNote()
    {
        lock (_lock)
        {
            if (_latest is null || _latest.Version <= _current) return null;
            return $"A newer FanControl MCP plugin version is available: {_latest.Version.ToString(3)} (running {_current.ToString(3)}), {_latest.Url}. " +
                   "Mention it to the user once, briefly; updating means replacing the plugin DLL (admin rights, FanControl restart), never do it yourself.";
        }
    }

    /// <summary>Parses GitHub's "latest release" JSON; tags look like "v1.2.0".</summary>
    internal static Release Parse(string json)
    {
        var o = JsonNode.Parse(json) as JsonObject ?? throw new FormatException("unexpected answer from GitHub");
        var tag = o["tag_name"]?.GetValue<string>() ?? throw new FormatException("no tag_name in GitHub's answer");
        var version = ParseTag(tag) ?? throw new FormatException($"tag '{tag}' is not a version");
        var url = o["html_url"]?.GetValue<string>();
        if (url is null || !url.StartsWith($"https://github.com/{Repository}/", StringComparison.OrdinalIgnoreCase))
            url = $"https://github.com/{Repository}/releases/latest";
        DateTimeOffset? published = DateTimeOffset.TryParse(o["published_at"]?.GetValue<string>(), out var p) ? p : null;
        return new Release(version, tag, url, published);
    }

    internal static Version? ParseTag(string tag)
    {
        var t = tag.Trim().TrimStart('v', 'V');
        var dash = t.IndexOfAny(['-', '+']);
        if (dash >= 0) t = t[..dash];
        if (!Version.TryParse(t.Contains('.') ? t : t + ".0", out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    /// <summary>True the first time a tag is seen as newer; remembered in the state file so restarts do not repeat it.</summary>
    private bool ShouldAnnounce(string tag)
    {
        if (_statePath is null) return true;
        try
        {
            if (File.Exists(_statePath) && JsonNode.Parse(File.ReadAllText(_statePath))?["announced"]?.GetValue<string>() == tag) return false;
            File.WriteAllText(_statePath, new JsonObject { ["announced"] = tag }.ToJsonString());
        }
        catch (Exception e)
        {
            _log($"Could not read/write {_statePath}: {e.Message}");
        }
        return true;
    }

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var v = typeof(UpdateChecker).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("FanControl.MCP", v));
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return c;
    }

    private static async Task<string> FetchLatestJson(CancellationToken ct)
    {
        using var r = await Http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", ct).ConfigureAwait(false);
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"GitHub answered {(int)r.StatusCode}");
        return await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_lock) { _timer?.Dispose(); _timer = null; }
    }
}
