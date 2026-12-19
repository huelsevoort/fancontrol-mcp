using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json.Nodes;
using FanControl.MCP.Mcp;

namespace FanControl.MCP.Wizard;

/// <summary>
/// Read-only access to HWiNFO's sensor shared memory (<c>Global\HWiNFO_SENS_SM2</c>), available while HWiNFO runs with
/// "Shared Memory Support" enabled (free version: 12 hours per activation). Gives values FanControl's backend does not have:
/// power, effective clocks, voltages, SSD/RAM temperatures, GPUs without nvidia-smi. No HWiNFO SDK or DLL is used.
/// </summary>
/// <remarks>
/// Layout (packed, little endian), as documented by HWiNFO:
/// header: u32 signature ('HWiS', 'DEAD' when inactive), u32 version, u32 revision, i64 poll time,
///         u32 sensorOffset, u32 sensorSize, u32 sensorCount, u32 readingOffset, u32 readingSize, u32 readingCount [, u32 pollingPeriod (v2+)];
/// sensor: u32 id, u32 instance, char nameOrig[128], char nameUser[128] [, utf8 nameUser[128] (v2+)];
/// reading: u32 type, u32 sensorIndex, u32 id, char labelOrig[128], char labelUser[128], char unit[16],
///          f64 value, min, max, avg [, utf8 labelUser[128], utf8 unit[16] (v2+)].
/// Elements are walked with the sizes from the header, so newer versions that append fields keep working.
/// </remarks>
internal static class HwInfoSharedMemory
{
    public const string MapName = @"Global\HWiNFO_SENS_SM2";
    public const string MutexName = @"Global\HWiNFO_SM2_MUTEX";
    public const uint Signature = 0x53695748;     // "HWiS"
    public const uint DeadSignature = 0x44414544; // "DEAD"

    internal const int HeaderSize = 44;
    internal const int SensorBaseSize = 8 + 128 + 128;               // 264
    internal const int ReadingBaseSize = 12 + 128 + 128 + 16 + 4 * 8; // 316

    public static readonly string[] TypeNames = ["none", "temperature", "voltage", "fan", "current", "power", "clock", "usage", "other"];

    public sealed record Reading(string Id, string Type, string Sensor, string Label, string Unit, double Value, double Min, double Max, double Avg)
    {
        public JsonObject ToJson() => new()
        {
            ["id"] = Id, ["type"] = Type, ["sensor"] = Sensor, ["label"] = Label, ["unit"] = Unit,
            ["value"] = Num(Value), ["min"] = Num(Min), ["max"] = Num(Max),
        };

        // NaN/Infinity are not valid JSON numbers: report them as null.
        private static JsonNode? Num(double v) => double.IsFinite(v) ? JsonValue.Create(Math.Round(v, 3)) : null;
    }

    public sealed record Snapshot(uint Version, uint Revision, DateTime? PollTime, IReadOnlyList<Reading> Readings);

    /// <summary>Opens the mapping, copies it under HWiNFO's mutex and parses it.</summary>
    public static Snapshot Read()
    {
        byte[] buffer;
        try
        {
            using var map = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            Mutex? mutex = null;
            var locked = false;
            try
            {
                if (Mutex.TryOpenExisting(MutexName, out mutex))
                    try { locked = mutex.WaitOne(200); } catch (AbandonedMutexException) { locked = true; }
                buffer = Copy(view);
            }
            finally
            {
                if (locked) mutex!.ReleaseMutex();
                mutex?.Dispose();
            }
        }
        catch (FileNotFoundException)
        {
            throw new ToolException("HWiNFO shared memory not found: start HWiNFO (sensors window or 'Sensors-only' mode) and enable " +
                                           "Settings → 'Shared Memory Support'. The free version turns it off again after 12 hours.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new ToolException(@"Access to HWiNFO shared memory (Global\HWiNFO_SENS_SM2) was denied.");
        }
        catch (Exception e) when (e is not ToolException)
        {
            throw new ToolException("HWiNFO shared memory could not be read: " + e.Message);
        }
        return Parse(buffer);
    }

    private static byte[] Copy(MemoryMappedViewAccessor view)
    {
        if (view.Capacity < HeaderSize) throw new ToolException("HWiNFO shared memory is too small.");
        var header = new byte[HeaderSize];
        view.ReadArray(0, header, 0, HeaderSize);
        // Only copy as far as the header says the data goes (the view is rounded up to whole pages).
        // ulong cannot overflow here (u32 + u32 * u32 < 2^64); Parse rejects whatever does not fit.
        ulong end = HeaderSize;
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) == Signature)
        {
            end = Math.Max(end, U32(header, 20) + (ulong)U32(header, 24) * U32(header, 28));
            end = Math.Max(end, U32(header, 32) + (ulong)U32(header, 36) * U32(header, 40));
        }
        var buffer = new byte[(int)Math.Min(end, (ulong)Math.Min(view.Capacity, Array.MaxLength))];
        view.ReadArray(0, buffer, 0, buffer.Length);
        return buffer;
    }

    /// <summary>Parses a copy of the shared memory. Public for tests with a synthetic buffer.</summary>
    public static Snapshot Parse(ReadOnlySpan<byte> b)
    {
        try
        {
            return ParseCore(b);
        }
        catch (Exception e) when (e is not ToolException)
        {
            throw new ToolException("HWiNFO shared memory could not be parsed: " + e.Message);
        }
    }

    private static Snapshot ParseCore(ReadOnlySpan<byte> b)
    {
        if (b.Length < HeaderSize) throw new ToolException("HWiNFO shared memory is too small.");
        var sig = U32(b, 0);
        if (sig == DeadSignature)
            throw new ToolException("HWiNFO shared memory is inactive ('DEAD'): HWiNFO stopped sharing (closed, or the free version's 12-hour limit). Re-enable 'Shared Memory Support'.");
        if (sig != Signature) throw new ToolException($"HWiNFO shared memory has an unknown signature 0x{sig:x8}.");

        var version = U32(b, 4);
        var revision = U32(b, 8);
        var poll = BinaryPrimitives.ReadInt64LittleEndian(b[12..]);
        uint sOff = U32(b, 20), sSize = U32(b, 24), sCount = U32(b, 28);
        uint rOff = U32(b, 32), rSize = U32(b, 36), rCount = U32(b, 40);
        if (sSize < SensorBaseSize || rSize < ReadingBaseSize)
            throw new ToolException($"HWiNFO shared memory layout not understood (version {version}.{revision}, element sizes {sSize}/{rSize}).");
        // Counts are checked by division first, so offset + size * count cannot overflow.
        if (sCount > b.Length / sSize || rCount > b.Length / rSize
            || sOff + (ulong)sSize * sCount > (ulong)b.Length || rOff + (ulong)rSize * rCount > (ulong)b.Length)
            throw new ToolException("HWiNFO shared memory is truncated.");

        var sensors = new List<(uint Id, uint Inst, string Name)>((int)sCount);
        for (var i = 0; i < sCount; i++)
        {
            var e = b.Slice((int)(sOff + i * sSize), (int)sSize);
            var name = sSize >= SensorBaseSize + 128 ? Utf8(e.Slice(SensorBaseSize, 128)) : "";
            if (name.Length == 0) name = Ansi(e.Slice(136, 128));
            if (name.Length == 0) name = Ansi(e.Slice(8, 128));
            sensors.Add((U32(e, 0), U32(e, 4), name));
        }

        var readings = new List<Reading>((int)rCount);
        for (var i = 0; i < rCount; i++)
        {
            var e = b.Slice((int)(rOff + i * rSize), (int)rSize);
            var type = U32(e, 0);
            var sensorIndex = U32(e, 4);
            var readingId = U32(e, 8);
            var utf = rSize >= ReadingBaseSize + 144;
            var label = utf ? Utf8(e.Slice(ReadingBaseSize, 128)) : "";
            if (label.Length == 0) label = Ansi(e.Slice(140, 128));
            if (label.Length == 0) label = Ansi(e.Slice(12, 128));
            var unit = utf ? Utf8(e.Slice(ReadingBaseSize + 128, 16)) : "";
            if (unit.Length == 0) unit = Ansi(e.Slice(268, 16));
            var sensor = sensorIndex < sensors.Count ? sensors[(int)sensorIndex] : (Id: 0u, Inst: 0u, Name: $"sensor {sensorIndex}");
            readings.Add(new Reading(
                $"hwinfo/{sensor.Id:x}/{sensor.Inst}/{readingId:x}",
                type < TypeNames.Length ? TypeNames[type] : "other",
                sensor.Name, label, unit,
                F64(e, 284), F64(e, 292), F64(e, 300), F64(e, 308)));
        }

        DateTime? pollTime = poll > 0 && poll < 32503680000 ? DateTimeOffset.FromUnixTimeSeconds(poll).LocalDateTime : null;
        return new Snapshot(version, revision, pollTime, readings);
    }

    /// <summary>
    /// Resolves the caller's selection (reading ids, or an exact "Sensor: Label" / unique "Label", case-insensitive) to readings.
    /// </summary>
    public static List<Reading> Resolve(Snapshot snapshot, IEnumerable<string> wanted)
    {
        var result = new List<Reading>();
        foreach (var w in wanted)
        {
            var key = w.Trim();
            var hit = snapshot.Readings.FirstOrDefault(r => string.Equals(r.Id, key, StringComparison.OrdinalIgnoreCase))
                      ?? snapshot.Readings.FirstOrDefault(r => string.Equals($"{r.Sensor}: {r.Label}", key, StringComparison.OrdinalIgnoreCase));
            if (hit is null)
            {
                var byLabel = snapshot.Readings.Where(r => string.Equals(r.Label, key, StringComparison.OrdinalIgnoreCase)).ToList();
                if (byLabel.Count > 1)
                    throw new ToolException($"HWiNFO reading '{key}' is ambiguous: {string.Join(", ", byLabel.Take(6).Select(r => $"{r.Id} ({r.Sensor})"))}. Pass an id from list_hwinfo_sensors.");
                hit = byLabel.FirstOrDefault();
            }
            if (hit is null) throw new ToolException($"Unknown HWiNFO reading '{key}'. See list_hwinfo_sensors.");
            if (result.All(r => r.Id != hit.Id)) result.Add(hit);
        }
        return result;
    }

    /// <summary>Metric key in measurement summaries, e.g. "hwinfo CPU Package Power [W]".</summary>
    public static string MetricName(Reading r) => r.Unit.Length > 0 ? $"{r.Label} [{r.Unit}]" : r.Label;

    private static uint U32(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(b[offset..]);
    private static double F64(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadDoubleLittleEndian(b[offset..]);
    private static string Utf8(ReadOnlySpan<byte> b) => Encoding.UTF8.GetString(Trim(b)).Trim();
    // HWiNFO's legacy strings are in the system ANSI code page; Latin-1 decodes '°' and the usual units correctly.
    private static string Ansi(ReadOnlySpan<byte> b) => Encoding.Latin1.GetString(Trim(b)).Trim();

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> b)
    {
        var n = b.IndexOf((byte)0);
        return n < 0 ? b : b[..n];
    }
}
