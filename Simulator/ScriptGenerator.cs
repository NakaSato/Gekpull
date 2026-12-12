using System;
using Jint;
using Jint.Native;
using Jint.Runtime;

namespace Gekpull.Simulator;

/// <summary>
/// A register value computed by JavaScript on every generator tick (100 ms). The text is either an expression,
/// e.g. <c>50 + 20 * Math.sin(t)</c>, or a function body with <c>return</c>. It sees:
/// <c>t</c> (seconds since the generator was set), <c>unit</c>, <c>address</c>, and <c>prev</c> (the register's value
/// before this tick). Top-level <c>let</c>/<c>var</c> declared outside the function don't exist, but <c>globalThis</c>
/// keeps state between ticks, e.g. <c>globalThis.n = (globalThis.n ?? 0) + 1</c>.
/// <para>
/// Sandboxed: its own engine per register, no CLR access, no modbus.*/sim.*, at most 50 ms, 100 000 statements and
/// 8 MB per call. It is not a script run (it can't reach devices), and MCP can't set one anyway.
/// </para>
/// Not thread-safe: the simulator ticks and the generator dialog both use it on the UI thread.
/// </summary>
public sealed class ScriptGenerator
{
    public const int MaxLength = 4000;
    private readonly Engine _engine;
    private readonly JsValue _fn;

    private ScriptGenerator(string text)
    {
        _engine = new Engine(o => o
            .Strict()
            .TimeoutInterval(TimeSpan.FromMilliseconds(50))
            .MaxStatements(100_000)
            .LimitMemory(8_000_000)
            .LimitRecursion(64));
        string body = IsBody(text) ? text : $"return ({text}\n);";
        _fn = _engine.Evaluate($"(function (t, unit, address, prev) {{\n{body}\n}})", "generator");
    }

    /// <summary>Compiles <paramref name="text"/>; null with <paramref name="error"/> when it doesn't parse.</summary>
    public static ScriptGenerator? TryCreate(string? text, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Enter an expression, e.g. 50 + 20 * Math.sin(t).";
            return null;
        }
        if (text.Length > MaxLength)
        {
            error = $"The script is longer than {MaxLength} characters.";
            return null;
        }
        try
        {
            return new ScriptGenerator(text);
        }
        catch (Exception ex) when (ex is JavaScriptException or Acornima.ParseErrorException or ScriptGeneratorException
                                       or ExecutionCanceledException or TimeoutException or StatementsCountOverflowException
                                       or MemoryLimitExceededException or RecursionDepthOverflowException)
        {
            error = Describe(ex);
            return null;
        }
    }

    /// <summary>The value at <paramref name="t"/> s; throws <see cref="ScriptGeneratorException"/> with a one-line reason.</summary>
    public double Evaluate(double t, int unit, int address, double prev)
    {
        JsValue r;
        try
        {
            r = _engine.Invoke(_fn, t, unit, address, double.IsNaN(prev) ? JsValue.Undefined : prev);
        }
        catch (Exception ex) when (ex is JavaScriptException or TimeoutException or StatementsCountOverflowException
                                       or MemoryLimitExceededException or RecursionDepthOverflowException)
        {
            throw new ScriptGeneratorException(Describe(ex));
        }
        double v = r.IsBoolean() ? (r.AsBoolean() ? 1 : 0) : r.IsNumber() ? r.AsNumber() : double.NaN;
        if (!double.IsFinite(v))
            throw new ScriptGeneratorException($"returned {Show(r)}, not a number");
        return v;
    }

    /// <summary>A function body (has a return statement) rather than one expression.</summary>
    private static bool IsBody(string text) => System.Text.RegularExpressions.Regex.IsMatch(text, @"\breturn\b");

    private static string Show(JsValue v) => v.IsString() ? $"'{v.AsString()}'" : v.ToString();

    private static string Describe(Exception ex) => ex switch
    {
        TimeoutException => "took longer than 50 ms",
        StatementsCountOverflowException => "ran more than 100 000 statements",
        MemoryLimitExceededException => "used more than 8 MB",
        RecursionDepthOverflowException => "recursed too deep",
        JavaScriptException js when js.Location.Start.Line > 1 => $"line {js.Location.Start.Line - 1}: {js.Message}",
        _ => ex.Message.ReplaceLineEndings(" "),
    };
}

public sealed class ScriptGeneratorException(string message) : Exception(message);
