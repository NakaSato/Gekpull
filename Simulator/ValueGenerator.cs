using System.Text.Json.Serialization;
using System;
using System.Globalization;

namespace Gekpull.Simulator;

/// <summary>Script: a JavaScript expression computes the value (<see cref="ScriptGenerator"/>).</summary>
public enum GeneratorKind { None, Ramp, Sine, Random, Easing, Script }

public enum EasingDirection { Increment, Decrement }

/// <summary>What an Easing or Ramp generator does after one duration.</summary>
public enum EndBehavior { Stay, Repeat, PingPong }

public enum EasingFunction
{
    Linear,
    EaseInQuad, EaseOutQuad, EaseInOutQuad,
    EaseInCubic, EaseOutCubic, EaseInOutCubic,
    EaseInSine, EaseOutSine, EaseInOutSine,
    EaseInBack, EaseOutBack, EaseInOutBack,
    EaseInBounce, EaseOutBounce, EaseInOutBounce,
    EaseInElastic, EaseOutElastic, EaseInOutElastic,
}

/// <summary>Standard easing curves on x in [0,1]. Every curve gives f(0)=0 and f(1)=1 (Back and Elastic overshoot in between).</summary>
public static class Easing
{
    private const double C1 = 1.70158, C2 = C1 * 1.525, C3 = C1 + 1;
    private const double C4 = 2 * Math.PI / 3, C5 = 2 * Math.PI / 4.5;

    public static double Evaluate(EasingFunction f, double x)
    {
        x = Math.Clamp(x, 0, 1);
        return f switch
        {
            EasingFunction.Linear => x,
            EasingFunction.EaseInQuad => x * x,
            EasingFunction.EaseOutQuad => 1 - (1 - x) * (1 - x),
            EasingFunction.EaseInOutQuad => x < 0.5 ? 2 * x * x : 1 - Math.Pow(-2 * x + 2, 2) / 2,
            EasingFunction.EaseInCubic => x * x * x,
            EasingFunction.EaseOutCubic => 1 - Math.Pow(1 - x, 3),
            EasingFunction.EaseInOutCubic => x < 0.5 ? 4 * x * x * x : 1 - Math.Pow(-2 * x + 2, 3) / 2,
            EasingFunction.EaseInSine => 1 - Math.Cos(x * Math.PI / 2),
            EasingFunction.EaseOutSine => Math.Sin(x * Math.PI / 2),
            EasingFunction.EaseInOutSine => -(Math.Cos(Math.PI * x) - 1) / 2,
            EasingFunction.EaseInBack => C3 * x * x * x - C1 * x * x,
            EasingFunction.EaseOutBack => 1 + C3 * Math.Pow(x - 1, 3) + C1 * Math.Pow(x - 1, 2),
            EasingFunction.EaseInOutBack => x < 0.5
                ? Math.Pow(2 * x, 2) * ((C2 + 1) * 2 * x - C2) / 2
                : (Math.Pow(2 * x - 2, 2) * ((C2 + 1) * (x * 2 - 2) + C2) + 2) / 2,
            EasingFunction.EaseInBounce => 1 - OutBounce(1 - x),
            EasingFunction.EaseOutBounce => OutBounce(x),
            EasingFunction.EaseInOutBounce => x < 0.5 ? (1 - OutBounce(1 - 2 * x)) / 2 : (1 + OutBounce(2 * x - 1)) / 2,
            EasingFunction.EaseInElastic => x is 0 or 1 ? x : -Math.Pow(2, 10 * x - 10) * Math.Sin((x * 10 - 10.75) * C4),
            EasingFunction.EaseOutElastic => x is 0 or 1 ? x : Math.Pow(2, -10 * x) * Math.Sin((x * 10 - 0.75) * C4) + 1,
            EasingFunction.EaseInOutElastic => x is 0 or 1 ? x : x < 0.5
                ? -(Math.Pow(2, 20 * x - 10) * Math.Sin((20 * x - 11.125) * C5)) / 2
                : Math.Pow(2, -20 * x + 10) * Math.Sin((20 * x - 11.125) * C5) / 2 + 1,
            _ => x,
        };
    }

    private static double OutBounce(double x)
    {
        const double n1 = 7.5625, d1 = 2.75;
        if (x < 1 / d1) return n1 * x * x;
        if (x < 2 / d1) return n1 * (x -= 1.5 / d1) * x + 0.75;
        if (x < 2.5 / d1) return n1 * (x -= 2.25 / d1) * x + 0.9375;
        return n1 * (x -= 2.625 / d1) * x + 0.984375;
    }
}

/// <summary>
/// Settings of a register's value generator. Immutable: edit with <c>with</c>.
/// Which fields are used depends on <see cref="Kind"/>:
/// Ramp = Min, Max, Duration, Direction, End; Sine = Amplitude, Duration (period), Offset;
/// Random = Min, Max; Easing = Min, Max, Duration, Direction, End, Function.
/// </summary>
public sealed record GeneratorSettings
{
    public static readonly GeneratorSettings None = new();

    public GeneratorKind Kind { get; init; } = GeneratorKind.None;
    public double Min { get; init; }
    public double Max { get; init; } = 100;
    /// <summary>Seconds: ramp/easing duration, or the sine period.</summary>
    public double Duration { get; init; } = 10;
    public double Amplitude { get; init; } = 50;
    public double Offset { get; init; } = 50;
    public EasingDirection Direction { get; init; } = EasingDirection.Increment;
    public EndBehavior End { get; init; } = EndBehavior.Repeat;
    public EasingFunction Function { get; init; } = EasingFunction.EaseInOutCubic;
    /// <summary>Script: the JavaScript expression or function body (see <see cref="ScriptGenerator"/>).</summary>
    public string? Expression { get; init; }

    [JsonIgnore] public bool IsActive => Kind != GeneratorKind.None;

    /// <summary>Value at <paramref name="t"/> seconds after the generator started.</summary>
    public double Evaluate(double t, Random rng)
    {
        double d = Math.Max(Duration, 0.001);
        switch (Kind)
        {
            case GeneratorKind.Ramp:
                return Lerp(Phase(t / d, End));
            case GeneratorKind.Sine:
                return Offset + Amplitude * Math.Sin(2 * Math.PI * t / d);
            case GeneratorKind.Random:
                return Min + rng.NextDouble() * (Max - Min);
            case GeneratorKind.Easing:
                return Lerp(Easing.Evaluate(Function, Phase(t / d, End)));
            default:
                return 0;
        }
    }

    /// <summary>Lowest and highest value the generator is meant to produce (Back/Elastic may overshoot).</summary>
    [JsonIgnore]
    public (double Low, double High) Range => Kind == GeneratorKind.Sine
        ? (Offset - Math.Abs(Amplitude), Offset + Math.Abs(Amplitude))
        : (Math.Min(Min, Max), Math.Max(Min, Max));

    private double Lerp(double p) => Direction == EasingDirection.Increment
        ? Min + (Max - Min) * p
        : Max - (Max - Min) * p;

    private static string OneLine(string s, int max)
    {
        s = string.Join(' ', s.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }

    /// <summary>Maps elapsed cycles to a position in [0,1] according to the end behaviour.</summary>
    public static double Phase(double cycles, EndBehavior end)
    {
        if (cycles <= 0) return 0;
        switch (end)
        {
            case EndBehavior.Stay:
                return Math.Min(cycles, 1);
            case EndBehavior.Repeat:
                return cycles - Math.Floor(cycles);
            default: // PingPong
                double k = Math.Floor(cycles), frac = cycles - k;
                return (long)k % 2 == 0 ? frac : 1 - frac;
        }
    }

    [JsonIgnore]
    public string Summary
    {
        get
        {
            var inv = CultureInfo.InvariantCulture;
            string arrow = Direction == EasingDirection.Increment ? "↑" : "↓";
            string end = End switch { EndBehavior.Stay => "stay", EndBehavior.Repeat => "repeat", _ => "ping-pong" };
            return Kind switch
            {
                GeneratorKind.Ramp => string.Format(inv, "Ramp {0}…{1} {2} {3}s, {4}", Min, Max, arrow, Duration, end),
                GeneratorKind.Sine => string.Format(inv, "Sine {0}±{1}, {2}s", Offset, Amplitude, Duration),
                GeneratorKind.Random => string.Format(inv, "Random {0}…{1}", Min, Max),
                GeneratorKind.Easing => string.Format(inv, "{0} {1}…{2} {3} {4}s, {5}", Function, Min, Max, arrow, Duration, end),
                GeneratorKind.Script => "Script: " + OneLine(Expression ?? "", 40),
                _ => "",
            };
        }
    }
}
