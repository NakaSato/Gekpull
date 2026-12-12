using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.Controls;
using Gekpull.Models;
using NModbus;
using Gekpull.Services;
using Gekpull.Simulator;
using Gekpull.ViewModels;

namespace Gekpull.Tests;

/// <summary>
/// End to end with no hardware: the app's own view models, a simulator on a free TCP port and a master
/// connection polling it. Runs on the headless Avalonia dispatcher ([AvaloniaFact]).
/// </summary>
public sealed class IntegrationTests : IAsyncDisposable
{
    private readonly MainViewModel _vm = new();
    private ConnectionViewModel Conn => _vm.Connections[0];
    private ModbusPollViewModel Poll => Conn.Polls[0];
    private SimSlaveViewModel Unit1 => _vm.Simulator.Slaves[0];

    public async ValueTask DisposeAsync() => await _vm.DisposeAsync();

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task Until(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                Assert.Fail($"Timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }

    /// <summary>Simulator on a free port with unit 1 holding Float32 230.5 at 0, and the master connected to it.</summary>
    private async Task StartBenchAsync()
    {
        int port = FreePort();
        var sim = _vm.Simulator;
        sim.TcpPort = port;
        var r0 = Unit1.Row(SimTable.HoldingRegisters, 0)!;
        r0.Format = DataFormat.Float32;
        Assert.True(Unit1.TrySetValue(r0, "230.5", out _));
        sim.Start();
        await Until(() => sim.IsListening, "simulator listening");

        Conn.ConnectionKind = ConnectionKind.Tcp;
        Conn.Host = "127.0.0.1";
        Conn.TcpPort = port;
        Poll.IntervalMs = 100;
        Conn.ConnectCommand.Execute(null);
        await Until(() => Poll.OkCount > 0, "first successful read");
    }

    [AvaloniaFact]
    public async Task Polls_and_decodes_the_simulator()
    {
        await StartBenchAsync();
        Poll.Registers[0].Format = DataFormat.Float32;
        Poll.Registers[0].Unit = "V";
        await Until(() => Poll.Registers[0].Display == "230.5 V", "Float32 decoded");
        Assert.True(Poll.Registers[1].IsContinuation);
        Assert.Equal(0, Poll.ErrorCount);
    }

    [AvaloniaFact]
    public async Task Two_polls_share_one_connection()
    {
        await StartBenchAsync();
        Unit1.Store.Input.Set(0, [(ushort)4321]);
        var inputs = Conn.AddPoll("Inputs");
        inputs.Function = PollFunction.InputRegisters;
        inputs.Count = 1;
        inputs.IntervalMs = 100;
        await Until(() => inputs.OkCount >= 2 && Poll.OkCount >= 2, "both polls reading");
        Assert.Equal((ushort)4321, inputs.Registers[0].Raw);
    }

    [AvaloniaFact]
    public async Task Write_dialog_writes_scaled_values_and_respects_read_only_tables()
    {
        await StartBenchAsync();
        var row = Poll.Registers[2];
        row.Format = DataFormat.Int16;
        row.Scale = 0.1;
        var w = new WriteValueViewModel(Poll, row) { ValueText = "-12.3" };
        Assert.StartsWith("FC06", w.Preview);
        await w.WriteCommand.ExecuteAsync(null);
        Assert.True(w.ResultOk, w.Result);
        Assert.Equal((ushort)0xFF85, Unit1.Store.Holding.Snapshot(2, 1)[0]);
        w.Detach();

        w.ValueText = "99999";
        Assert.Contains("doesn't fit", w.Warning);

        var inputs = Conn.AddPoll("In");
        inputs.Function = PollFunction.InputRegisters;
        var ro = new WriteValueViewModel(inputs, inputs.Registers[0]);
        Assert.False(ro.WriteCommand.CanExecute(null));
        ro.Detach();
    }

    [AvaloniaFact]
    public async Task Slave_exception_is_reported_in_one_line()
    {
        await StartBenchAsync();
        var far = Conn.AddPoll("Far");
        far.StartAddress = 500;
        far.Count = 1;
        far.IntervalMs = 100;
        await Until(() => far.ErrorCount > 0, "exception response");
        Assert.Equal("Error: Slave exception 2: Illegal data address", far.Status);
    }

    [AvaloniaFact]
    public async Task Connection_survives_a_slave_restart()
    {
        await StartBenchAsync();
        await _vm.Simulator.Stop();
        await Task.Delay(300);
        _vm.Simulator.Start();
        await Until(() => _vm.Simulator.IsListening, "simulator back");
        long before = Poll.OkCount;
        await Until(() => Poll.OkCount > before + 2, "polls recover after the restart");
        Assert.True(Conn.IsOpen);

        // queued work (here a script read) also gets through after a drop
        await _vm.Simulator.Stop();
        _vm.Simulator.Start();
        await Until(() => _vm.Simulator.IsListening, "simulator back again");
        await _vm.Scripts.RunAsync(new ScriptItem("after", "log(modbus.read(1, 0, 1)[0])"));
        Assert.True(Conn.IsOpen, Conn.Status);
        Assert.Equal("17254", Assert.Single(_vm.Scripts.Output)); // 0x4366, first word of 230.5
    }

    [AvaloniaFact]
    public async Task Scanner_finds_the_simulated_units()
    {
        await StartBenchAsync();
        await _vm.Simulator.AddSlaveAsync(5, 10);
        await Until(() => _vm.Simulator.IsListening, "simulator restarted");
        var sc = _vm.Scanner;
        sc.Connection = Conn;
        sc.FromId = 1;
        sc.ToId = 6;
        sc.TimeoutMs = 60;
        sc.Address = 50; // unit 5 only has 10 registers: an exception, but still a device
        var found = await sc.ScanAsync();
        Assert.Equal([1, 5], found.Where(r => r.Found).Select(r => (int)r.SlaveId));
        Assert.Equal(ProbeOutcome.Exception, found.Single(r => r.SlaveId == 5).Outcome);
        Assert.StartsWith("Gekpull · GKP-SIM · 1.0", found.Single(r => r.SlaveId == 1).Identity); // FC43/14 basic
        Assert.False(Conn.IsScanning); // polls resumed
    }

    [AvaloniaFact]
    public async Task Scripts_read_write_and_stop()
    {
        await StartBenchAsync();
        var s = _vm.Scripts;

        await s.RunAsync(new ScriptItem("read", "log(decode(modbus.read(1, 0, 2), 'Float32'))"));
        Assert.Equal("230.5", Assert.Single(s.Output));

        await s.RunAsync(new ScriptItem("blocked", "modbus.write(1, 10, 42)"));
        Assert.Contains("Device writes are off", s.Status);
        Assert.Equal((ushort)0, Unit1.Store.Holding.Snapshot(10, 1)[0]);

        s.AllowWrites = true;
        await s.RunAsync(new ScriptItem("write", "modbus.write(1, 10, 42)"));
        Assert.Equal((ushort)42, Unit1.Store.Holding.Snapshot(10, 1)[0]);

        await s.RunAsync(new ScriptItem("error", "log(1);\nnull.foo()"));
        Assert.StartsWith("Error: line 2", s.Status);

        var loop = s.RunAsync(new ScriptItem("loop", "while (true) {}"));
        await Task.Delay(200);
        s.Stop();
        await loop;
        Assert.Contains("stopped", s.Status);
    }

    [AvaloniaFact]
    public async Task Scripts_run_handlers_on_timers_and_poll_reads()
    {
        await StartBenchAsync();
        var s = _vm.Scripts;

        // a timer that cancels itself, then exit() ends the run without an error
        await s.RunAsync(new ScriptItem("timer", """
            let n = 0;
            const id = every(50, () => { n++; log('tick', n); if (n === 3) { cancel(id); exit(); } });
            log('main done');
            """)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(["main done", "tick 1", "tick 2", "tick 3"], s.Output.Where(l => !l.StartsWith("Waiting")));
        Assert.Contains("finished", s.Status);

        // a poll handler sees each read, and the run lasts until Stop
        var run = s.RunAsync(new ScriptItem("poll", "on('Poll 1', 'x', e => {})"));
        await run;
        Assert.Contains("only event is 'poll'", s.Status);
        await s.RunAsync(new ScriptItem("nopoll", "on('poll', 'Nope', e => {})"));
        Assert.Contains("No poll named 'Nope'", s.Status);

        run = s.RunAsync(new ScriptItem("poll", "on('poll', 'Poll 1', e => log(e.poll, value(e.poll, 0) !== null))"));
        await Until(() => s.Output.Count(l => l == "Poll 1 true") >= 3, "three poll events");
        Assert.True(s.IsRunning);
        s.Stop();
        await run;
        Assert.Contains("stopped", s.Status);
        // handlers are unsubscribed once the run ends
        int lines = s.Output.Count;
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.Equal(lines, s.Output.Count);

        // an error in a handler ends the run with the handler's line
        await s.RunAsync(new ScriptItem("bad", "every(50, () => {\n  null.x;\n})")).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.StartsWith("Error: line 2", s.Status);
        await s.RunAsync(new ScriptItem("fast", "every(10, () => {})"));
        Assert.Contains("at least 50", s.Status);
    }

    [AvaloniaFact]
    public async Task Script_generator_drives_a_simulator_register()
    {
        await StartBenchAsync();
        var row = Unit1.Row(SimTable.HoldingRegisters, 20)!;
        Unit1.SetGenerator(row, new GeneratorSettings { Kind = GeneratorKind.Script, Expression = "(prev ?? 100) + address" });
        Assert.Null(row.GeneratorError);
        Assert.StartsWith("Script: (prev ?? 100) + address", row.GeneratorSummary);
        await Until(() => Unit1.Store.Holding.Snapshot(20, 1)[0] >= 160, "counts up by 20 a tick");
        Assert.Equal(0, Unit1.Store.Holding.Snapshot(20, 1)[0] % 20);

        // globalThis keeps state per register; a function body with return works too
        var r2 = Unit1.Row(SimTable.HoldingRegisters, 21)!;
        Unit1.SetGenerator(r2, new GeneratorSettings { Kind = GeneratorKind.Script,
            Expression = "globalThis.n = (globalThis.n ?? 0) + 1;\nreturn unit * 1000 + Math.min(n, 5);" });
        await Until(() => Unit1.Store.Holding.Snapshot(21, 1)[0] == 1005, "unit and state");

        // a runtime error keeps the last value and shows on the row
        Unit1.SetGenerator(r2, new GeneratorSettings { Kind = GeneratorKind.Script, Expression = "t > 0.15 ? undefinedThing : 7" });
        await Until(() => r2.GeneratorError is not null, "runtime error shown");
        Assert.Equal((ushort)7, Unit1.Store.Holding.Snapshot(21, 1)[0]);
        Assert.Contains("undefinedThing", r2.GeneratorSummary);

        // runaway code is stopped by the time limit; bad syntax doesn't compile
        Unit1.SetGenerator(r2, new GeneratorSettings { Kind = GeneratorKind.Script, Expression = "{ while (true) {} return 1; }" });
        await Until(() => r2.GeneratorError is not null, "timeout shown");
        Assert.True(r2.GeneratorError!.Contains("50 ms") || r2.GeneratorError.Contains("statements"), r2.GeneratorError);
        Unit1.SetGenerator(r2, new GeneratorSettings { Kind = GeneratorKind.Script, Expression = "1 +" });
        Assert.NotNull(r2.GeneratorError);
        Assert.Throws<ScriptGeneratorException>(() => ScriptGenerator.TryCreate("'text'", out _)!.Evaluate(0, 1, 0, double.NaN));

        // the sandbox has no app API and no CLR
        Assert.Throws<ScriptGeneratorException>(() => ScriptGenerator.TryCreate("modbus.read(1, 0)", out _)!.Evaluate(0, 1, 0, 0));
        Assert.Throws<ScriptGeneratorException>(() => ScriptGenerator.TryCreate("System.IO.File", out _)!.Evaluate(0, 1, 0, 0));

        // saved in the workspace and back
        Unit1.SetGenerator(r2, new GeneratorSettings { Kind = GeneratorKind.Script, Expression = "42" });
        var saved = _vm.Simulator.ToModel();
        Assert.Contains(saved.Slaves[0].Holding, r => r.Generator?.Expression == "42");
    }

    [AvaloniaFact]
    public async Task Write_log_records_every_device_write_and_refusal()
    {
        await StartBenchAsync();
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-writes-{Guid.NewGuid():N}.csv");
        try
        {
            Assert.Null(_vm.StartWriteLog(path));
            Assert.True(_vm.IsWriteLogOn);
            Assert.Equal("Write log: " + Path.GetFileName(path), _vm.WriteLogStatus);

            Assert.Null(await Conn.Service.WriteAsync(new WriteRequest(1, false, 10, [42]), "Write Value dialog"));
            Assert.Null(await Conn.Service.WriteAsync(new WriteRequest(1, true, 3, [1]), "Write Value dialog"));
            _vm.Scripts.AllowWrites = true;
            await _vm.Scripts.RunAsync(new ScriptItem("Mine", "modbus.maskWrite(1, 10, 0x00F0, 0x0001)"));
            var bad = await Conn.Service.ExchangePduAsync(1, ModbusFunctions.MaskWrite(9000, 0, 0), changesDevice: true, origin: "Device Functions");
            Assert.NotNull(bad.Error);
            var wire = ModbusFrameBuilder.Frame(FrameProtocol.Tcp, 1, ModbusFrameBuilder.BuildPdu(6, 11, 1, [7]));
            Assert.True((await Conn.Service.SendRawAsync(wire)).Ok);
            await Conn.Service.ExchangePduAsync(1, ModbusFunctions.ReportServerId(), changesDevice: false); // a read: not logged
            Conn.IsReadOnly = true;
            Assert.Equal(ModbusPollingService.ReadOnlyError, await Conn.Service.WriteAsync(new WriteRequest(1, false, 10, [1]), "Write Value dialog"));
            Conn.IsReadOnly = false;

            _vm.StopWriteLog();
            Assert.False(_vm.IsWriteLogOn);
            Assert.Null(await Conn.Service.WriteAsync(new WriteRequest(1, false, 10, [5]), "after")); // log off: not recorded

            var lines = File.ReadAllLines(path);
            Assert.Equal(WriteAuditLog.Header, lines[0]);
            var rows = lines.Skip(1).Select(l => l.Split(',')).ToList();
            Assert.Equal(6, rows.Count);
            Assert.All(rows, r => Assert.Equal("Conn 1", r[1]));
            Assert.All(rows, r => Assert.StartsWith("TCP 127.0.0.1:", r[2]));
            Assert.Equal(["Write Value dialog", "1", "FC06", "10: 42", "OK"], rows[0][3..]);
            Assert.Equal(["Write Value dialog", "1", "FC05", "3: ON", "OK"], rows[1][3..]);
            Assert.Equal(["Script 'Mine'", "1", "FC22", "16 00 0A 00 F0 00 01", "OK"], rows[2][3..]);
            Assert.Equal(["Device Functions", "1", "FC22"], rows[3][3..6]);
            Assert.Contains("Illegal data address", lines[4]);
            Assert.Equal(["Send Packet", "", "raw frame"], rows[4][3..6]);
            Assert.Equal("OK (response 00 01 00 00 00 06 01 06 00 0B 00 07)", rows[4][7]);
            Assert.Equal(["Write Value dialog", "1", "FC06", "10: 1"], rows[5][3..7]);
            Assert.Contains("read-only", lines[6]);

            // turning it on again appends under the same header
            Assert.Null(_vm.StartWriteLog(path));
            Assert.Null(await Conn.Service.WriteAsync(new WriteRequest(1, false, 12, [1, 2, 3]), "again"));
            _vm.StopWriteLog();
            lines = File.ReadAllLines(path);
            Assert.Equal(8, lines.Length);
            Assert.Single(lines, l => l == WriteAuditLog.Header);
            Assert.Contains(",FC16,12: 1 2 3,OK", lines[7]);

            Assert.NotNull(_vm.StartWriteLog(Path.Combine(path, "not-a-folder", "x.csv")));
            Assert.False(_vm.IsWriteLogOn);
        }
        finally
        {
            _vm.StopWriteLog();
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Workspace_restores_open_tabs_and_the_window()
    {
        var second = Conn.AddPoll("Inputs");
        var lineB = _vm.AddSimulatorNetwork(open: false);
        lineB.Name = "Line B";
        foreach (var d in _vm.Documents.ToList())
            _vm.CloseDocumentCommand.Execute(d);
        _vm.Open(_vm.Chart);
        _vm.Open(second);
        _vm.Open(lineB);
        _vm.SelectedConnection = Conn;
        _vm.OpenScannerCommand.Execute(null);
        _vm.Open(second); // the active tab
        var window = new WorkspaceWindow(1500, 900, 40, 60, Maximized: false, TreeWidth: 300);
        _vm.CaptureWindow = () => window;

        var layout = _vm.LayoutToModel();
        Assert.Equal(
            [new WorkspaceDocument("Graph"), new WorkspaceDocument("Poll", "Conn 1", "Inputs"),
             new WorkspaceDocument("Simulator", Name: "Line B"), new WorkspaceDocument("Scanner", "Conn 1")],
            layout.Documents);
        Assert.Equal(1, layout.Active);
        Assert.Equal(window, layout.Window);

        var path = Path.Combine(Path.GetTempPath(), $"gekpull-layout-{Guid.NewGuid():N}{Workspace.Extension}");
        try
        {
            Assert.True(await _vm.SaveWorkspaceAsync(path));
            await _vm.NewWorkspaceCommand.ExecuteAsync(null);
            WorkspaceWindow? applied = null;
            _vm.WindowLayoutRequested += (_, w) => applied = w;
            _vm.Open(_vm.Traffic); // not in the saved layout: closed on load

            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Equal(["Graph", "Inputs", "Line B", "Scanner"], _vm.Documents.Select(d => d.DocTitle == "Bus Scanner" ? "Scanner" : d is ModbusPollViewModel p ? p.Name : d is SimulatorViewModel sv ? sv.Name : d.DocTitle));
            Assert.Equal("Inputs", Assert.IsType<ModbusPollViewModel>(_vm.ActiveDocument).Name);
            Assert.Same(_vm.ActiveDocument, _vm.SelectedTreeItem);
            Assert.Same(_vm.Connections[0], _vm.Scanner.Connection);
            Assert.Equal(window, applied);

            // a tab whose poll is gone is skipped; an unknown kind (newer version) too
            var ws = await Workspace.LoadAsync(path);
            await (ws with { Layout = ws.Layout! with { Documents = [new("Poll", "Conn 1", "Gone"), new("Hologram"), new("Traffic")], Active = 0 } })
                .SaveAsync(path);
            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Same(_vm.Traffic, Assert.Single(_vm.Documents));
            Assert.Same(_vm.Traffic, _vm.ActiveDocument);

            // an older file without a layout opens the first poll, as before
            await (ws with { Layout = null }).SaveAsync(path);
            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Equal("Poll 1", Assert.IsType<ModbusPollViewModel>(_vm.ActiveDocument).Name);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Main_window_saves_and_applies_its_size_and_tree_width()
    {
        var window = new Gekpull.Views.MainWindow { DataContext = _vm, Width = 1240, Height = 760 };
        window.Show();
        var body = window.FindControl<Grid>("Body")!;
        Dispatcher.UIThread.RunJobs();
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-window-{Guid.NewGuid():N}{Workspace.Extension}");
        try
        {
            Assert.True(await _vm.SaveWorkspaceAsync(path));
            var ws = await Workspace.LoadAsync(path);
            var saved = ws.Layout!.Window!;
            Assert.Equal((1240.0, 760.0, 250.0, false), (saved.Width, saved.Height, saved.TreeWidth, saved.Maximized));

            await (ws with { Layout = ws.Layout with { Window = saved with { Width = 1100, Height = 700, TreeWidth = 320 } } }).SaveAsync(path);
            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Equal((1100.0, 700.0), (window.Width, window.Height));
            Assert.Equal(320, body.ColumnDefinitions[0].Width.Value);

            // a damaged size is ignored rather than shrinking the window to nothing
            await (ws with { Layout = ws.Layout with { Window = saved with { Width = 10, Height = 5 } } }).SaveAsync(path);
            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Equal(1100, window.Width);
        }
        finally
        {
            window.Close();
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Workspace_save_and_open_restores_everything()
    {
        await StartBenchAsync();
        Poll.Registers[0].Format = DataFormat.Float32;
        Poll.Registers[0].Alias = "Voltage";
        Unit1.SetGenerator(Unit1.Row(SimTable.HoldingRegisters, 5)!, new GeneratorSettings { Kind = GeneratorKind.Sine });
        _vm.Scripts.Scripts.Add(new ScriptItem("Mine", "log(2)"));

        var path = Path.Combine(Path.GetTempPath(), $"gekpull-it-{Guid.NewGuid():N}{Workspace.Extension}");
        try
        {
            Assert.True(await _vm.SaveWorkspaceAsync(path));
            await _vm.NewWorkspaceCommand.ExecuteAsync(null);
            Assert.Single(_vm.Scripts.Scripts);

            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Equal("Voltage", Conn.Polls[0].Registers[0].Alias);
            Assert.Equal(ConnectionKind.Tcp, Conn.ConnectionKind);
            Assert.True(Unit1.Row(SimTable.HoldingRegisters, 5)!.HasGenerator);
            Assert.Contains(_vm.Scripts.Scripts, x => x.Name == "Mine");
            await Until(() => _vm.Simulator.IsListening, "simulator restarted from the workspace");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Polls_a_Modbus_UDP_slave()
    {
        // an NModbus UDP slave (MBAP frames in datagrams) on a free port
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        var factory = new ModbusFactory();
        var network = factory.CreateSlaveNetwork(udp);
        var slave = factory.CreateSlave(7);
        slave.DataStore.HoldingRegisters.WritePoints(0, [111, 222]);
        network.AddSlave(slave);
        using var cts = new CancellationTokenSource();
        var listening = network.ListenAsync(cts.Token);

        Conn.ConnectionKind = ConnectionKind.Udp;
        Assert.Equal(FrameProtocol.Tcp, Conn.CurrentSettings.Framing);
        Conn.Host = "127.0.0.1";
        Conn.TcpPort = port;
        Poll.SlaveId = 7;
        Poll.Count = 2;
        Poll.IntervalMs = 100;
        Conn.ConnectCommand.Execute(null);
        await Until(() => Poll.OkCount > 1, "UDP reads");
        Assert.Equal((ushort)111, Poll.Registers[0].Raw);
        Assert.Equal((ushort)222, Poll.Registers[1].Raw);
        Assert.StartsWith("UDP 127.0.0.1:", Conn.Description);

        await Conn.DisconnectCommand.ExecuteAsync(null);
        cts.Cancel();
        network.Dispose();
    }

    [AvaloniaFact]
    public async Task Grouped_table_keeps_multi_word_values_together()
    {
        await StartBenchAsync();
        Poll.Count = 6;
        Poll.Registers[0].Format = DataFormat.Float32; // owns 0-1
        Poll.Registers[0].Group = "Energy";
        Poll.Registers[3].Group = "Status";
        Poll.Registers[5].Group = "energy";             // same group, case ignored
        Poll.GroupRows = true;

        string Describe(object x) => x switch
        {
            RegisterGroupHeader h => $"[{h.Name} {h.Count}]",
            RegisterItemViewModel r => r.Address.ToString(),
            _ => "?",
        };
        Assert.Equal("[Energy 3] 0 1 5 [Status 1] 3 [Ungrouped 2] 2 4", string.Join(" ", Poll.TableRows.Select(Describe)));
        Assert.Equal(["Energy", "Status"], Poll.GroupNames);

        Poll.GroupRows = false;
        Assert.Equal(Poll.Registers.Cast<object>(), Poll.TableRows);
        await Until(() => Poll.Registers[0].Display == "230.5", "decoding unaffected by grouping");
    }

    [AvaloniaFact]
    public void Plc_address_mode_changes_what_rows_show_and_what_is_typed()
    {
        try
        {
            Poll.StartAddress = 9;
            _vm.UsePlcAddresses = true;
            Assert.Equal("40010", Poll.Registers[0].AddressText);
            Assert.Equal("40010", Poll.StartAddressText);
            Assert.Equal("Reg 40010", Poll.Registers[0].DisplayName);
            Assert.Contains("40010-40019", Poll.Summary);
            Assert.Equal("40001", Unit1.Row(SimTable.HoldingRegisters, 0)!.AddressText);

            Poll.StartAddressText = "40101";
            Assert.Equal(100, Poll.StartAddress);
            Poll.Function = PollFunction.InputRegisters;
            Assert.Equal("30101", Poll.StartAddressText);
            Assert.Throws<FormatException>(() => Poll.StartAddressText = "0");

            Assert.Equal(AddressMode.Plc, _vm.ToModel().AddressMode);
            _vm.UsePlcAddresses = false;
            Assert.Equal("100", Poll.Registers[0].AddressText);
        }
        finally
        {
            AddressDisplay.Mode = AddressMode.Protocol;
        }
    }

    [AvaloniaFact]
    public async Task Strings_and_byte_formats_end_to_end()
    {
        await StartBenchAsync();
        var sim = Unit1.Row(SimTable.HoldingRegisters, 4)!;
        sim.StringLength = 3;
        sim.Format = DataFormat.String;
        Assert.True(Unit1.TrySetValue(sim, "Pump-1", out var err), err);
        Assert.True(Unit1.Row(SimTable.HoldingRegisters, 6)!.IsContinuation);

        var s = Poll.Registers[4];
        s.StringLength = 3;
        s.Format = DataFormat.String;
        await Until(() => s.Display == "Pump-1", "string decoded");
        Assert.True(Poll.Registers[6].IsContinuation);
        Assert.False(Poll.Registers[7].IsContinuation);
        Assert.Null(s.Value);

        // write a shorter string: the rest is NUL-padded
        var w = new WriteValueViewModel(Poll, s);
        Assert.Equal("Pump-1", w.ValueText);
        w.ValueText = "Fan";
        Assert.Contains("FC16", w.Preview);
        await w.WriteCommand.ExecuteAsync(null);
        Assert.True(w.ResultOk, w.Result);
        Assert.Equal([(ushort)0x4661, (ushort)0x6E00, (ushort)0], Unit1.Store.Holding.Snapshot(4, 3));
        w.Detach();

        // an 8-bit write keeps the other byte
        Unit1.Store.Holding.Set(8, [(ushort)0x12CD]);
        var b = Poll.Registers[8];
        b.Format = DataFormat.UInt8Hi;
        await Until(() => b.Display == "18", "high byte decoded");
        var wb = new WriteValueViewModel(Poll, b) { ValueText = "171" };
        await wb.WriteCommand.ExecuteAsync(null);
        Assert.True(wb.ResultOk, wb.Result);
        Assert.Equal((ushort)0xABCD, Unit1.Store.Holding.Snapshot(8, 1)[0]);
        wb.Detach();
    }

    [AvaloniaFact]
    public async Task Graph_plots_registers_of_several_polls()
    {
        await StartBenchAsync();
        Unit1.Store.Input.Set(0, [(ushort)77]);
        var inputs = Conn.AddPoll("Inputs");
        inputs.Function = PollFunction.InputRegisters;
        inputs.Count = 2;
        inputs.IntervalMs = 100;
        Poll.Registers[0].Format = DataFormat.Float32;

        var chart = _vm.Chart;
        Assert.True(chart.HasSeries); // the first active poll is plotted by default
        chart.UnplotAllCommand.Execute(null);
        Assert.False(chart.HasSeries);
        Assert.True(chart.Plot(Poll, 0));
        Assert.True(chart.Plot(inputs, 0));
        Assert.Equal(["Poll 1 / Reg 0", "Inputs / Reg 0"], chart.PlottedSeries.Select(x => x.Label));

        var seen = new Dictionary<SeriesKey, double>();
        await Until(() =>
        {
            while (chart.TryDequeue(out _, out var pts))
                foreach (var p in pts)
                    seen[p.Key] = p.Value;
            return seen.Count == 2;
        }, "samples from both polls");
        Assert.Equal(230.5, seen[new SeriesKey(Poll.Id, 0)]);
        Assert.Equal(77, seen[new SeriesKey(inputs.Id, 0)]);

        // the selection survives a range change, and is saved in the workspace
        inputs.Count = 3;
        Assert.Contains(chart.PlottedSeries, x => x.Poll == inputs);
        var saved = chart.ToModel();
        Assert.Equal([new WorkspaceChartSeries("Conn 1", "Poll 1", 0), new WorkspaceChartSeries("Conn 1", "Inputs", 0)], saved);

        // the right axis is per series and saved with it
        chart.PlottedSeries.Single(x => x.Poll == inputs).OnRightAxis = true;
        Assert.True(chart.UsesRightAxis);
        Assert.Equal(new WorkspaceChartSeries("Conn 1", "Inputs", 0, RightAxis: true), chart.ToModel()[1]);

        Conn.Polls.Remove(inputs);
        Assert.Single(chart.PlottedSeries);
        Assert.False(chart.UsesRightAxis);
        chart.Apply([new WorkspaceChartSeries("Conn 1", "Poll 1", 2, RightAxis: true)]);
        var only = Assert.Single(chart.PlottedSeries);
        Assert.Equal((ushort)2, only.Row.Address);
        Assert.True(only.OnRightAxis);

        // cursors: clicks place A then B; the readout holds each series' value at both times
        chart.CursorsOn = true;
        Assert.False(chart.Follow);
        chart.PlaceCursor(1);
        chart.PlaceCursor(3);
        Assert.Equal("A 1 s  ·  B 3 s  ·  Δt 2 s", chart.CursorText);
        chart.UpdateReadout([(only, [(0.5, 10.0), (2.0, 12.5)])]);
        var r = Assert.Single(chart.Readout);
        Assert.Equal(("10", "12.5", "2.5"), (r.AtA, r.AtB, r.Delta));
        chart.CursorsOn = false;
        Assert.False(chart.HasCursor);
        Assert.Empty(chart.Readout);
    }

    [AvaloniaFact]
    public async Task Device_functions_against_the_simulator()
    {
        await StartBenchAsync();
        Unit1.VendorName = "Acme";
        var df = _vm.DeviceFunctions;
        _vm.SelectedConnection = Conn;
        _vm.OpenDeviceFunctionsCommand.Execute(null);
        Assert.Same(Conn, df.Connection);
        Assert.NotNull(df.SerialOnlyNote); // Modbus TCP

        await df.ReadDeviceIdCommand.ExecuteAsync(null);
        Assert.Contains(df.DeviceIdObjects, o => o.Name == "VendorName" && o.Value == "Acme");

        await df.ReadServerIdCommand.ExecuteAsync(null);
        Assert.StartsWith("Server ID 0x01", df.ServerIdText);
        await df.ReadEventCounterCommand.ExecuteAsync(null);
        Assert.Contains("events", df.EventCounterText);

        df.SelectedDiagnostic = df.Diagnostics.First(d => d.Sub == 0);
        df.DiagnosticData = "A537";
        await df.SendDiagnosticCommand.ExecuteAsync(null);
        Assert.Equal("OK · echoed 0xA537", df.DiagnosticResult);

        // listen-only changes the device: needs the confirm box, then the slave goes quiet until restarted
        df.SelectedDiagnostic = df.Diagnostics.First(d => d.Sub == 4);
        Assert.False(df.SendDiagnosticCommand.CanExecute(null));
        df.ConfirmDeviceChange = true;
        await df.SendDiagnosticCommand.ExecuteAsync(null);
        Assert.True(Unit1.Store.Counters.ListenOnly);
        df.SelectedDiagnostic = df.Diagnostics.First(d => d.Sub == 1);
        df.ConfirmDeviceChange = true;
        await df.SendDiagnosticCommand.ExecuteAsync(null); // the slave answers 08/01 even in listen-only
        Assert.False(Unit1.Store.Counters.ListenOnly);

        Unit1.Store.Holding.Set(20, [(ushort)0x0012]);
        df.MaskAddress = "20";
        df.AndMask = "00F2";
        df.OrMask = "0025";
        await df.MaskWriteCommand.ExecuteAsync(null);
        Assert.Equal((ushort)0x0017, Unit1.Store.Holding.Snapshot(20, 1)[0]);

        df.WriteAddress = "30";
        df.WriteValues = "5 6";
        df.ReadAddress = "29";
        df.ReadCount = 3;
        await df.ReadWriteCommand.ExecuteAsync(null);
        Assert.Contains("0 (0x0000) 5 (0x0005) 6 (0x0006)", df.ReadWriteResult);
        Assert.Contains("FC23", df.History[0]);

        long ok = Poll.OkCount; // polls timed out while the slave was listen-only; they work again
        await Until(() => Poll.OkCount > ok + 1, "polls reading again");

        Unit1.ExceptionStatus = 0x81;
        await df.ReadExceptionStatusCommand.ExecuteAsync(null);
        Assert.StartsWith("0x81", df.ExceptionStatusText);

        Unit1.Store.Holding.Set(40, [(ushort)2, 11, 22]);
        df.FifoAddress = "40";
        await df.ReadFifoCommand.ExecuteAsync(null);
        Assert.StartsWith("2 queued: 11", df.FifoText);

        df.FileNumber = 3;
        df.FileRecord = 5;
        df.FileValues = "7 8 9";
        await df.WriteFileCommand.ExecuteAsync(null);
        Assert.Equal(new ushort[] { 7, 8, 9 }, Unit1.Store.FileRecords.Read(3, 5, 3));
        df.FileLength = 2;
        await df.ReadFileCommand.ExecuteAsync(null);
        Assert.EndsWith(": 7 8", df.FileResult);
    }

    [AvaloniaFact]
    public async Task Scripts_use_device_functions()
    {
        await StartBenchAsync();
        var s = _vm.Scripts;
        await s.RunAsync(new ScriptItem("id", "log(modbus.deviceInfo(1).VendorName, modbus.serverId(1)[0], modbus.eventCounter(1) > 0)"));
        Assert.Equal("Gekpull 1 true", Assert.Single(s.Output));

        await s.RunAsync(new ScriptItem("blocked", "modbus.maskWrite(1, 3, 0, 1)"));
        Assert.Contains("Device writes are off", s.Status);

        s.AllowWrites = true;
        await s.RunAsync(new ScriptItem("rw", "modbus.maskWrite(1, 3, 0, 9); log(modbus.readWrite(1, 3, 2, 4, [7]))"));
        Assert.Equal("[9,7]", s.Output.Last());

        await s.RunAsync(new ScriptItem("files", "modbus.writeFile(1, 2, 0, [4, 5]); log(modbus.readFile(1, 2, 0, 3), modbus.diagnostics(1, 0, 0x1234), modbus.exceptionStatus(1))"));
        Assert.Equal("[4,5,0] 4660 0", s.Output.Last());

        s.AllowWrites = false;
        await s.RunAsync(new ScriptItem("restart", "modbus.diagnostics(1, 1)"));
        Assert.Contains("Device writes are off", s.Status);
    }

    [AvaloniaFact]
    public async Task Read_only_connection_blocks_every_write_path()
    {
        await StartBenchAsync();
        Conn.IsReadOnly = true;
        Assert.Contains("read-only", Conn.Description);

        Assert.Equal(Gekpull.Services.ModbusPollingService.ReadOnlyError,
            await Conn.Service.WriteAsync(new WriteRequest(1, false, 10, [42])));
        var raw = await Conn.Service.SendRawAsync(Gekpull.Services.ModbusFrameBuilder.Frame(FrameProtocol.Tcp, 1, [6, 0, 10, 0, 42]));
        Assert.Equal(Gekpull.Services.ModbusPollingService.ReadOnlyError, raw.Error);

        var df = _vm.DeviceFunctions;
        df.Connection = Conn;
        df.MaskAddress = "10";
        df.OrMask = "0001";
        await df.MaskWriteCommand.ExecuteAsync(null);
        Assert.Contains("read-only", df.MaskResultText);
        await df.ReadServerIdCommand.ExecuteAsync(null); // reads still work
        Assert.StartsWith("Server ID", df.ServerIdText);

        _vm.Scripts.AllowWrites = true;
        await _vm.Scripts.RunAsync(new ScriptItem("w", "modbus.write(1, 10, 42)"));
        Assert.Contains("read-only", _vm.Scripts.Status);
        Assert.Equal((ushort)0, Unit1.Store.Holding.Snapshot(10, 1)[0]);

        long ok = Poll.OkCount;
        await Until(() => Poll.OkCount > ok, "polls go on");
        Conn.IsReadOnly = false;
        Assert.Null(await Conn.Service.WriteAsync(new WriteRequest(1, false, 10, [42])));
        Assert.Equal((ushort)42, Unit1.Store.Holding.Snapshot(10, 1)[0]);
    }

    [AvaloniaFact]
    public async Task Broadcast_writes_reach_every_slave_on_an_rtu_line()
    {
        var a = new SlaveDataStore(20);
        var b = new SlaveDataStore(20);
        await using var gateway = RtuGateway.Start(new() { [1] = a, [2] = b });
        Conn.ConnectionKind = ConnectionKind.RtuOverTcp;
        Conn.Host = "127.0.0.1";
        Conn.TcpPort = gateway.Port;
        Poll.SlaveId = 0;
        Assert.True(Poll.IsBroadcastRead);
        Assert.False(Poll.IsValid); // not sent: nobody answers a broadcast read
        Assert.Contains("broadcast", Poll.Status);
        Conn.ConnectCommand.Execute(null);

        Assert.Null(await Conn.Service.WriteAsync(new WriteRequest(0, false, 3, [77])));
        Assert.Equal((ushort)77, a.Holding.Snapshot(3, 1)[0]);
        Assert.Equal((ushort)77, b.Holding.Snapshot(3, 1)[0]);
        Assert.Equal(0, gateway.Responses); // no slave answered

        await Assert.ThrowsAsync<IOException>(() => Conn.Service.ReadOnceAsync(0, PollFunction.HoldingRegisters, 0, 1));

        // FC22 to all, then unicast reads over RTU framing
        var r = await Conn.Service.ExchangePduAsync(0, Gekpull.Services.ModbusFunctions.MaskWrite(3, 0xFF00, 0x0001), changesDevice: true);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(new ushort[] { 1 }, await Conn.Service.ReadOnceAsync(2, PollFunction.HoldingRegisters, 3, 1));
        var id = await Conn.Service.ExchangePduAsync(1, Gekpull.Services.ModbusFunctions.ReportServerId(), changesDevice: false);
        Assert.True(id.Ok, id.Error);
    }

    [AvaloniaFact]
    public async Task Frame_gap_spaces_requests_and_response_times_are_shown()
    {
        await StartBenchAsync();
        await Until(() => Poll.ResponseTimeText.Length > 0, "response time shown");
        Assert.Matches(@"^\d+ ms \(min \d+ · avg \d+ · max \d+\)$", Poll.ResponseTimeText);

        await Conn.DisconnectCommand.ExecuteAsync(null);
        await Until(() => !Conn.IsOpen, "disconnected");
        Conn.InterFrameDelayMs = 200;
        Poll.IntervalMs = 50;
        Conn.ConnectCommand.Execute(null);
        await Task.Delay(1100);
        Assert.InRange(Poll.OkCount, 2, 7); // about 5 a second instead of 20
    }

    [AvaloniaFact]
    public void Short_timeouts_on_slow_serial_lines_are_flagged()
    {
        Conn.ConnectionKind = ConnectionKind.RtuSerial;
        Conn.BaudRate = 9600;
        Conn.TimeoutMs = 100;
        Poll.Count = 125;
        Assert.Contains("Use at least 552 ms", Poll.TimingWarning);
        Conn.TimeoutMs = 600;
        Assert.Null(Poll.TimingWarning);
        Conn.ConnectionKind = ConnectionKind.Tcp;
        Conn.TimeoutMs = 100;
        Assert.Null(Poll.TimingWarning); // no wire time to check on TCP
    }

    [AvaloniaTheory]
    [InlineData(SimTransport.Udp, ConnectionKind.Udp)]
    [InlineData(SimTransport.RtuOverTcp, ConnectionKind.RtuOverTcp)]
    [InlineData(SimTransport.RtuOverUdp, ConnectionKind.RtuOverUdp)]
    public async Task Simulator_serves_every_network_transport(SimTransport transport, ConnectionKind kind)
    {
        int port = FreePort(); // free for TCP; on loopback, also free for UDP in practice
        var sim = _vm.Simulator;
        sim.Transport = transport;
        sim.TcpPort = port;
        Unit1.Store.Holding.Set(0, [(ushort)1234, 5678]);
        sim.Start();
        await Until(() => sim.IsListening, "simulator listening");
        Assert.Contains(port.ToString(), sim.Status);

        Conn.ConnectionKind = kind;
        Conn.Host = "127.0.0.1";
        Conn.TcpPort = port;
        Poll.IntervalMs = 100;
        Poll.Count = 2;
        Conn.ConnectCommand.Execute(null);
        await Until(() => Poll.OkCount > 1, "reads over " + transport);
        Assert.Equal((ushort)5678, Poll.Registers[1].Raw);

        // writes, device functions and exceptions in this framing
        Assert.Null(await Conn.Service.WriteAsync(new WriteRequest(1, false, 2, [99])));
        Assert.Equal((ushort)99, Unit1.Store.Holding.Snapshot(2, 1)[0]);
        var id = await Conn.Service.ExchangePduAsync(1, Gekpull.Services.ModbusFunctions.ReportServerId(), changesDevice: false);
        Assert.True(id.Ok, id.Error);
        var bad = await Conn.Service.ExchangePduAsync(1, [3, 0xFF, 0x00, 0, 1], changesDevice: false);
        Assert.Contains("Illegal data address", bad.Error);
        Assert.Equal(0, Poll.ErrorCount);
    }

    [AvaloniaFact]
    public async Task Simulator_faults_reach_the_master()
    {
        await StartBenchAsync();
        var conn = Conn.Service;
        var slave = _vm.Simulator.Slaves[0];

        slave.FaultException = SimSlaveViewModel.ExceptionChoices.First(c => c.Code == 6);
        slave.FaultFrom = 50;
        Assert.Equal("Faults: exception 06 at 50-65535", slave.FaultSummary);
        Assert.Equal(new ushort[] { 0 }, await conn.ReadOnceAsync(1, PollFunction.HoldingRegisters, 49, 1));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => conn.ReadOnceAsync(1, PollFunction.HoldingRegisters, 50, 1));
        Assert.Contains("busy", Gekpull.Services.ModbusFrameDecoder.ErrorText(ex), StringComparison.OrdinalIgnoreCase);
        slave.ClearFaultsCommand.Execute(null);
        Assert.False(slave.HasFaults);

        slave.FaultDelayMs = 150;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await conn.ReadOnceAsync(1, PollFunction.HoldingRegisters, 0, 1);
        Assert.InRange(sw.ElapsedMilliseconds, 140, 450);
        slave.FaultDelayMs = 0;

        slave.FaultDropEvery = 1; // nothing answers: the poll times out
        long errors = Poll.ErrorCount;
        await Until(() => Poll.ErrorCount > errors, "a timeout", 3000);
        slave.FaultDropEvery = 0;
        long ok = Poll.OkCount;
        await Until(() => Poll.OkCount > ok, "polls recover", 3000);

        var model = _vm.Simulator.ToModel();
        Assert.Null(model.Slaves[0].Faults); // cleared faults are not saved
        slave.FaultCorrupt = true;
        Assert.True(_vm.Simulator.ToModel().Slaves[0].Faults!.CorruptChecksum);
    }

    [AvaloniaFact]
    public async Task Corrupt_checksum_fault_is_caught_by_the_master_on_rtu_over_tcp()
    {
        int port = FreePort();
        var sim = _vm.Simulator;
        sim.Transport = SimTransport.RtuOverTcp;
        sim.TcpPort = port;
        sim.Slaves[0].FaultCorrupt = true;
        sim.Start();
        await Until(() => sim.IsListening, "simulator listening");
        Conn.ConnectionKind = ConnectionKind.RtuOverTcp;
        Conn.Host = "127.0.0.1";
        Conn.TcpPort = port;
        Poll.IntervalMs = 100;
        Conn.ConnectCommand.Execute(null);
        await Until(() => Poll.ErrorCount > 0, "a CRC error");
        Assert.Equal(0, Poll.OkCount);
        sim.Slaves[0].FaultCorrupt = false;
        await Until(() => Poll.OkCount > 0, "polls recover", 5000);
    }

    [AvaloniaFact]
    public async Task Bit_grid_and_master_see_the_same_coils()
    {
        await StartBenchAsync();
        Unit1.TableIndex = 2;
        Assert.True(Unit1.IsBitTable);
        Assert.Same(Unit1.CoilRows, Unit1.BitRows);
        Assert.Equal(7, Unit1.CoilRows.Count); // 100 bits, 16 a row
        Assert.Equal(4, Unit1.CoilRows[^1].Bits.Length);

        Unit1.CoilRows[0].Bits[3].IsOn = true; // clicked in the grid
        Assert.Equal(new ushort[] { 0, 0, 0, 1 }, await Conn.Service.ReadOnceAsync(1, PollFunction.Coils, 0, 4));

        Assert.Null(await Conn.Service.WriteAsync(new WriteRequest(1, true, 20, [1]))); // FC05 from the master
        await Until(() => Unit1.CoilRows[1].Bits[4].IsOn, "master write shows in the grid");

        Unit1.TableIndex = 3;
        Assert.Same(Unit1.DiscreteRows, Unit1.BitRows);
        Unit1.DiscreteRows[0].Bits[1].IsOn = true;
        Assert.Equal(new ushort[] { 0, 1 }, await Conn.Service.ReadOnceAsync(1, PollFunction.DiscreteInputs, 0, 2));

        // comments and colours on simulator registers are saved
        var row = Unit1.HoldingRows[4];
        row.Comment = "Setpoint";
        row.SetForegroundCommand.Execute("#2563EB");
        row.SetBackgroundCommand.Execute("");
        var saved = _vm.Simulator.ToModel().Slaves[0];
        var reg = saved.Holding.Single(r => r.Address == 4);
        Assert.Equal(("Setpoint", "#2563EB", (string?)null), (reg.Comment, reg.Foreground, reg.Background));
        Assert.Equal([3, 20], saved.Coils!);
        Assert.Equal([1], saved.DiscreteInputs!);

        var copy = new SimSlaveViewModel(9, 100);
        copy.Apply(saved);
        Assert.Equal("Setpoint", copy.HoldingRows[4].Comment);
        Assert.True(copy.CoilRows[1].Bits[4].IsOn);
    }

    [AvaloniaFact]
    public async Task Several_simulator_networks_serve_at_once()
    {
        await StartBenchAsync(); // network 1: Modbus TCP, unit 1
        var second = _vm.AddSimulatorNetwork(open: true);
        Assert.Equal(("Simulator 2", "SIM2"), (second.Name, second.TrafficTag));
        Assert.NotEqual(_vm.Simulator.TcpPort, second.TcpPort);
        Assert.True(_vm.Simulator.RemoveNetworkCommand.CanExecute(null));
        Assert.Same(second, _vm.ActiveDocument);

        int port = FreePort();
        second.Transport = SimTransport.RtuOverTcp;
        second.TcpPort = port;
        second.Name = "Line B";
        second.Slaves[0].Store.Holding.Set(0, [(ushort)4242]);
        second.Start();
        await Until(() => second.IsListening, "second network listening");
        Assert.True(_vm.Simulator.IsListening);

        var b = _vm.AddConnection("B");
        b.ConnectionKind = ConnectionKind.RtuOverTcp;
        b.Host = "127.0.0.1";
        b.TcpPort = port;
        var pollB = b.AddPoll();
        pollB.IntervalMs = 100;
        b.ConnectCommand.Execute(null);
        await Until(() => pollB.OkCount > 1 && Poll.OkCount > 1, "both masters reading their own network");
        Assert.Equal((ushort)4242, pollB.Registers[0].Raw);
        await Until(() => _vm.Traffic.Lines.Any(l => l.Source == "SIM2") && _vm.Traffic.Lines.Any(l => l.Source == "SIM"),
            "each network tagged in Traffic");

        var path = Path.Combine(Path.GetTempPath(), $"gekpull-it-{Guid.NewGuid():N}{Workspace.Extension}");
        try
        {
            Assert.True(await _vm.SaveWorkspaceAsync(path));
            await _vm.RemoveSimulatorNetworkAsync(second);
            Assert.Single(_vm.Simulators);
            Assert.False(_vm.Simulator.RemoveNetworkCommand.CanExecute(null)); // the last one stays

            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Equal(2, _vm.Simulators.Count);
            var back = _vm.FindSimulator("line b")!;
            Assert.Equal((SimTransport.RtuOverTcp, port), (back.Transport, back.TcpPort));
            Assert.Equal((ushort)4242, back.Slaves[0].Store.Holding.Snapshot(0, 1)[0]);
            await Until(() => back.IsListening && _vm.Simulator.IsListening, "both networks restarted from the workspace");

            // a file with one network (or from an older version) leaves one network
            var one = await Workspace.LoadAsync(path) with { MoreSimulators = null };
            await one.SaveAsync(path);
            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Single(_vm.Simulators);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Address_mod10_and_48_bit_formats_end_to_end()
    {
        await StartBenchAsync();
        void Sim(int address, DataFormat f, string value)
        {
            var row = Unit1.Row(SimTable.HoldingRegisters, address)!;
            row.Format = f;
            Assert.True(Unit1.TrySetValue(row, value, out var error), error);
        }
        Sim(10, DataFormat.Ipv4, "192.168.1.10");
        Sim(12, DataFormat.Mac, "00:1A:2B:3C:4D:5E");
        Sim(15, DataFormat.UInt48M10, "1234567890");
        Sim(18, DataFormat.Int48, "-5");
        Poll.StartAddress = 10;
        Poll.Count = 11;
        Poll.Registers[0].Format = DataFormat.Ipv4;
        Poll.Registers[2].Format = DataFormat.Mac;
        Poll.Registers[5].Format = DataFormat.UInt48M10;
        Poll.Registers[5].Scale = 0.001;
        Poll.Registers[8].Format = DataFormat.Int48;
        await Until(() => Poll.Registers[8].Display == "-5", "48-bit value read");
        Assert.Equal("192.168.1.10", Poll.Registers[0].Display);
        Assert.True(Poll.Registers[1].IsContinuation);
        Assert.Equal("00:1A:2B:3C:4D:5E", Poll.Registers[2].Display);
        Assert.True(Poll.Registers[4].IsContinuation);
        Assert.Equal(1234567.89, Poll.Registers[5].Value!.Value, 6); // scaled Mod10
        Assert.Null(Poll.Registers[0].Value); // an address is not a number: not scaled or plotted
    }

    /// <summary>A serial-to-Ethernet gateway in transparent mode: RTU frames over TCP, answered by the slave engine.</summary>
    private sealed class RtuGateway : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private Task _task = Task.CompletedTask;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Responses;

        public static RtuGateway Start(Dictionary<byte, SlaveDataStore> slaves)
        {
            var g = new RtuGateway();
            g._listener.Start();
            g._task = g.RunAsync(slaves);
            return g;
        }

        private async Task RunAsync(Dictionary<byte, SlaveDataStore> slaves)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                var stream = client.GetStream();
                var rx = new List<byte>();
                var buf = new byte[512];
                while (true)
                {
                    int n = await stream.ReadAsync(buf, _cts.Token);
                    if (n == 0) return;
                    rx.AddRange(buf[..n]);
                    while (Gekpull.Services.ModbusFrameDecoder.ExpectedRequestLength(rx.ToArray()) is { } len && rx.Count >= len)
                    {
                        var frame = rx.GetRange(0, len).ToArray();
                        rx.RemoveRange(0, len);
                        var reply = ModbusSlaveEngine.Dispatch(slaves, frame[0], frame[1..^2]);
                        if (reply is null) continue;
                        var wire = Gekpull.Services.ModbusFrameBuilder.Frame(FrameProtocol.Rtu, frame[0], reply);
                        await stream.WriteAsync(wire, _cts.Token);
                        Interlocked.Increment(ref Responses);
                    }
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested)
            {
            }
            catch (IOException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            await _task;
        }
    }
}
