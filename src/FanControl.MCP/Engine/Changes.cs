using FanControl.MCP.Mcp;
using FanControl.Serializable;
using FanControl.Serializable.Interfaces;

namespace FanControl.MCP.Engine;

internal readonly record struct CurvePoint(double Temperature, double Percent);

/// <summary>Requested changes to a fan curve; null members stay unchanged.</summary>
internal sealed record FanCurveChange
{
    public IReadOnlyList<CurvePoint>? Points { get; init; }
    public string? TemperatureSource { get; init; }
    public double? HysteresisUp { get; init; }
    public double? HysteresisDown { get; init; }
    public int? ResponseTimeUp { get; init; }
    public int? ResponseTimeDown { get; init; }
    public bool? IgnoreHysteresisAtLimits { get; init; }
    public double? MinTemperature { get; init; }
    public double? MaxTemperature { get; init; }
    public int? MinSpeed { get; init; }
    public int? MaxSpeed { get; init; }
    public float? Percent { get; init; }
    /// <summary>Mix: names of the curves to combine.</summary>
    public IReadOnlyList<string>? Curves { get; init; }
    /// <summary>Mix: Max, Min, Average, Sum or Subtract.</summary>
    public string? Function { get; init; }
    public double? IdleTemperature { get; init; }
    public double? LoadTemperature { get; init; }
    public int? IdleSpeed { get; init; }
    public int? LoadSpeed { get; init; }

    public bool HysteresisSet => HysteresisUp is not null || HysteresisDown is not null || ResponseTimeUp is not null
                                 || ResponseTimeDown is not null || IgnoreHysteresisAtLimits is not null;

    /// <summary>Hysteresis values proper (graph/linear only); response times also apply to trigger curves.</summary>
    public bool HysteresisValuesSet => HysteresisUp is not null || HysteresisDown is not null || IgnoreHysteresisAtLimits is not null;

    public bool MixSet => Curves is not null || Function is not null;

    public bool TriggerSet => IdleTemperature is not null || LoadTemperature is not null || IdleSpeed is not null || LoadSpeed is not null;

    public bool LinearOnlySet => MinTemperature is not null || MaxTemperature is not null || MinSpeed is not null || MaxSpeed is not null;

    /// <summary>Range and shape checks that apply regardless of curve type.</summary>
    public void Validate()
    {
        if (Points is { } pts)
        {
            if (pts.Count < 2) throw new ToolException("A graph curve needs at least 2 points.");
            if (pts.Count > 16) throw new ToolException("At most 16 points are supported.");
            for (var i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                if (p.Temperature is < 0 or > 150) throw new ToolException($"Point {i + 1}: temperature must be 0-150 °C.");
                if (p.Percent is < 0 or > 100) throw new ToolException($"Point {i + 1}: percent must be 0-100.");
                if (i > 0 && p.Temperature <= pts[i - 1].Temperature) throw new ToolException("Points must be sorted by strictly increasing temperature.");
                if (i > 0 && p.Percent < pts[i - 1].Percent)
                    throw new ToolException("Fan speed must not decrease when temperature rises (non-monotonic curves cause oscillation).");
            }
        }
        if (HysteresisUp is < 0 or > 20 || HysteresisDown is < 0 or > 20) throw new ToolException("Hysteresis must be 0-20 °C.");
        if (ResponseTimeUp is < 0 or > 60 || ResponseTimeDown is < 0 or > 60) throw new ToolException("Response time must be 0-60 s.");
        if (MinSpeed is < 0 or > 100 || MaxSpeed is < 0 or > 100) throw new ToolException("Speeds must be 0-100 %.");
        if (MinTemperature is < 0 or > 150 || MaxTemperature is < 0 or > 150) throw new ToolException("Temperatures must be 0-150 °C.");
        if (Percent is < 0 or > 100) throw new ToolException("percent must be 0-100.");
        if (IdleSpeed is < 0 or > 100 || LoadSpeed is < 0 or > 100) throw new ToolException("idle_speed/load_speed must be 0-100 %.");
        if (IdleTemperature is < 0 or > 150 || LoadTemperature is < 0 or > 150) throw new ToolException("idle_temperature/load_temperature must be 0-150 °C.");
        if (Curves is { } curves)
        {
            if (curves.Count < 2) throw new ToolException("A mix curve needs at least 2 curves.");
            if (curves.Any(string.IsNullOrWhiteSpace)) throw new ToolException("'curves' must contain curve names.");
            if (curves.Distinct(StringComparer.OrdinalIgnoreCase).Count() != curves.Count) throw new ToolException("'curves' lists a curve twice.");
        }
        if (Function is not null) ParseMixFunction(Function);
    }

    /// <summary>FanControl's MixFunction (Max, Sum, Average, Min, Subtract), by name, case ignored.</summary>
    public static MixFunction ParseMixFunction(string function)
        => function.Length > 0 && function.All(char.IsLetter) && Enum.TryParse<MixFunction>(function, ignoreCase: true, out var fn) && Enum.IsDefined(fn)
            ? fn
            : throw new ToolException($"function must be one of: {string.Join(", ", Enum.GetNames<MixFunction>())}.");

    /// <summary>The argument groups that were given, with the curve kinds each applies to.</summary>
    private IEnumerable<(string Args, string[] Kinds)> Given()
    {
        if (Points is not null) yield return ("points", ["graph"]);
        if (TemperatureSource is not null) yield return ("temperature_source", ["graph", "linear", "trigger"]);
        if (HysteresisValuesSet) yield return ("hysteresis_up/hysteresis_down/ignore_hysteresis_at_limits", ["graph", "linear"]);
        if (ResponseTimeUp is not null || ResponseTimeDown is not null) yield return ("response_time_up/response_time_down", ["graph", "linear", "trigger"]);
        if (LinearOnlySet) yield return ("min/max temperature and speed", ["linear"]);
        if (Percent is not null) yield return ("percent", ["flat"]);
        if (MixSet) yield return ("curves/function", ["mix"]);
        if (TriggerSet) yield return ("idle/load temperature and speed", ["trigger"]);
    }

    /// <summary>Refuses arguments that do not apply to a curve of this kind (graph, linear, flat, mix, trigger).</summary>
    public void CheckFieldsFor(string kind)
    {
        var wrong = Given().Where(g => !g.Kinds.Contains(kind)).Select(g => g.Args).ToList();
        if (wrong.Count > 0)
            throw new ToolException($"Not applicable to {kind} curves: {string.Join(", ", wrong)}. {kind} curves take: {kind switch
            {
                "graph" => "points, temperature_source, hysteresis and response times",
                "linear" => "min/max temperature and speed, temperature_source, hysteresis and response times",
                "flat" => "percent",
                "mix" => "curves and function",
                "trigger" => "idle/load temperature and speed, temperature_source and response times",
                _ => "nothing editable",
            }}.");
    }

    public IHysteresisConfig ApplyTo(IHysteresisConfig? current) => new SerializableHysteresisConfig
    {
        HysteresisValueUp = HysteresisUp ?? current?.HysteresisValueUp ?? 2,
        HysteresisValueDown = HysteresisDown ?? current?.HysteresisValueDown ?? 2,
        IgnoreHysteresisAtLimits = IgnoreHysteresisAtLimits ?? current?.IgnoreHysteresisAtLimits ?? true,
        ResponseTimeUp = ResponseTimeUp ?? current?.ResponseTimeUp ?? 3,
        ResponseTimeDown = ResponseTimeDown ?? current?.ResponseTimeDown ?? 5,
    };
}

/// <summary>Requested changes to a control's tuning; null members stay unchanged.</summary>
internal sealed record ControlTuning(int? StepUp, int? StepDown, int? Start, int? Stop, int? MinimumPercent, float? Offset);
