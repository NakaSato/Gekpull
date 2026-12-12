using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>
/// "Write value" dialog for one row of a poll: the user types a value in the row's own units (scale, offset,
/// format and byte order are undone), sees the exact request and what the device will read back, and only
/// then writes it. Holding registers use FC06/FC16 and coils FC05/FC15. Input registers and discrete inputs are
/// read-only. The write goes through the connection's polling loop, which re-reads every poll afterwards.
/// </summary>
public partial class WriteValueViewModel : ViewModelBase
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private WriteRequest? _request;

    public WriteValueViewModel(ModbusPollViewModel poll, RegisterItemViewModel row)
    {
        Poll = poll;
        Row = row;
        Coils = poll.Function == PollFunction.Coils;
        IsWritable = poll.Function is PollFunction.Coils or PollFunction.HoldingRegisters;
        CoilOn = row.Raw == 0; // offer the opposite of the current state
        ValueText = row.Value is { } v ? v.ToString("G15", Inv)
            : row.Format == DataFormat.Hex16 ? $"0x{row.Raw:X4}"
            : !row.SupportsScaling && row.Display.Length > 0 && !row.Display.StartsWith('(') ? row.Display // string, date, bits
            : row.Raw.ToString(Inv);
        Poll.Connection.PropertyChanged += OnConnectionChanged;
        Update();
    }

    private void OnConnectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionViewModel.IsOpen))
            Update();
    }

    /// <summary>Call when the dialog closes (the connection outlives it).</summary>
    public void Detach() => Poll.Connection.PropertyChanged -= OnConnectionChanged;

    public ModbusPollViewModel Poll { get; }
    public RegisterItemViewModel Row { get; }
    public bool Coils { get; }
    public bool IsRegister => !Coils;
    public bool IsWritable { get; }
    public bool IsReadOnly => !IsWritable;

    /// <summary>Where the write goes, e.g. "Meter bus · TCP 127.0.0.1:1502 · slave 1".</summary>
    public string Target => $"{Poll.Connection.Name} · {Poll.Connection.Description} · slave {Poll.SlaveId}";

    /// <summary>What is written, e.g. "Voltage L1 · address 0 · Float32 ABCD · ×0.1".</summary>
    public string What
    {
        get
        {
            if (Coils)
                return $"Coil {Row.Address}";
            var s = $"{Row.DisplayName} · address {Row.Address} · {Row.Format}";
            if (Row.IsString) s += $" ({Row.WordCount} registers)";
            if (Row.UsesByteOrder) s += $" {Row.ByteOrder}";
            if (Row.SupportsScaling && (Row.Scale != 1 || Row.Offset != 0))
                s += $" · raw × {Row.Scale.ToString(Inv)}" + (Row.Offset != 0 ? $" + {Row.Offset.ToString(Inv)}" : "");
            if (!string.IsNullOrWhiteSpace(Row.Unit)) s += $" · {Row.Unit}";
            return s;
        }
    }

    public string Current => Coils ? (Row.Raw != 0 ? "ON" : "OFF") : Row.Display.Length > 0 ? Row.Display : "(not read yet)";

    [ObservableProperty] public partial string ValueText { get; set; }
    [ObservableProperty] public partial bool CoilOn { get; set; }
    /// <summary>Use FC16/FC15 even for one register or coil (some devices only accept those).</summary>
    [ObservableProperty] public partial bool ForceMultiple { get; set; }

    [ObservableProperty] public partial string Preview { get; set; } = "";
    [ObservableProperty] public partial string? Warning { get; set; }
    [ObservableProperty] public partial string? Result { get; set; }
    [ObservableProperty] public partial bool ResultOk { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(WriteCommand))]
    public partial bool IsBusy { get; set; }

    partial void OnValueTextChanged(string value) => Update();
    partial void OnCoilOnChanged(bool value) => Update();
    partial void OnForceMultipleChanged(bool value) => Update();

    private void Update()
    {
        _request = null;
        Warning = null;
        if (!IsWritable)
        {
            Preview = $"{(Poll.Function == PollFunction.InputRegisters ? "Input registers" : "Discrete inputs")} are read-only in Modbus.";
        }
        else if (Coils)
        {
            _request = new WriteRequest(Poll.SlaveId, true, Row.Address, [(ushort)(CoilOn ? 1 : 0)], ForceMultiple);
            Preview = Describe(_request);
        }
        else if (Encode(out var words, out var problem) is false)
        {
            Preview = problem;
        }
        else if (Row.Address + words.Length - 1 > ushort.MaxValue)
        {
            Preview = $"{Row.Format} at {Row.Address} runs past address 65535.";
        }
        else
        {
            _request = new WriteRequest(Poll.SlaveId, false, Row.Address, words, ForceMultiple);
            Preview = Describe(_request) + $"\nReads back as: {ReadBack(words)}";
            if (RegisterDecoder.IsByte(Row.Format))
                Preview += $"\nThe other byte keeps its last read value (register was 0x{Row.Raw:X4}).";
        }
        if (_request is not null && !Poll.Connection.IsOpen)
            Warning = $"{Poll.Connection.Name} is not connected. Connect it to write.";
        WriteCommand.NotifyCanExecuteChanged();
    }

    private static string Describe(WriteRequest r) =>
        $"FC{r.FunctionCode:D2} {ModbusFrameDecoder.FunctionName(r.FunctionCode)} · slave {r.SlaveId} · address {r.Address}\n" +
        (r.Coils
            ? $"Value: {(r.Values[0] != 0 ? "ON (0xFF00)" : "OFF (0x0000)")}"
            : $"Registers: {string.Join(' ', r.Values.Select(v => $"0x{v:X4}"))}");

    /// <summary>Turns ValueText (engineering units) into register words in the row's format and byte order.</summary>
    private bool Encode(out ushort[] words, out string problem)
    {
        problem = "";
        words = [];
        if (Row.IsString)
        {
            if (RegisterEncoder.TryParse(ValueText, Row.Format, Row.ByteOrder, out words, Row.StringLength))
                return true;
            problem = $"Text must be ASCII and at most {2 * Row.WordCount} characters ({Row.WordCount} registers).";
            return false;
        }
        var text = ValueText?.Trim() ?? "";
        bool scaled = Row.SupportsScaling && (Row.Scale != 1 || Row.Offset != 0);
        if (!scaled)
        {
            if (RegisterEncoder.TryParse(text, Row.Format, Row.ByteOrder, out words))
            {
                MergeByte(words);
                return CheckRange(words, double.TryParse(text, NumberStyles.Float, Inv, out var d) ? d : null);
            }
            problem = $"'{text}' is not a valid {Row.Format} value.";
            return false;
        }
        if (!double.TryParse(text, NumberStyles.Float, Inv, out var eng) || !double.IsFinite(eng))
        {
            problem = $"'{text}' is not a number.";
            return false;
        }
        if (Row.Scale == 0)
        {
            problem = "This register's scale is 0, so no raw value gives that reading.";
            return false;
        }
        double raw = (eng - Row.Offset) / Row.Scale;
        if (Row.Format is not (DataFormat.Float32 or DataFormat.Float64))
            raw = Math.Round(raw, MidpointRounding.AwayFromZero);
        words = RegisterEncoder.Encode(raw, Row.Format, Row.ByteOrder);
        MergeByte(words);
        return CheckRange(words, eng);
    }

    /// <summary>8-bit formats write the whole register: keep the other byte as last read.</summary>
    private void MergeByte(ushort[] words)
    {
        if (words.Length == 1)
            words[0] = RegisterEncoder.MergeByte(Row.Format, words[0], Row.Raw);
    }

    /// <summary>Warns when the device would not read back what was typed (out of range, rounding, float precision).</summary>
    private bool CheckRange(ushort[] words, double? wanted)
    {
        if (wanted is not { } w || Row.Engineering(words) is not { } back)
            return true;
        double tolerance = Row.Format switch
        {
            DataFormat.Float32 => Math.Abs(w) * 1e-6,
            DataFormat.Float64 => Math.Abs(w) * 1e-12,
            _ => Row.SupportsScaling ? Math.Abs(Row.Scale) / 2 : 0.5,
        };
        if (Math.Abs(back - w) > tolerance + 1e-12)
            Warning = $"{w.ToString("G15", Inv)} doesn't fit {Row.Format}: the device will read {back.ToString("G15", Inv)}.";
        return true;
    }

    private string ReadBack(ushort[] words) =>
        RegisterDecoder.TryDecode(words, Row.Format, Row.ByteOrder, out var v, out var exact)
            ? Row.SupportsScaling && (Row.Scale != 1 || Row.Offset != 0)
                ? $"{(v * Row.Scale + Row.Offset).ToString("G15", Inv)}{(string.IsNullOrWhiteSpace(Row.Unit) ? "" : " " + Row.Unit)} (raw {exact})"
                : $"{exact}{(string.IsNullOrWhiteSpace(Row.Unit) ? "" : " " + Row.Unit)}"
            : "?";

    private bool CanWrite() => _request is not null && Poll.Connection.IsOpen && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanWrite))]
    private async Task Write()
    {
        if (_request is not { } request)
            return;
        IsBusy = true;
        Result = "Writing…";
        ResultOk = false;
        string? error = await Poll.Connection.Service.WriteAsync(request, "Write Value dialog");
        IsBusy = false;
        ResultOk = error is null;
        Result = error is null
            ? $"Written at {DateTime.Now:HH:mm:ss}."
            : $"Write failed: {error.ReplaceLineEndings(" ")}";
    }
}
