using System.Globalization;
using System.Text;

namespace FanControl.MCP.Wizard;

/// <summary>
/// One measurement written continuously to a CSV file (one row per sample, one column per metric), so the data
/// survives the auto-stop after max_minutes and a FanControl restart.
/// Folder: <see cref="FolderName"/> next to the plugin (FanControl's Plugins folder: SYSTEM, Administrators and
/// TrustedInstaller may write, Users may only read). Not %ProgramData%: there every user may create folders and files,
/// so a user could redirect the SYSTEM service's writes and deletes with a junction or plant a fake "latest" file.
/// Falls back to %LocalAppData%\FanControl.MCP\measurements of the account FanControl runs as when the plugin folder is
/// not writable. Folders that are reparse points (junctions, symlinks) are refused. Only the newest <see cref="Keep"/> files are kept.
/// </summary>
internal sealed class MeasurementFile : IDisposable
{
    public const int Keep = 20;
    public const string Prefix = "measurement-";
    public const string FolderName = "FanControl.MCP.measurements";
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
        if (IsReparsePoint(directory)) throw new IOException($"{directory} is a junction or symbolic link; refusing to write there.");
        var path = System.IO.Path.Combine(directory, $"{Prefix}{started:yyyyMMdd-HHmmss}.csv");
        for (var i = 2; File.Exists(path); i++) path = System.IO.Path.Combine(directory, $"{Prefix}{started:yyyyMMdd-HHmmss}-{i}.csv");
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var writer = new StreamWriter(stream, new UTF8Encoding(true)) { AutoFlush = true };
        writer.WriteLine(Line(Fixed.Concat(columns).Select(Text)));
        Prune(directory, Keep, path);
        return new MeasurementFile(path, columns, writer);
    }

    public void Append(DateTime time, string phase, IReadOnlyDictionary<string, double> values, string? gpuLimitReason)
    {
        var cells = new List<string> { time.ToString("yyyy-MM-dd HH:mm:ss", Inv), Text(phase), Text(gpuLimitReason ?? "") };
        cells.AddRange(_columns.Select(c => values.TryGetValue(c, out var v) ? Math.Round(v, 2).ToString(Inv) : ""));
        lock (_lock) _writer?.WriteLine(Line(cells));
    }

    public void Dispose()
    {
        lock (_lock) { _writer?.Dispose(); _writer = null; }
    }

    /// <summary>
    /// <paramref name="preferred"/> (the folder next to the plugin) if it can be written and is no reparse point, else
    /// %LocalAppData%\FanControl.MCP\measurements; null when neither works (the measurement then runs in memory only).
    /// </summary>
    public static string? ResolveDirectory(string? preferred, string? fallback = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(preferred)) candidates.Add(preferred);
        candidates.Add(fallback ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanControl.MCP", "measurements"));
        foreach (var dir in candidates)
        {
            try
            {
                Directory.CreateDirectory(dir);
                if (IsReparsePoint(dir)) continue;
                var probe = System.IO.Path.Combine(dir, $".probe-{Environment.ProcessId}");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return dir;
            }
            catch { /* try the next one */ }
        }
        return null;
    }

    internal static bool IsReparsePoint(string path) =>
        (new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) != 0;

    /// <summary>Saved measurement files, newest first.</summary>
    public static List<FileInfo> List(string? directory) =>
        directory is not null && Directory.Exists(directory) && !IsReparsePoint(directory)
            ? new DirectoryInfo(directory).GetFiles(Prefix + "*.csv")
                .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(f => f.Name, StringComparer.Ordinal).ToList()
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
    public static string Find(string? directory, string file)
    {
        if (directory is null) throw new Mcp.ToolException("No measurement folder is available (neither the plugin folder nor LocalAppData is writable).");
        if (string.Equals(file.Trim(), "latest", StringComparison.OrdinalIgnoreCase))
            return List(directory).FirstOrDefault()?.FullName ?? throw new Mcp.ToolException($"No saved measurement in {directory}.");
        var name = System.IO.Path.GetFileName(file.Trim());
        var path = System.IO.Path.Combine(directory, name);
        if (name.Length == 0 || !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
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
            rows.Add((time, Untext(cells[pi]), values, gpu is null ? null : Untext(gpu)));
        }
        return rows;
    }

    /// <summary>
    /// A text cell: line breaks and other control characters become spaces (a row stays one line), and a leading
    /// = + - @ gets an apostrophe so spreadsheet programs do not run it as a formula (CSV injection via phase labels).
    /// </summary>
    internal static string Text(string s)
    {
        var clean = new string(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        return clean.Length > 0 && "=+-@".Contains(clean[0]) ? "'" + clean : clean;
    }

    private static string Untext(string s) => s.Length > 1 && s[0] == '\'' && "=+-@".Contains(s[1]) ? s[1..] : s;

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
