using System.Globalization;
using System.Text;

namespace FanControl.MCP.Wizard;

/// <summary>
/// One measurement written continuously to a CSV file (one row per sample, one column per metric), so the data
/// survives the auto-stop after max_minutes and a FanControl restart.
/// Folder: %ProgramData%\FanControl.MCP\measurements. FanControl usually runs elevated or as the SYSTEM service; files
/// it creates there inherit read access for all users, so the user can open them. Falls back to
/// %LocalAppData%\FanControl.MCP\measurements when ProgramData is not writable. Only the newest <see cref="Keep"/> files are kept.
/// </summary>
internal sealed class MeasurementFile : IDisposable
{
    public const int Keep = 20;
    public const string Prefix = "measurement-";
    private static readonly string[] Fixed = ["time", "phase", "gpu_limit_reason"];
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly object _lock = new();
    private readonly IReadOnlyList<string> _columns;
    private StreamWriter? _writer;

    public string Path { get; }

    private MeasurementFile(string path, IReadOnlyList<string> columns, StreamWriter writer)
    {
        Path = path;
        _columns = columns;
        _writer = writer;
    }

    /// <summary>Creates a new file with the given metric columns and prunes old files.</summary>
    public static MeasurementFile Create(string directory, IReadOnlyList<string> columns, DateTime started)
    {
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, $"{Prefix}{started:yyyyMMdd-HHmmss}.csv");
        for (var i = 2; File.Exists(path); i++) path = System.IO.Path.Combine(directory, $"{Prefix}{started:yyyyMMdd-HHmmss}-{i}.csv");
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var writer = new StreamWriter(stream, new UTF8Encoding(true)) { AutoFlush = true };
        writer.WriteLine(Line(Fixed.Concat(columns)));
        Prune(directory, Keep, path);
        return new MeasurementFile(path, columns, writer);
    }

    public void Append(DateTime time, string phase, IReadOnlyDictionary<string, double> values, string? gpuLimitReason)
    {
        var cells = new List<string> { time.ToString("yyyy-MM-dd HH:mm:ss", Inv), phase, gpuLimitReason ?? "" };
        cells.AddRange(_columns.Select(c => values.TryGetValue(c, out var v) ? Math.Round(v, 2).ToString(Inv) : ""));
        lock (_lock) _writer?.WriteLine(Line(cells));
    }

    public void Dispose()
    {
        lock (_lock) { _writer?.Dispose(); _writer = null; }
    }

    /// <summary>%ProgramData%\FanControl.MCP\measurements if writable, else %LocalAppData%\FanControl.MCP\measurements.</summary>
    public static string ResolveDirectory()
    {
        foreach (var root in new[] { Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.LocalApplicationData })
        {
            try
            {
                var dir = System.IO.Path.Combine(Environment.GetFolderPath(root), "FanControl.MCP", "measurements");
                Directory.CreateDirectory(dir);
                var probe = System.IO.Path.Combine(dir, $".probe-{Environment.ProcessId}");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return dir;
            }
            catch { /* try the next one */ }
        }
        return System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FanControl.MCP", "measurements");
    }

    /// <summary>Saved measurement files, newest first.</summary>
    public static List<FileInfo> List(string directory) =>
        Directory.Exists(directory)
            ? new DirectoryInfo(directory).GetFiles(Prefix + "*.csv").OrderByDescending(f => f.Name, StringComparer.Ordinal).ToList()
            : [];

    /// <summary>Deletes all but the newest <paramref name="keep"/> files (never <paramref name="except"/>).</summary>
    public static void Prune(string directory, int keep, string? except = null)
    {
        foreach (var f in List(directory).Skip(keep))
        {
            if (except is not null && string.Equals(f.FullName, System.IO.Path.GetFullPath(except), StringComparison.OrdinalIgnoreCase)) continue;
            try { f.Delete(); } catch { /* in use or no permission: keep it */ }
        }
    }

    /// <summary>Resolves "latest", a file name or a full path to a file inside <paramref name="directory"/>.</summary>
    public static string Find(string directory, string file)
    {
        if (string.Equals(file.Trim(), "latest", StringComparison.OrdinalIgnoreCase))
            return List(directory).FirstOrDefault()?.FullName ?? throw new Mcp.ToolException($"No saved measurement in {directory}.");
        var name = System.IO.Path.GetFileName(file.Trim());
        var path = System.IO.Path.Combine(directory, name);
        if (name.Length == 0 || !File.Exists(path))
        {
            var saved = List(directory).Take(5).Select(f => f.Name).ToList();
            throw new Mcp.ToolException($"Measurement file '{file}' not found in {directory}." +
                                        (saved.Count > 0 ? $" Newest: {string.Join(", ", saved)}" : ""));
        }
        return path;
    }

    /// <summary>Reads a measurement CSV back into samples (time, phase, values, GPU limit reason).</summary>
    public static List<(DateTime Time, string Phase, Dictionary<string, double> Values, string? GpuThrottle)> Read(string path)
    {
        var rows = new List<(DateTime, string, Dictionary<string, double>, string?)>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        var header = reader.ReadLine() is { } h ? Split(h) : throw new Mcp.ToolException($"{path} is empty.");
        int Col(string name) => header.FindIndex(c => c == name);
        int ti = Col("time"), pi = Col("phase"), gi = Col("gpu_limit_reason");
        if (ti < 0 || pi < 0) throw new Mcp.ToolException($"{path} is not a measurement file (no time/phase column).");
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            var cells = Split(line);
            if (cells.Count <= Math.Max(ti, pi)) continue; // a row cut short while it was being written
            if (!DateTime.TryParseExact(cells[ti], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out var time)) continue;
            var values = new Dictionary<string, double>();
            for (var i = 0; i < header.Count && i < cells.Count; i++)
                if (i != ti && i != pi && i != gi && double.TryParse(cells[i], NumberStyles.Float, Inv, out var v)) values[header[i]] = v;
            var gpu = gi >= 0 && gi < cells.Count && cells[gi].Length > 0 ? cells[gi] : null;
            rows.Add((time, cells[pi], values, gpu));
        }
        return rows;
    }

    internal static string Line(IEnumerable<string> cells) => string.Join(",", cells.Select(Quote));

    private static string Quote(string s) =>
        s.IndexOfAny([',', '"', '\n', '\r']) >= 0 || s.StartsWith(' ') || s.EndsWith(' ') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    internal static List<string> Split(string line)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { cells.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        cells.Add(sb.ToString());
        return cells;
    }
}
