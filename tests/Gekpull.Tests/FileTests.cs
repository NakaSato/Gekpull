using System.IO.Ports;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.Tests;

/// <summary>Workspace files and CSV logs.</summary>
public class FileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gekpull-test-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Workspace_round_trips()
    {
        var ws = new Workspace(Workspace.CurrentVersion,
        [
            new WorkspaceConnection("Bench", ConnectionKind.Tcp, null, 9600, Parity.None, 8, StopBits.One, "10.0.0.5", 502, 500,
            [
                new WorkspacePoll("Meter", 3, PollFunction.InputRegisters, 100, 20, 250, true,
                    [new WorkspaceRegister(100, "Voltage", "V", DataFormat.Float32, ByteOrder.CDAB, 0.1, 2, 1, 200, 250,
                        "Phase 1", "#E5484D", "#5516A34A", "Energy")], GroupRows: true),
            ], InterFrameDelayMs: 40, ReadOnly: true, Rts: RtsControl.LowWhileSending),
        ], Scripts: [new WorkspaceScript("s", "log(1)")], AddressMode: AddressMode.Plc);
        var path = Path.Combine(_dir, "a" + Workspace.Extension);
        await ws.SaveAsync(path);
        var back = await Workspace.LoadAsync(path);

        Assert.Equal(ws.Connections[0].Polls[0].Registers[0], back.Connections[0].Polls[0].Registers[0]);
        Assert.Equal("Bench", back.Connections[0].Name);
        Assert.True(back.Connections[0].Polls[0].GroupRows);
        Assert.Equal(40, back.Connections[0].InterFrameDelayMs);
        Assert.True(back.Connections[0].ReadOnly);
        Assert.Equal(RtsControl.LowWhileSending, back.Connections[0].Rts);
        Assert.Equal(AddressMode.Plc, back.AddressMode);
        Assert.Equal("log(1)", back.Scripts![0].Code);
        Assert.Contains("\"Float32\"", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)); // enums as text
    }

    [Fact]
    public async Task Workspace_from_0_3_loads_with_defaults_for_new_settings()
    {
        var path = Path.Combine(_dir, "old.json");
        await File.WriteAllTextAsync(path, """
            {"version": 1, "connections": [{"name": "C", "kind": "Tcp", "baudRate": 9600, "parity": "None", "dataBits": 8,
              "stopBits": "One", "host": "h", "tcpPort": 502, "timeoutMs": 500,
              "polls": [{"name": "P", "slaveId": 1, "function": "HoldingRegisters", "startAddress": 0, "count": 2,
                "intervalMs": 500, "isActive": true, "registers": [{"address": 0, "alias": "A"}]}]}]}
            """, TestContext.Current.CancellationToken);
        var ws = await Workspace.LoadAsync(path);
        Assert.Equal(AddressMode.Protocol, ws.AddressMode);
        Assert.False(ws.Connections[0].Polls[0].GroupRows);
        Assert.Null(ws.Connections[0].Polls[0].Registers[0].Group);
        Assert.Equal(0, ws.Connections[0].InterFrameDelayMs);
        Assert.False(ws.Connections[0].ReadOnly);
        Assert.Equal(RtsControl.Off, ws.Connections[0].Rts);
    }

    [Fact]
    public async Task Workspace_from_a_newer_version_is_refused()
    {
        var path = Path.Combine(_dir, "new.json");
        await File.WriteAllTextAsync(path, """{"version": 99, "connections": []}""", TestContext.Current.CancellationToken);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => Workspace.LoadAsync(path));
        Assert.Contains("newer", ex.Message);
    }

    [Fact]
    public void Csv_quotes_and_rewrites_the_header_when_columns_change()
    {
        var path = Path.Combine(_dir, "log.csv");
        var t = new DateTime(2026, 1, 2, 3, 4, 5, 678);
        using (var csv = new CsvLogger(path))
        {
            csv.Write(t, ["Voltage, L1 (0)", "Status (1)"], ["230.5", "0x0005"]);
            csv.Write(t, ["Voltage, L1 (0)", "Status (1)"], ["231", "0x0005"]);
            csv.Write(t, ["Other (5)"], ["1"]);
            Assert.Equal(3, csv.Rows);
        }
        var lines = File.ReadAllLines(path);
        Assert.Equal(
        [
            "Time,\"Voltage, L1 (0)\",Status (1)",
            "2026-01-02 03:04:05.678,230.5,0x0005",
            "2026-01-02 03:04:05.678,231,0x0005",
            "Time,Other (5)",
            "2026-01-02 03:04:05.678,1",
        ], lines);
    }

    [Fact]
    public void Csv_appends_to_an_existing_file()
    {
        var path = Path.Combine(_dir, "append.csv");
        using (var a = new CsvLogger(path)) a.Write(DateTime.Now, ["A"], ["1"]);
        using (var b = new CsvLogger(path)) b.Write(DateTime.Now, ["A"], ["2"]);
        Assert.Equal(4, File.ReadAllLines(path).Length); // each logger writes its own header
    }
}
