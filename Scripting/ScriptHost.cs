using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia.Threading;
using Gekpull.Models;
using Gekpull.Services;
using Gekpull.Simulator;
using Gekpull.ViewModels;
using Jint;
using Jint.Native;
using Jint.Runtime;

namespace Gekpull.Scripting;

/// <summary>An error meant for the script (catchable with try/catch in JavaScript).</summary>
public sealed class ScriptError(string message) : Exception(message);

/// <summary>Thrown by exit(): not catchable in JavaScript, ends the run normally.</summary>
internal sealed class ScriptExit : Exception;

/// <summary>
/// Runs one JavaScript script (Jint) on the calling thread, which must not be the UI thread: Modbus calls block
/// until the connection's polling loop has served them, and app state (polls, simulator) is read with
/// Dispatcher.UIThread.Invoke. The friendly API (modbus.read, sim.set, ...) is defined in <see cref="Prelude"/>
/// on top of the __-prefixed functions registered here.
/// Device writes throw unless <paramref name="allowWrites"/> is set (the "Allow device writes" box).
/// </summary>
public sealed class ScriptHost(MainViewModel main, Action<string> log, bool allowWrites, string origin = "Script")
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public const string Prelude = """
        const modbus = {
          read(slave, address, count = 1, opts = {}) { return __read(opts.connection ?? null, slave, opts.fn ?? 3, address, count); },
          readHolding(slave, address, count = 1, opts = {}) { return __read(opts.connection ?? null, slave, 3, address, count); },
          readInput(slave, address, count = 1, opts = {}) { return __read(opts.connection ?? null, slave, 4, address, count); },
          readCoils(slave, address, count = 1, opts = {}) { return __read(opts.connection ?? null, slave, 1, address, count).map(v => v !== 0); },
          readDiscrete(slave, address, count = 1, opts = {}) { return __read(opts.connection ?? null, slave, 2, address, count).map(v => v !== 0); },
          write(slave, address, values, opts = {}) { __write(opts.connection ?? null, slave, false, address, Array.isArray(values) ? values : [values], !!opts.multiple); },
          writeValue(slave, address, value, format = 'UInt16', order = 'ABCD', opts = {}) { __write(opts.connection ?? null, slave, false, address, __encode(value, format, order), !!opts.multiple); },
          writeCoil(slave, address, on, opts = {}) { __write(opts.connection ?? null, slave, true, address, [on ? 1 : 0], !!opts.multiple); },
          maskWrite(slave, address, andMask, orMask, opts = {}) { __pdu(opts.connection ?? null, slave, 22, [address, andMask, orMask], true); },
          readWrite(slave, readAddress, readCount, writeAddress, values, opts = {}) {
            return __pdu(opts.connection ?? null, slave, 23, [readAddress, readCount, writeAddress, ...(Array.isArray(values) ? values : [values])], true); },
          deviceInfo(slave, opts = {}) { return JSON.parse(__pdu(opts.connection ?? null, slave, 43, [opts.code ?? 2], false)); },
          serverId(slave, opts = {}) { return __pdu(opts.connection ?? null, slave, 17, [], false); },
          eventCounter(slave, opts = {}) { return __pdu(opts.connection ?? null, slave, 11, [], false)[1]; },
          exceptionStatus(slave, opts = {}) { return __pdu(opts.connection ?? null, slave, 7, [], false); },
          readFifo(slave, pointer, opts = {}) { return __pdu(opts.connection ?? null, slave, 24, [pointer], false); },
          readFile(slave, file, record, length, opts = {}) { return __pdu(opts.connection ?? null, slave, 20, [file, record, length], false); },
          writeFile(slave, file, record, values, opts = {}) {
            __pdu(opts.connection ?? null, slave, 21, [file, record, ...(Array.isArray(values) ? values : [values])], true); },
          diagnostics(slave, sub, data = 0, opts = {}) { return __pdu(opts.connection ?? null, slave, 8, [sub, data], false); },
        };
        const sim = {
          get(unit, address, count = 1, table = 'holding') { return __simGet(unit, address, count, table); },
          set(unit, address, value, table = 'holding') { __simSet(unit, address, String(value), table); },
          setRaw(unit, address, words, table = 'holding') { __simSetRaw(unit, address, Array.isArray(words) ? words : [words], table); },
        };
        function value(poll, address) { return __value(poll, address, true); }
        function raw(poll, address) { return __value(poll, address, false); }
        function decode(words, format = 'UInt16', order = 'ABCD') { return __decode(Array.isArray(words) ? words : [words], format, order); }
        function encode(value, format = 'UInt16', order = 'ABCD') { return __encode(value, format, order); }
        function sleep(ms) { __sleep(ms); }
        function log(...args) { __log(args.map(a => typeof a === 'object' && a !== null ? JSON.stringify(a) : String(a)).join(' ')); }
        function now() { return new Date(); }
        function every(ms, fn) { return __every(ms, fn); }
        function on(event, name, fn) { __on(String(event), String(name), fn); }
        function cancel(id) { __cancel(id); }
        function exit() { __exit(); }
        function __fire(fn, poll) { fn({ poll, time: new Date() }); }
        """;

    /// <summary>Shortest timer interval for every(ms, fn).</summary>
    public const int MinTimerMs = 50;

    private sealed class TimerHandler(int id, double ms, JsValue fn, long due)
    {
        public int Id { get; } = id;
        public double Ms { get; } = ms;
        public JsValue Fn { get; } = fn;
        public long Due { get; set; } = due;
    }

    /// <summary>Runs <paramref name="code"/> to the end. Throws <see cref="OperationCanceledException"/> when stopped.</summary>
    public void Run(string code, CancellationToken ct)
    {
        var engine = new Engine(o =>
        {
            o.CancellationToken(ct);
            o.LimitRecursion(512);
            o.CatchClrExceptions(e => e is ScriptError);
        });

        JsValue Arr(ushort[] words) => new JsArray(engine, words.Select(w => (JsValue)(int)w).ToArray());

        engine.SetValue("__read", new Func<string?, double, double, double, double, JsValue>((conn, slave, fn, address, count) =>
        {
            var c = Connection(conn);
            var f = fn switch { 1 => PollFunction.Coils, 2 => PollFunction.DiscreteInputs, 4 => PollFunction.InputRegisters, 3 => PollFunction.HoldingRegisters,
                _ => throw new ScriptError($"fn must be 1-4, not {fn}") };
            int max = PollRequest.MaxCount(f);
            if (count < 1 || count > max) throw new ScriptError($"count must be 1-{max}");
            return Arr(Wait(c.Service.ReadOnceAsync(Byte(slave, "slave"), f, Word(address, "address"), (ushort)count), ct));
        }));

        engine.SetValue("__write", new Action<string?, double, bool, double, JsValue, bool>((conn, slave, coils, address, values, multiple) =>
        {
            if (!allowWrites)
                throw new ScriptError("Device writes are off. Tick 'Allow device writes' to let scripts write.");
            var c = Connection(conn);
            var words = Words(values);
            if (words.Length is < 1 or > 123) throw new ScriptError("write 1-123 values at a time");
            var request = new WriteRequest(Byte(slave, "slave"), coils, Word(address, "address"), words, multiple);
            if (Wait(c.Service.WriteAsync(request, origin), ct) is { } error)
                throw new ScriptError($"Write failed: {error}");
        }));

        // FC11/17/22/23/43 through the connection loop. FC22 and FC23 write, so they need Allow device writes.
        engine.SetValue("__pdu", new Func<string?, double, double, JsValue, bool, JsValue>((conn, slave, fc, args, writes) =>
        {
            var a = Words(args);
            if ((int)fc == 8 && a.Length >= 1)
                writes = ModbusFunctions.ChangesDevice(a[0]); // restart, listen-only, clear counters... are writes
            if (writes && !allowWrites)
                throw new ScriptError("Device writes are off. Tick 'Allow device writes' to let scripts write.");
            var c = Connection(conn);
            bool silent = false;
            byte[] pdu;
            try
            {
                pdu = (int)fc switch
                {
                    7 => ModbusFunctions.ReadExceptionStatus(),
                    24 when a.Length == 1 => ModbusFunctions.ReadFifoQueue(a[0]),
                    20 when a.Length == 3 => ModbusFunctions.ReadFileRecord(a[0], a[1], a[2]),
                    21 when a.Length >= 3 => ModbusFunctions.WriteFileRecord(a[0], a[1], a[2..]),
                    8 when a.Length is 1 or 2 => ModbusFunctions.Diagnostics(a[0], a.Length > 1 ? a[1] : (ushort)0),
                    24 or 20 or 21 or 8 => throw new ScriptError($"wrong arguments for FC{(int)fc:D2}"),
                    22 when a.Length == 3 => ModbusFunctions.MaskWrite(a[0], a[1], a[2]),
                    22 => throw new ScriptError("maskWrite(slave, address, andMask, orMask)"),
                    23 when a.Length >= 4 => ModbusFunctions.ReadWriteMultiple(a[0], a[1], a[2], a[3..]),
                    23 => throw new ScriptError("readWrite needs at least one value to write"),
                    43 => ModbusFunctions.ReadDeviceId((byte)Math.Clamp((int)a[0], 1, 3)),
                    17 => ModbusFunctions.ReportServerId(),
                    _ => ModbusFunctions.GetCommEventCounter(),
                };
            }
            catch (ArgumentOutOfRangeException ex)
            {
                throw new ScriptError(ex.Message.Split(" (Parameter")[0]);
            }
            if ((int)fc == 8)
                silent = ModbusFunctions.ExpectsNoResponse(a[0]);
            var r = Wait(c.Service.ExchangePduAsync(Byte(slave, "slave"), pdu, writes, silent, origin), ct);
            if (silent && r.Ok)
                return JsValue.Undefined;
            if (r.Response is not { } reply)
                throw new ScriptError($"FC{(int)fc:D2} failed: {r.Error}");
            try
            {
                switch ((int)fc)
                {
                    case 22:
                        ModbusFunctions.ParseMaskWrite(reply, pdu);
                        return JsValue.Undefined;
                    case 21:
                        ModbusFunctions.ParseWriteFileRecord(reply, pdu);
                        return JsValue.Undefined;
                    case 7:
                        return (int)ModbusFunctions.ParseExceptionStatus(reply);
                    case 24:
                        return Arr(ModbusFunctions.ParseReadFifoQueue(reply));
                    case 20:
                        return Arr(ModbusFunctions.ParseReadFileRecord(reply, a[2]));
                    case 8:
                        return (int)ModbusFunctions.ParseDiagnostics(reply, a[0]);
                    case 23:
                        return Arr(ModbusFunctions.ParseReadWriteMultiple(reply, a[1]));
                    case 43:
                        var d = ModbusFunctions.ParseReadDeviceId(reply);
                        return System.Text.Json.JsonSerializer.Serialize(d.Objects.ToDictionary(o => o.Name, o => o.Value),
                            ScriptJson.Default.DictionaryStringString);
                    case 17:
                        return Arr([.. ModbusFunctions.ParseReportServerId(reply).Data.Select(b => (ushort)b)]);
                    default:
                        var (status, events) = ModbusFunctions.ParseCommEventCounter(reply);
                        return Arr([status, events]);
                }
            }
            catch (FormatException ex)
            {
                throw new ScriptError($"FC{(int)fc:D2}: {ex.Message}");
            }
        }));

        engine.SetValue("__value", new Func<string, double, bool, JsValue>((poll, address, engineering) => Ui(() =>
        {
            var p = main.AllPolls.FirstOrDefault(x => string.Equals(x.Name, poll, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ScriptError($"No poll named '{poll}'.");
            var row = p.Registers.FirstOrDefault(r => r.Address == address)
                      ?? throw new ScriptError($"Address {address} is not in poll '{p.Name}'.");
            if (p.OkCount == 0) return JsValue.Null; // nothing read yet
            return engineering ? (row.Value is { } v ? v : JsValue.Null) : (int)row.Raw;
        })));

        engine.SetValue("__simGet", new Func<double, double, double, string, JsValue>((unit, address, count, table) =>
            Arr(Ui(() => SimSlave(unit).Store.Registers(Table(table)).Snapshot((int)address, (int)Math.Max(1, count))))));

        engine.SetValue("__simSet", new Action<double, double, string, string>((unit, address, text, table) => Ui(() =>
        {
            var slave = SimSlave(unit);
            var row = slave.Row(Table(table), (int)address) ?? throw new ScriptError($"Unit {unit} has no register {address}.");
            if (!slave.TrySetValue(row, text, out var error))
                throw new ScriptError(error);
            return 0;
        })));

        engine.SetValue("__simSetRaw", new Action<double, double, JsValue, string>((unit, address, values, table) => Ui(() =>
        {
            var slave = SimSlave(unit);
            var t = Table(table);
            slave.Store.Registers(t).Set((int)address, Words(values));
            slave.Relayout(t);
            return 0;
        })));

        engine.SetValue("__decode", new Func<JsValue, string, string, JsValue>((values, format, order) =>
        {
            var f = Format(format);
            var words = Words(values);
            if (f != DataFormat.String && words.Length < RegisterDecoder.WordCount(f))
                throw new ScriptError($"{f} needs {RegisterDecoder.WordCount(f)} words, got {words.Length}");
            if (!RegisterDecoder.TryDecode(words, f, Order(order), out var v, out var exact))
                return JsValue.Null;
            return f == DataFormat.String ? new JsString(exact) : v; // a string decodes to text, using every word given
        }));

        engine.SetValue("__encode", new Func<JsValue, string, string, JsValue>((v, format, order) =>
        {
            var f = Format(format);
            if (f == DataFormat.String)
            {
                var text = v.IsString() ? v.AsString() : v.ToString();
                if (!RegisterEncoder.TryParse(text, f, Order(order), out var sw, (text.Length + 1) / 2))
                    throw new ScriptError($"'{text}' can't be encoded: strings must be ASCII, up to {2 * RegisterDecoder.MaxStringLength} characters");
                return Arr(sw);
            }
            return Arr(RegisterEncoder.Encode(TypeConverter.ToNumber(v), f, Order(order)));
        }));

        engine.SetValue("__sleep", new Action<double>(ms =>
        {
            if (ct.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(Math.Clamp(ms, 0, 86_400_000))))
                throw new OperationCanceledException(ct);
        }));

        engine.SetValue("__log", new Action<string>(log));

        // ---------- event handlers: every(ms, fn), on('poll', name, fn), cancel(id), exit() ----------
        var timers = new List<TimerHandler>();
        var pollHandlers = new List<(ModbusPollViewModel Poll, JsValue Fn)>();
        int nextId = 1;
        engine.SetValue("__every", new Func<double, JsValue, double>((ms, fn) =>
        {
            if (fn is not Jint.Native.Function.Function)
                throw new ScriptError("every(ms, fn): fn must be a function");
            if (!(ms >= MinTimerMs) || !double.IsFinite(ms))
                throw new ScriptError($"every(ms, fn): ms must be at least {MinTimerMs}");
            var t = new TimerHandler(nextId++, ms, fn, Stopwatch.GetTimestamp() + Ticks(ms));
            timers.Add(t);
            return t.Id;
        }));
        engine.SetValue("__cancel", new Action<double>(id => timers.RemoveAll(t => t.Id == id)));
        engine.SetValue("__on", new Action<string, string, JsValue>((ev, name, fn) =>
        {
            if (ev != "poll")
                throw new ScriptError($"on('{ev}', ...): the only event is 'poll'");
            if (fn is not Jint.Native.Function.Function)
                throw new ScriptError("on('poll', name, fn): fn must be a function");
            var poll = Ui(() => main.AllPolls.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                       ?? throw new ScriptError($"No poll named '{name}'.");
            pollHandlers.Add((poll, fn));
        }));
        engine.SetValue("__exit", new Action(() => throw new ScriptExit()));

        engine.Execute(Prelude, "prelude");
        try
        {
            engine.Execute(code, "script");
            if (timers.Count > 0 || pollHandlers.Count > 0)
                RunEvents(engine, timers, pollHandlers, ct);
        }
        catch (ExecutionCanceledException)
        {
            throw new OperationCanceledException(ct);
        }
        catch (ScriptExit)
        {
            // exit(): a normal end
        }
    }

    private static long Ticks(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    /// <summary>
    /// After the main code: runs timer and poll handlers on this thread (Jint isn't thread-safe) until Stop, exit(),
    /// or no handler is left. Poll reads are coalesced: if a poll is read again before its handler ran, it runs once.
    /// </summary>
    private void RunEvents(Engine engine, List<TimerHandler> timers, List<(ModbusPollViewModel Poll, JsValue Fn)> pollHandlers,
        CancellationToken ct)
    {
        using var queue = new BlockingCollection<ModbusPollViewModel>();
        var pending = new ConcurrentDictionary<ModbusPollViewModel, byte>();
        var polls = pollHandlers.Select(h => h.Poll).Distinct().ToList();
        EventHandler<PollResult> onSampled = (sender, _) =>
        {
            if (sender is ModbusPollViewModel p && pending.TryAdd(p, 0))
                queue.Add(p);
        };
        Ui(() => { foreach (var p in polls) p.Sampled += onSampled; return 0; });
        var fire = engine.GetValue("__fire");
        log($"Waiting for events: {Describe(timers, polls)}. Stop ends the script.");
        try
        {
            while (timers.Count > 0 || pollHandlers.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                long now = Stopwatch.GetTimestamp();
                int wait = timers.Count == 0 ? Timeout.Infinite
                    : (int)Math.Clamp((timers.Min(t => t.Due) - now) * 1000 / Stopwatch.Frequency, 0, int.MaxValue);
                if (queue.TryTake(out var poll, wait, ct))
                {
                    pending.TryRemove(poll, out _);
                    foreach (var h in pollHandlers.Where(h => h.Poll == poll).ToList())
                        engine.Invoke(fire, h.Fn, poll.Name);
                }
                now = Stopwatch.GetTimestamp();
                foreach (var t in timers.Where(t => t.Due <= now).ToList())
                {
                    t.Due += Ticks(t.Ms);
                    if (t.Due <= now) // fell behind (a slow handler): skip the missed ticks
                        t.Due = now + Ticks(t.Ms);
                    engine.Invoke(t.Fn);
                }
            }
        }
        finally
        {
            Ui(() => { foreach (var p in polls) p.Sampled -= onSampled; return 0; });
        }
    }

    private static string Describe(List<TimerHandler> timers, List<ModbusPollViewModel> polls)
    {
        var parts = timers.Select(t => $"every {t.Ms.ToString(Inv)} ms").Concat(polls.Select(p => $"reads of '{p.Name}'"));
        return string.Join(", ", parts);
    }

    /// <summary>One-line description of a script failure, with the line number when known.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        JavaScriptException js => ScriptLine(js) is { } line ? $"line {line}: {js.Message}" : js.Message,
        ScriptError se => se.Message,
        _ => ex.Message.ReplaceLineEndings(" "),
    };

    /// <summary>
    /// The line in the user's script: errors thrown inside API functions are located in the prelude, so take the
    /// first stack frame that is in "script".
    /// </summary>
    private static int? ScriptLine(JavaScriptException js)
    {
        if (js.Location.SourceFile == "script" && js.Location.Start.Line > 0)
            return js.Location.Start.Line;
        var m = System.Text.RegularExpressions.Regex.Match(js.JavaScriptStackTrace ?? "", @"script:(\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value, Inv) : null;
    }

    // ---------- helpers ----------

    private static T Ui<T>(Func<T> f) => Dispatcher.UIThread.Invoke(f);

    private static T Wait<T>(System.Threading.Tasks.Task<T> task, CancellationToken ct)
    {
        try
        {
            return task.WaitAsync(ct).GetAwaiter().GetResult();
        }
        catch (IOException ex)
        {
            throw new ScriptError(ex.Message);
        }
    }

    /// <summary>The named connection (must be open), else the active poll's connection, else the first open one.</summary>
    private ConnectionViewModel Connection(string? name) => Ui(() =>
    {
        var c = name is not null
            ? main.Connections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
              ?? throw new ScriptError($"No connection named '{name}'.")
            : main.ActivePoll?.Connection is { IsOpen: true } a ? a
            : main.Connections.FirstOrDefault(x => x.IsOpen)
              ?? throw new ScriptError("No connection is open. Connect one first, or pass { connection: 'name' }.");
        return c.IsOpen ? c : throw new ScriptError($"'{c.Name}' is not connected.");
    });

    private SimSlaveViewModel SimSlave(double unit) =>
        main.Simulator.FindSlave((int)unit) ?? throw new ScriptError($"The simulator has no unit {unit}.");

    private static SimTable Table(string t) => t.Trim().ToLowerInvariant() switch
    {
        "holding" or "4x" => SimTable.HoldingRegisters,
        "input" or "3x" => SimTable.InputRegisters,
        _ => throw new ScriptError($"table must be 'holding' or 'input', not '{t}'"),
    };

    private static DataFormat Format(string f) =>
        Enum.TryParse<DataFormat>(f, true, out var v) ? v : throw new ScriptError($"Unknown format '{f}'. Use {string.Join(", ", Enum.GetNames<DataFormat>())}.");

    private static ByteOrder Order(string o) =>
        Enum.TryParse<ByteOrder>(o, true, out var v) ? v : throw new ScriptError($"Unknown byte order '{o}'. Use ABCD, CDAB, BADC or DCBA.");

    private static byte Byte(double v, string what) =>
        v is >= 0 and <= 255 && v == Math.Floor(v) ? (byte)v : throw new ScriptError($"{what} must be 0-255, not {v.ToString(Inv)}");

    private static ushort Word(double v, string what) =>
        v is >= 0 and <= 65535 && v == Math.Floor(v) ? (ushort)v : throw new ScriptError($"{what} must be 0-65535, not {v.ToString(Inv)}");

    private static ushort[] Words(JsValue values)
    {
        if (!values.IsArray())
            throw new ScriptError("expected an array of numbers");
        var a = values.AsArray();
        var words = new ushort[(int)a.Length];
        for (int i = 0; i < words.Length; i++)
        {
            var v = a.Get(i);
            words[i] = v.IsNumber() ? Word(v.AsNumber(), $"value [{i}]")
                : v.IsBoolean() ? (ushort)(v.AsBoolean() ? 1 : 0)
                : throw new ScriptError($"value [{i}] is not a number");
        }
        return words;
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(System.Collections.Generic.Dictionary<string, string>))]
internal partial class ScriptJson : System.Text.Json.Serialization.JsonSerializerContext;
