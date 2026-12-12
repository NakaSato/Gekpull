using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

public sealed record FunctionOption(byte Code, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// "Send Packet" tool: builds a request from fields with a live hex preview (CRC/LRC/MBAP computed automatically),
/// or lets the user edit every byte, corrupt the checksum and send the bytes as typed (error injection).
/// Sending goes through <see cref="ModbusPollingService.SendRawAsync"/>, which the polling loop serves on its own
/// thread; this view model never touches the port. Tx/Rx also appear in the Traffic log.
/// </summary>
public partial class PacketBuilderViewModel : ViewModelBase
{
    private readonly ConnectionViewModel _conn;
    private bool _rebuilding;

    /// <param name="conn">The connection packets are sent on.</param>
    /// <param name="defaults">Optional poll whose slave ID and start address prefill the form.</param>
    public PacketBuilderViewModel(ConnectionViewModel conn, ModbusPollViewModel? defaults = null)
    {
        _conn = conn;
        Protocol = conn.Service.ActiveConnection?.Framing ?? conn.CurrentSettings.Framing;
        SlaveId = defaults?.SlaveId ?? 1;
        Address = defaults?.StartAddress ?? 0;
        SelectedFunction = Functions[2];
        Rebuild();
    }

    public FrameProtocol[] Protocols { get; } = Enum.GetValues<FrameProtocol>();

    public FunctionOption[] Functions { get; } =
        new byte[] { 1, 2, 3, 4, 5, 6, 15, 16 }.Select(c => new FunctionOption(c, $"{c:D2} {ModbusFrameDecoder.FunctionName(c)}")).ToArray();

    [ObservableProperty] public partial FrameProtocol Protocol { get; set; }
    [ObservableProperty] public partial byte SlaveId { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesQuantity), nameof(UsesValues), nameof(ValuesHint))]
    public partial FunctionOption SelectedFunction { get; set; }

    [ObservableProperty] public partial ushort Address { get; set; }
    [ObservableProperty] public partial ushort Quantity { get; set; } = 10;
    [ObservableProperty] public partial string ValuesText { get; set; } = "0";
    [ObservableProperty] public partial ushort TransactionId { get; set; } = 1;
    [ObservableProperty] public partial bool CorruptChecksum { get; set; }

    /// <summary>When on, the hex box is editable and is sent exactly as typed; fields no longer overwrite it.</summary>
    [ObservableProperty] public partial bool EditManually { get; set; }

    [ObservableProperty] public partial string HexText { get; set; } = "";
    [ObservableProperty] public partial string WireText { get; set; } = "";
    [ObservableProperty] public partial string PreviewDecoded { get; set; } = "";
    [ObservableProperty] public partial bool PreviewProblem { get; set; }
    [ObservableProperty] public partial int TimeoutMs { get; set; } = 1000;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool IsSending { get; set; }

    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string ResponseHex { get; set; } = "";
    [ObservableProperty] public partial string ResponseDecoded { get; set; } = "";
    [ObservableProperty] public partial bool ResponseProblem { get; set; }

    public bool UsesQuantity => SelectedFunction.Code <= 4;
    public bool UsesValues => !UsesQuantity;
    public bool IsTcp => Protocol == FrameProtocol.Tcp;
    public bool IsAscii => Protocol == FrameProtocol.Ascii;

    public string ValuesHint => SelectedFunction.Code switch
    {
        5 => "1/ON or 0/OFF",
        6 => "one value, e.g. 1234 or 0x04D2",
        15 => "bits, e.g. 1 0 1 1",
        16 => "values, e.g. 100, 0x00FF, 65535",
        _ => "",
    };

    partial void OnProtocolChanged(FrameProtocol value)
    {
        OnPropertyChanged(nameof(IsTcp));
        OnPropertyChanged(nameof(IsAscii));
        if (EditManually)
            UpdatePreview();
        else
            Rebuild();
    }

    partial void OnSlaveIdChanged(byte value) => Rebuild();
    partial void OnSelectedFunctionChanged(FunctionOption value) => Rebuild();
    partial void OnAddressChanged(ushort value) => Rebuild();
    partial void OnQuantityChanged(ushort value) => Rebuild();
    partial void OnValuesTextChanged(string value) => Rebuild();
    partial void OnTransactionIdChanged(ushort value) => Rebuild();
    partial void OnCorruptChecksumChanged(bool value) => Rebuild();
    partial void OnEditManuallyChanged(bool value) => Rebuild();

    partial void OnHexTextChanged(string value)
    {
        if (!_rebuilding)
            UpdatePreview();
    }

    /// <summary>Regenerates the hex from the fields (unless editing manually).</summary>
    [RelayCommand]
    private void Rebuild()
    {
        if (EditManually || SelectedFunction is null)
            return;
        if (!TryParseValues(ValuesText, out var values, out var error) && UsesValues)
        {
            SetPreview("", error!, true);
            return;
        }
        if (SelectedFunction.Code == 16 && values.Count > 123)
        {
            SetPreview("", "FC16 takes at most 123 registers", true);
            return;
        }
        byte[] pdu = ModbusFrameBuilder.BuildPdu(SelectedFunction.Code, Address, Quantity, values);
        byte[] frame = ModbusFrameBuilder.Frame(Protocol, SlaveId, pdu, TransactionId);
        if (CorruptChecksum)
            frame = ModbusFrameBuilder.CorruptChecksum(Protocol, frame);
        _rebuilding = true;
        HexText = ModbusFrameDecoder.FormatBytes(frame, FrameProtocol.Rtu);
        _rebuilding = false;
        UpdatePreview();
    }

    /// <summary>Recomputes CRC / LRC / MBAP length over the bytes as edited.</summary>
    [RelayCommand]
    private void FixChecksum()
    {
        if (!ModbusFrameDecoder.TryParseHex(HexText, out var bytes, out _))
            return;
        HexText = ModbusFrameDecoder.FormatBytes(ModbusFrameBuilder.FixChecksum(Protocol, bytes), FrameProtocol.Rtu);
    }

    private void UpdatePreview()
    {
        if (!ModbusFrameDecoder.TryParseHex(HexText, out var bytes, out var error))
        {
            SetPreview("", $"Invalid hex: {error}", true);
            return;
        }
        if (bytes.Length == 0)
        {
            SetPreview("", "Empty frame", true);
            return;
        }
        byte[] wire = ModbusFrameBuilder.ToWire(Protocol, bytes);
        var decoded = ModbusFrameDecoder.Decode(Protocol, wire, isRequest: true);
        SetPreview(ModbusFrameDecoder.FormatBytes(wire, Protocol), decoded.Text, decoded.IsProblem);
    }

    private void SetPreview(string wire, string decoded, bool problem)
    {
        WireText = wire;
        PreviewDecoded = decoded;
        PreviewProblem = problem;
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        if (!ModbusFrameDecoder.TryParseHex(HexText, out var bytes, out var error) || bytes.Length == 0)
        {
            Status = $"Nothing to send: {error ?? "empty frame"}";
            return;
        }
        var active = _conn.Service.ActiveConnection;
        if (active is null)
        {
            Status = $"Not connected: connect '{_conn.Name}' first (Send Packet uses the open connection).";
            return;
        }

        byte[] wire = ModbusFrameBuilder.ToWire(Protocol, bytes);
        var request = ModbusFrameDecoder.Decode(Protocol, wire, isRequest: true).Request;
        IsSending = true;
        Status = "Sending…";
        ResponseHex = ResponseDecoded = "";
        try
        {
            var result = await _conn.Service.SendRawAsync(wire, TimeoutMs);
            string mismatch = active.Framing != Protocol
                ? $" (note: the connection uses {active.Framing} framing)"
                : "";
            if (result.Response is { } resp)
            {
                ResponseHex = ModbusFrameDecoder.FormatBytes(resp, active.Framing);
                var decoded = ModbusFrameDecoder.Decode(active.Framing, resp, isRequest: false, request);
                ResponseDecoded = decoded.Text;
                ResponseProblem = decoded.IsProblem;
            }
            Status = result.Error is { } err
                ? $"{err}{mismatch}"
                : $"Response: {result.Response!.Length} bytes in {result.Elapsed.TotalMilliseconds:F0} ms{mismatch}";
            if (Protocol == FrameProtocol.Tcp && !EditManually)
                TransactionId = unchecked((ushort)(TransactionId + 1));
        }
        finally
        {
            IsSending = false;
        }
    }

    private bool CanSend() => !IsSending;

    /// <summary>Parses "1, 0x10 200" / "on off" / "true false" into 16-bit values.</summary>
    public static bool TryParseValues(string text, out List<ushort> values, out string? error)
    {
        values = [];
        error = null;
        foreach (var raw in text.Split([' ', ',', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string t = raw.Trim();
            ushort v;
            if (t.Equals("on", StringComparison.OrdinalIgnoreCase) || t.Equals("true", StringComparison.OrdinalIgnoreCase))
                v = 1;
            else if (t.Equals("off", StringComparison.OrdinalIgnoreCase) || t.Equals("false", StringComparison.OrdinalIgnoreCase))
                v = 0;
            else if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                     ? ushort.TryParse(t.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v)
                     : ushort.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
            {
            }
            else if (short.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out short sv))
                v = unchecked((ushort)sv);
            else
            {
                error = $"'{t}' is not a 16-bit value";
                return false;
            }
            values.Add(v);
        }
        if (values.Count == 0)
        {
            error = "Enter at least one value";
            return false;
        }
        if (values.Count > 1968)
        {
            error = "At most 1968 values per request";
            return false;
        }
        return true;
    }
}
