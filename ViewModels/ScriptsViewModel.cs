using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Scripting;

namespace Gekpull.ViewModels;

/// <summary>One saved script.</summary>
public partial class ScriptItem(string name, string code) : ViewModelBase
{
    [ObservableProperty] public partial string Name { get; set; } = name;
    [ObservableProperty] public partial string Code { get; set; } = code;

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => Name;
}

/// <summary>
/// Scripts tab: a list of JavaScript scripts (saved in the workspace), an editor, Run/Stop and an output log.
/// One script runs at a time, on a background thread (see <see cref="ScriptHost"/>). Log lines are queued and
/// drained by a 100 ms timer, so a chatty loop can't flood the UI thread. Device writes need
/// <see cref="AllowWrites"/>, which is never saved: it is ticked per session.
/// There is deliberately no MCP tool to run scripts (MCP must not reach device writes).
/// </summary>
public partial class ScriptsViewModel : ViewModelBase, IDocument
{
    private const int MaxLines = 2000;
    public const string Example = """
        // Gekpull script (JavaScript). Run it with the Run button; Stop ends it at once.
        // The API list is under "API" above. Example: read a Float32 from slave 1, five times.
        for (let i = 1; i <= 5; i++) {
          const words = modbus.read(1, 0, 2);            // slave 1, address 0, 2 registers (FC03)
          log(`#${i}`, words, '->', decode(words, 'Float32', 'ABCD'));
          sleep(1000);
        }
        """;

    public const string ApiHelp = """
        modbus.read(slave, address, count = 1, { fn: 3, connection })  → [words]   (fn 1-4; also readHolding/readInput)
        modbus.readCoils(slave, address, count) / readDiscrete(...)    → [true/false]
        modbus.write(slave, address, word | [words], { multiple })       FC06 / FC16
        modbus.writeValue(slave, address, value, 'Float32', 'ABCD')      encodes, then FC16
        modbus.writeCoil(slave, address, on)                             FC05
        modbus.maskWrite(slave, address, andMask, orMask)                FC22
        modbus.readWrite(slave, readAddr, readCount, writeAddr, [words]) FC23 → [words read]
        modbus.deviceInfo(slave, { code: 2 })   → { VendorName, ProductCode, … }   FC43/14
        modbus.serverId(slave) → [bytes] (FC17) · modbus.eventCounter(slave) → count (FC11)
        modbus.exceptionStatus(slave) → byte (FC07) · modbus.readFifo(slave, pointer) → [words] (FC24)
        modbus.readFile(slave, file, record, length) → [words] (FC20) · modbus.writeFile(slave, file, record, [words]) FC21
        modbus.diagnostics(slave, sub, data = 0) → word (FC08; restart/listen-only/clear are writes)
        value('Poll 1', address) / raw('Poll 1', address)                a poll's last value (null before the first read)
        sim.get(unit, address, count = 1, 'holding' | 'input')         → [words]
        sim.set(unit, address, value)                                    in the simulator row's format
        sim.setRaw(unit, address, [words])
        decode([words], 'Int32', 'CDAB') / encode(value, 'Float32', 'ABCD')
        sleep(ms)   log(...)   now()
        every(ms, fn) → id   cancel(id)   on('poll', 'Poll 1', e => …)   exit()
            With handlers, the script keeps running after its last line and calls them until Stop or exit().
            e = { poll, time }; read the values with value(e.poll, address).
        Without { connection: 'name' }, Modbus calls use the active poll's connection, else the first open one.
        Writes to devices only work with "Allow device writes" ticked.
        """;

    private readonly MainViewModel _main;
    private readonly ConcurrentQueue<string> _pending = new();
    private readonly DispatcherTimer _drain = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private CancellationTokenSource? _cts;

    public ScriptsViewModel(MainViewModel main)
    {
        _main = main;
        Scripts.Add(new ScriptItem("Example", Example));
        Selected = Scripts[0];
        _drain.Tick += (_, _) => Drain();
        _drain.Start();
    }

    public string DocTitle => "Scripts";

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => DocTitle;
    public string Help => ApiHelp;

    public ObservableCollection<ScriptItem> Scripts { get; } = [];
    public ObservableCollection<string> Output { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(DeleteCommand))]
    public partial ScriptItem? Selected { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(StopCommand))]
    public partial bool IsRunning { get; set; }

    [ObservableProperty] public partial bool AllowWrites { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "Ready";

    [RelayCommand]
    private void New()
    {
        int n = 1;
        while (Scripts.Any(s => s.Name == $"Script {n}")) n++;
        var item = new ScriptItem($"Script {n}", "// \n");
        Scripts.Add(item);
        Selected = item;
    }

    private bool CanDelete() => Selected is not null;

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private void Delete()
    {
        if (Selected is not { } s) return;
        int i = Scripts.IndexOf(s);
        Scripts.Remove(s);
        Selected = Scripts.Count == 0 ? null : Scripts[Math.Min(i, Scripts.Count - 1)];
    }

    private bool CanRun() => !IsRunning && Selected is not null;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task Run() => RunAsync(Selected!);

    /// <summary>Runs a script to the end (or until stopped). Errors end up in <see cref="Status"/> and the output.</summary>
    public async Task RunAsync(ScriptItem script)
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsRunning = true;
        Status = $"Running {script.Name}…";
        Output.Clear();
        _pending.Clear();
        var host = new ScriptHost(_main, line => _pending.Enqueue(line), AllowWrites, $"Script '{script.Name}'");
        var code = script.Code;
        var sw = Stopwatch.StartNew();
        _main.Traffic.Note($"Script '{script.Name}' started");
        try
        {
            await Task.Run(() => host.Run(code, ct), ct);
            Status = $"{script.Name} finished in {sw.Elapsed.TotalSeconds:0.0} s";
        }
        catch (OperationCanceledException)
        {
            Status = $"{script.Name} stopped after {sw.Elapsed.TotalSeconds:0.0} s";
        }
        catch (Exception ex)
        {
            Status = $"Error: {ScriptHost.Describe(ex)}";
            _pending.Enqueue($"✖ {ScriptHost.Describe(ex)}");
        }
        finally
        {
            Drain();
            IsRunning = false;
            _cts.Dispose();
            _cts = null;
            _main.Traffic.Note($"Script '{script.Name}': {Status}");
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Stop() => _cts?.Cancel();

    [RelayCommand]
    private void ClearOutput() => Output.Clear();

    private void Drain()
    {
        while (_pending.TryDequeue(out var line))
            Output.Add(line);
        while (Output.Count > MaxLines)
            Output.RemoveAt(0);
    }

    // ---------- workspace ----------

    public WorkspaceScript[] ToModel() => [.. Scripts.Select(s => new WorkspaceScript(s.Name, s.Code))];

    public void Apply(WorkspaceScript[] scripts)
    {
        Stop();
        Scripts.Clear();
        foreach (var s in scripts)
            Scripts.Add(new ScriptItem(s.Name, s.Code));
        Selected = Scripts.FirstOrDefault();
    }
}
