using Gekpull.Models;
using Gekpull.Services;
using Gekpull.Simulator;

namespace Gekpull.Tests;

/// <summary>The simulator's slave engine and the master's builders/parsers for FC08/11/17/22/23/43, without I/O.</summary>
public sealed class DeviceFunctionTests
{
    private static (Dictionary<byte, SlaveDataStore> Slaves, SlaveDataStore Store) Bench()
    {
        var store = new SlaveDataStore(100);
        return (new Dictionary<byte, SlaveDataStore> { [1] = store }, store);
    }

    private static byte[] Ask(Dictionary<byte, SlaveDataStore> slaves, byte[] pdu, byte unit = 1) =>
        ModbusSlaveEngine.Dispatch(slaves, unit, pdu) ?? throw new Xunit.Sdk.XunitException("no response");

    [Fact]
    public void Reads_and_writes_like_a_normal_slave()
    {
        var (slaves, store) = Bench();
        store.Holding.Set(0, [(ushort)0x1234, 0x5678]);
        Assert.Equal(new byte[] { 3, 4, 0x12, 0x34, 0x56, 0x78 }, Ask(slaves, [3, 0, 0, 0, 2]));
        Assert.Equal(new byte[] { 6, 0, 5, 0, 42 }, Ask(slaves, [6, 0, 5, 0, 42]));
        Assert.Equal((ushort)42, store.Holding.Snapshot(5, 1)[0]);
        Assert.Equal(new byte[] { 0x83, 2 }, Ask(slaves, [3, 0, 99, 0, 2])); // past the end
        Assert.Equal(new byte[] { 0x83, 3 }, Ask(slaves, [3, 0, 0, 0, 0])); // quantity 0
        Assert.Equal(new byte[] { 0x87, 1 }, Ask(slaves, [7])); // unsupported function
    }

    [Fact]
    public void Unknown_units_get_no_answer_and_broadcasts_write_silently()
    {
        var (slaves, store) = Bench();
        Assert.Null(ModbusSlaveEngine.Dispatch(slaves, 9, [3, 0, 0, 0, 1]));
        Assert.Null(ModbusSlaveEngine.Dispatch(slaves, 0, [6, 0, 1, 0, 7]));
        Assert.Equal((ushort)7, store.Holding.Snapshot(1, 1)[0]);
    }

    [Fact]
    public void Mask_write_and_read_write()
    {
        var (slaves, store) = Bench();
        store.Holding.Set(4, [(ushort)0x0012]);
        var mask = ModbusFunctions.MaskWrite(4, 0x00F2, 0x0025); // the spec's example: 0x12 → 0x17
        ModbusFunctions.ParseMaskWrite(Ask(slaves, mask), mask);
        Assert.Equal((ushort)0x0017, store.Holding.Snapshot(4, 1)[0]);
        Assert.Equal((ushort)0x0017, ModbusFunctions.MaskResult(0x0012, 0x00F2, 0x0025));

        // FC23 writes first, so the read sees the new values
        var rw = ModbusFunctions.ReadWriteMultiple(10, 3, 11, [7, 8]);
        Assert.Equal(new ushort[] { 0, 7, 8 }, ModbusFunctions.ParseReadWriteMultiple(Ask(slaves, rw), 3));
    }

    [Fact]
    public void Device_identification_basic_regular_and_one_object()
    {
        var (slaves, store) = Bench();
        store.Identity = new SlaveIdentity { VendorName = "Acme", ProductCode = "X1", Revision = "2.3", ModelName = "M" };

        var basic = ModbusFunctions.ParseReadDeviceId(Ask(slaves, ModbusFunctions.ReadDeviceId(1)));
        Assert.Equal(["Acme", "X1", "2.3"], basic.Objects.Select(o => o.Value));
        Assert.False(basic.More);

        var regular = ModbusFunctions.ParseReadDeviceId(Ask(slaves, ModbusFunctions.ReadDeviceId(2)));
        Assert.Contains(regular.Objects, o => o.Name == "ModelName" && o.Value == "M");
        Assert.DoesNotContain(regular.Objects, o => o.Name == "VendorUrl"); // empty optional objects are left out

        var one = ModbusFunctions.ParseReadDeviceId(Ask(slaves, ModbusFunctions.ReadDeviceId(4, 1)));
        Assert.Equal("X1", Assert.Single(one.Objects).Value);
        Assert.Equal(new byte[] { 0xAB, 2 }, Ask(slaves, ModbusFunctions.ReadDeviceId(4, 0x50)));
        Assert.Equal(new byte[] { 0xAB, 3 }, Ask(slaves, ModbusFunctions.ReadDeviceId(9)));
    }

    [Fact]
    public void Long_identity_is_split_into_pages()
    {
        var (slaves, store) = Bench();
        string big = new('x', 200);
        store.Identity = new SlaveIdentity { ProductName = big, ModelName = big };
        var first = ModbusFunctions.ParseReadDeviceId(Ask(slaves, ModbusFunctions.ReadDeviceId(2)));
        Assert.True(first.More);
        var second = ModbusFunctions.ParseReadDeviceId(Ask(slaves, ModbusFunctions.ReadDeviceId(2, first.NextObjectId)));
        Assert.Contains(first.Objects.Concat(second.Objects), o => o.Name == "ModelName" && o.Value == big);
    }

    [Fact]
    public void Server_id_and_event_counter()
    {
        var (slaves, store) = Bench();
        var id = ModbusFunctions.ParseReportServerId(Ask(slaves, ModbusFunctions.ReportServerId()));
        Assert.Equal(1, id.ServerId); // the unit ID by default
        Assert.True(id.Running);
        Assert.Contains("Gekpull", id.Additional);

        store.Identity = store.Identity with { ServerId = 0x42, RunIndicator = false };
        id = ModbusFunctions.ParseReportServerId(Ask(slaves, ModbusFunctions.ReportServerId()));
        Assert.Equal(0x42, id.ServerId);
        Assert.False(id.Running);

        store.Counters.Clear();
        Ask(slaves, [3, 0, 0, 0, 1]);
        Ask(slaves, [3, 0, 99, 0, 9]); // exception: not an event
        Assert.Equal((ushort)1, ModbusFunctions.ParseCommEventCounter(Ask(slaves, ModbusFunctions.GetCommEventCounter())).Events);
    }

    [Fact]
    public void Diagnostics_counters_listen_only_and_restart()
    {
        var (slaves, store) = Bench();
        Assert.Equal((ushort)0xA537, ModbusFunctions.ParseDiagnostics(Ask(slaves, ModbusFunctions.Diagnostics(0, 0xA537)), 0));
        Ask(slaves, [3, 0, 99, 0, 9]);
        Assert.Equal((ushort)1, ModbusFunctions.ParseDiagnostics(Ask(slaves, ModbusFunctions.Diagnostics(0x0D)), 0x0D)); // exceptions
        Assert.Equal((ushort)4, ModbusFunctions.ParseDiagnostics(Ask(slaves, ModbusFunctions.Diagnostics(0x0B)), 0x0B)); // bus messages, this one included

        Ask(slaves, ModbusFunctions.Diagnostics(0x0A));
        Assert.Equal((ushort)1, ModbusFunctions.ParseDiagnostics(Ask(slaves, ModbusFunctions.Diagnostics(0x0E)), 0x0E));

        Assert.Null(ModbusSlaveEngine.Dispatch(slaves, 1, ModbusFunctions.Diagnostics(0x04)));
        Assert.True(store.Counters.ListenOnly);
        Assert.Null(ModbusSlaveEngine.Dispatch(slaves, 1, [3, 0, 0, 0, 1]));
        Assert.NotNull(ModbusSlaveEngine.Dispatch(slaves, 1, ModbusFunctions.Diagnostics(0x01)));
        Assert.False(store.Counters.ListenOnly);
        Assert.NotNull(ModbusSlaveEngine.Dispatch(slaves, 1, [3, 0, 0, 0, 1]));
    }

    [Fact]
    public void Rtu_frame_lengths_for_new_functions()
    {
        Assert.Equal(4, ModbusFrameDecoder.ExpectedRequestLength([1, 17]));
        Assert.Equal(4, ModbusFrameDecoder.ExpectedRequestLength([1, 11]));
        Assert.Equal(10, ModbusFrameDecoder.ExpectedRequestLength([1, 22]));
        Assert.Equal(7, ModbusFrameDecoder.ExpectedRequestLength([1, 43]));
        Assert.Equal(13 + 4, ModbusFrameDecoder.ExpectedRequestLength([1, 23, 0, 0, 0, 1, 0, 0, 0, 2, 4]));

        var (slaves, _) = Bench();
        var reply = ModbusFrameBuilder.Frame(FrameProtocol.Rtu, 1, Ask(slaves, ModbusFunctions.ReportServerId()));
        Assert.Equal(reply.Length, ModbusFrameDecoder.ExpectedResponseLength(FrameProtocol.Rtu, reply));
        reply = ModbusFrameBuilder.Frame(FrameProtocol.Rtu, 1, Ask(slaves, ModbusFunctions.ReadDeviceId(2)));
        Assert.Equal(reply.Length, ModbusFrameDecoder.ExpectedResponseLength(FrameProtocol.Rtu, reply));
    }

    [Fact]
    public void Traffic_decoder_describes_new_functions()
    {
        var req = ModbusFrameBuilder.Frame(FrameProtocol.Rtu, 1, ModbusFunctions.MaskWrite(4, 0x00F2, 0x0025));
        Assert.Contains("AND 0x00F2", ModbusFrameDecoder.Decode(FrameProtocol.Rtu, req, isRequest: true).Summary);
        var (slaves, _) = Bench();
        var rsp = ModbusFrameBuilder.Frame(FrameProtocol.Rtu, 1, Ask(slaves, ModbusFunctions.ReadDeviceId(1)));
        Assert.Contains("VendorName=\"Gekpull\"", ModbusFrameDecoder.Decode(FrameProtocol.Rtu, rsp, isRequest: false).Summary);
    }

    [Fact]
    public void Read_write_values_parse()
    {
        Assert.True(Gekpull.ViewModels.DeviceFunctionsViewModel.TryParseValues("1, 0x10 -1", out var v, out _));
        Assert.Equal(new ushort[] { 1, 16, 0xFFFF }, v);
        Assert.False(Gekpull.ViewModels.DeviceFunctionsViewModel.TryParseValues("70000", out _, out _));
    }
}
