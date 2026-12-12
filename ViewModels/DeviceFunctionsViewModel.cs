using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>An FC08 sub-function in the picker, e.g. "0x0B Return Bus Message Count".</summary>
public sealed record DiagnosticChoice(ushort Sub, string Name)
{
    public bool ChangesDevice => ModbusFunctions.ChangesDevice(Sub);
    public string Label => $"0x{Sub:X2} {Name}{(ChangesDevice ? "  (changes the device)" : "")}";

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => Label;
}

/// <summary>An FC43/14 read device ID code in the picker.</summary>
public sealed record DeviceIdChoice(byte Code, string Name)
{
    public string Label => $"{Code} · {Name}";

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => Label;
}

/// <summary>
/// The Device Functions document: the function codes beyond polling and plain writes, one request at a time,
/// on a chosen connection and slave. Reads: FC43/14 device identification, FC17 report server ID, FC11 comm event
/// counter, FC08 echo and counters. Device writes (FC22 mask write, FC23 read/write, FC08 restart/listen-only/clear)
/// are user actions with their own button; state-changing FC08 also needs the confirm box ticked.
/// Requests go through the connection's polling loop, which re-reads every poll after a write.
/// </summary>
public partial class DeviceFunctionsViewModel : ViewModelBase, IDocument
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly MainViewModel _main;

    public DeviceFunctionsViewModel(MainViewModel main)
    {
        _main = main;
        Diagnostics = [.. ModbusFunctions.DiagnosticNames.Select(kv => new DiagnosticChoice(kv.Key, kv.Value))];
        DeviceIdCodes = [.. ModbusFunctions.DeviceIdCodes.Select(kv => new DeviceIdChoice(kv.Key, kv.Value))];
        SelectedDiagnostic = Diagnostics[0];
        DeviceIdCode = DeviceIdCodes[1];
    }

    public string DocTitle => "Device Functions";

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => DocTitle;

    public ObservableCollection<ConnectionViewModel> Connections => _main.Connections;
    public DiagnosticChoice[] Diagnostics { get; }
    public DeviceIdChoice[] DeviceIdCodes { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SerialOnlyNote))]
    public partial ConnectionViewModel? Connection { get; set; }

    [ObservableProperty] public partial byte SlaveId { get; set; } = 1;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReadDeviceIdCommand), nameof(ReadServerIdCommand), nameof(ReadEventCounterCommand),
        nameof(SendDiagnosticCommand), nameof(MaskWriteCommand), nameof(ReadWriteCommand), nameof(ReadExceptionStatusCommand),
        nameof(ReadFifoCommand), nameof(ReadFileCommand), nameof(WriteFileCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>FC07, FC08, FC11 and FC17 are defined for serial lines; shown when the connection uses MBAP framing.</summary>
    public string? SerialOnlyNote => Connection?.ConnectionKind is ConnectionKind.Tcp or ConnectionKind.Udp
        ? "FC07, FC08, FC11 and FC17 are serial-line functions: Modbus TCP devices usually answer exception 01 (gateways pass them on)."
        : null;

    /// <summary>Results, newest first.</summary>
    public ObservableCollection<string> History { get; } = [];

    // ---------- FC43/14 ----------

    [ObservableProperty] public partial DeviceIdChoice DeviceIdCode { get; set; }
    /// <summary>Object to read with code 4, or where a stream starts.</summary>
    [ObservableProperty] public partial byte DeviceIdObject { get; set; }
    public ObservableCollection<DeviceIdObject> DeviceIdObjects { get; } = [];
    [ObservableProperty] public partial string? DeviceIdStatus { get; set; }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task ReadDeviceId()
    {
        DeviceIdObjects.Clear();
        byte next = DeviceIdCode.Code == 4 ? DeviceIdObject : (byte)0;
        for (int page = 0; page < 16; page++) // a stream that doesn't fit one response continues from NextObjectId
        {
            var r = await SendAsync(ModbusFunctions.ReadDeviceId(DeviceIdCode.Code, next), changes: false);
            if (r.Response is null)
            {
                DeviceIdStatus = r.Error;
                return;
            }
            DeviceIdResponse d;
            try
            {
                d = ModbusFunctions.ParseReadDeviceId(r.Response);
            }
            catch (FormatException ex)
            {
                DeviceIdStatus = ex.Message;
                Log($"FC43/14: {ex.Message}");
                return;
            }
            foreach (var o in d.Objects)
                DeviceIdObjects.Add(o);
            DeviceIdStatus = $"{DeviceIdObjects.Count} objects · conformity 0x{d.Conformity:X2} · {r.Elapsed.TotalMilliseconds:0} ms";
            if (!d.More || DeviceIdCode.Code == 4)
                break;
            next = d.NextObjectId;
        }
        Log($"FC43/14 slave {SlaveId}: " + string.Join(", ", DeviceIdObjects.Select(o => $"{o.Name}={o.Value}")));
    }

    // ---------- FC17 / FC11 ----------

    [ObservableProperty] public partial string? ServerIdText { get; set; }
    [ObservableProperty] public partial string? EventCounterText { get; set; }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task ReadServerId()
    {
        var r = await SendAsync(ModbusFunctions.ReportServerId(), changes: false);
        ServerIdText = Parse(r, pdu =>
        {
            var id = ModbusFunctions.ParseReportServerId(pdu);
            string run = id.Running switch { true => "ON", false => "OFF", _ => "not reported" };
            return $"Server ID 0x{id.ServerId:X2} ({id.ServerId}) · run indicator {run}"
                   + (id.Additional.Length > 0 ? $" · {id.Additional}" : "")
                   + $" · bytes {Convert.ToHexString(id.Data)}";
        });
        Log($"FC17 slave {SlaveId}: {ServerIdText}");
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task ReadEventCounter()
    {
        var r = await SendAsync(ModbusFunctions.GetCommEventCounter(), changes: false);
        EventCounterText = Parse(r, pdu =>
        {
            var (status, events) = ModbusFunctions.ParseCommEventCounter(pdu);
            return $"{events} events · status 0x{status:X4}{(status == 0xFFFF ? " (busy)" : " (ready)")}";
        });
        Log($"FC11 slave {SlaveId}: {EventCounterText}");
    }

    // ---------- FC07 / FC24 ----------

    [ObservableProperty] public partial string? ExceptionStatusText { get; set; }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task ReadExceptionStatus()
    {
        var r = await SendAsync(ModbusFunctions.ReadExceptionStatus(), changes: false);
        ExceptionStatusText = Parse(r, pdu =>
        {
            byte b = ModbusFunctions.ParseExceptionStatus(pdu);
            var on = Enumerable.Range(0, 8).Where(i => (b >> i & 1) != 0).ToList();
            return $"0x{b:X2} · bits {Convert.ToString(b, 2).PadLeft(8, '0')} · on: {(on.Count == 0 ? "none" : string.Join(", ", on))}";
        });
        Log($"FC07 slave {SlaveId}: {ExceptionStatusText}");
    }

    [ObservableProperty] public partial string FifoAddress { get; set; } = "0";
    [ObservableProperty] public partial string? FifoText { get; set; }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task ReadFifo()
    {
        if (!AddressDisplay.TryParse(FifoAddress, 4, out var addr))
        {
            FifoText = "Not a register address.";
            return;
        }
        var r = await SendAsync(ModbusFunctions.ReadFifoQueue(addr), changes: false);
        FifoText = Parse(r, pdu =>
        {
            var v = ModbusFunctions.ParseReadFifoQueue(pdu);
            return v.Length == 0 ? "The queue is empty." : $"{v.Length} queued: " + string.Join(" ", v.Select(x => $"{x} (0x{x:X4})"));
        });
        Log($"FC24 slave {SlaveId}: {FifoText}");
    }

    // ---------- FC20 / FC21 ----------

    [ObservableProperty] public partial int FileNumber { get; set; } = 1;
    [ObservableProperty] public partial int FileRecord { get; set; }
    [ObservableProperty] public partial int FileLength { get; set; } = 4;
    /// <summary>Values for FC21, like FC23's.</summary>
    [ObservableProperty] public partial string FileValues { get; set; } = "";
    [ObservableProperty] public partial string? FileResult { get; set; }

    private bool CheckFile(int length)
    {
        if (FileNumber is < 1 or > 65535 || FileRecord < 0 || length < 1 || FileRecord + length - 1 > ModbusFunctions.MaxFileRecord)
        {
            FileResult = $"Files are 1-65535, records 0-{ModbusFunctions.MaxFileRecord}.";
            return false;
        }
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task ReadFile()
    {
        if (!CheckFile(FileLength))
            return;
        if (FileLength > 124)
        {
            FileResult = "Read at most 124 records at a time.";
            return;
        }
        ushort len = (ushort)FileLength;
        var r = await SendAsync(ModbusFunctions.ReadFileRecord((ushort)FileNumber, (ushort)FileRecord, len), changes: false);
        FileResult = Parse(r, pdu => $"File {FileNumber}, records {FileRecord}-{FileRecord + len - 1}: " +
            string.Join(" ", ModbusFunctions.ParseReadFileRecord(pdu, len)));
        Log($"FC20 slave {SlaveId}: {FileResult}");
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task WriteFile()
    {
        if (!TryParseValues(FileValues, out var values, out var error))
        {
            FileResult = error;
            return;
        }
        if (!CheckFile(values.Length))
            return;
        if (values.Length > 122)
        {
            FileResult = "Write at most 122 records at a time.";
            return;
        }
        var pdu = ModbusFunctions.WriteFileRecord((ushort)FileNumber, (ushort)FileRecord, values);
        var r = await SendAsync(pdu, changes: true);
        FileResult = Parse(r, reply =>
        {
            ModbusFunctions.ParseWriteFileRecord(reply, pdu);
            return $"Wrote {values.Length} records to file {FileNumber} from record {FileRecord}.";
        });
        Log($"FC21 slave {SlaveId}: {FileResult}");
    }

    // ---------- FC08 ----------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiagnosticChangesDevice))]
    public partial DiagnosticChoice SelectedDiagnostic { get; set; }

    /// <summary>The data word, hex (e.g. "A537" for an echo test, "FF00" to also clear the event log on restart).</summary>
    [ObservableProperty] public partial string DiagnosticData { get; set; } = "0000";

    /// <summary>Must be ticked to send a sub-function that changes the device.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendDiagnosticCommand))]
    public partial bool ConfirmDeviceChange { get; set; }

    [ObservableProperty] public partial string? DiagnosticResult { get; set; }

    public bool DiagnosticChangesDevice => SelectedDiagnostic.ChangesDevice;

    partial void OnSelectedDiagnosticChanged(DiagnosticChoice value)
    {
        ConfirmDeviceChange = false;
        SendDiagnosticCommand.NotifyCanExecuteChanged();
    }

    private bool CanSendDiagnostic() => CanSend() && (!DiagnosticChangesDevice || ConfirmDeviceChange);

    [RelayCommand(CanExecute = nameof(CanSendDiagnostic))]
    private async Task SendDiagnostic()
    {
        var sub = SelectedDiagnostic.Sub;
        if (!ushort.TryParse(DiagnosticData.Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, Inv, out var data))
        {
            DiagnosticResult = "Data must be one hex word, e.g. 0000 or A537.";
            return;
        }
        bool silent = ModbusFunctions.ExpectsNoResponse(sub);
        var r = await SendAsync(ModbusFunctions.Diagnostics(sub, data), changes: SelectedDiagnostic.ChangesDevice, noResponse: silent);
        DiagnosticResult = silent
            ? r.Error ?? "Sent. The device is now listen-only: it answers nothing until 0x01 Restart Communications."
            : Parse(r, pdu =>
            {
                var v = ModbusFunctions.ParseDiagnostics(pdu, sub);
                return sub is >= 0x0B and <= 0x12 ? $"{SelectedDiagnostic.Name}: {v}"
                    : v == data ? $"OK · echoed 0x{v:X4}" : $"Answered 0x{v:X4} (sent 0x{data:X4})";
            });
        ConfirmDeviceChange = false;
        Log($"FC08/0x{sub:X2} slave {SlaveId}: {DiagnosticResult}");
    }

    // ---------- FC22 ----------

    [ObservableProperty] public partial string MaskAddress { get; set; } = "0";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(MaskPreview))] public partial string AndMask { get; set; } = "FFFF";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(MaskPreview))] public partial string OrMask { get; set; } = "0000";
    [ObservableProperty] public partial string? MaskResultText { get; set; }

    /// <summary>What happens to the register's bits, e.g. "bits in 0x00F0 are set, 0x000F are cleared, the rest stay".</summary>
    public string MaskPreview
    {
        get
        {
            if (!TryHex(AndMask, out var and) || !TryHex(OrMask, out var or))
                return "AND and OR masks are hex words, e.g. 00F2.";
            ushort keep = and, set = (ushort)(or & ~and), clear = (ushort)(~and & ~or);
            return $"Keeps bits 0x{keep:X4}, sets 0x{set:X4}, clears 0x{clear:X4}. " +
                   $"Example: 0x1234 becomes 0x{ModbusFunctions.MaskResult(0x1234, and, or):X4}.";
        }
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task MaskWrite()
    {
        if (!AddressDisplay.TryParse(MaskAddress, 4, out var addr))
        {
            MaskResultText = "Not a register address.";
            return;
        }
        if (!TryHex(AndMask, out var and) || !TryHex(OrMask, out var or))
        {
            MaskResultText = "AND and OR masks are hex words.";
            return;
        }
        var pdu = ModbusFunctions.MaskWrite(addr, and, or);
        var r = await SendAsync(pdu, changes: true);
        MaskResultText = Parse(r, reply =>
        {
            ModbusFunctions.ParseMaskWrite(reply, pdu);
            return $"Written at {DateTime.Now:HH:mm:ss} · register {AddressDisplay.Format(4, addr)} AND 0x{and:X4} OR 0x{or:X4}";
        });
        Log($"FC22 slave {SlaveId}: {MaskResultText}");
    }

    // ---------- FC23 ----------

    [ObservableProperty] public partial string ReadAddress { get; set; } = "0";
    [ObservableProperty] public partial int ReadCount { get; set; } = 4;
    [ObservableProperty] public partial string WriteAddress { get; set; } = "0";
    /// <summary>Register values to write: decimal (negative = Int16) or 0x hex, separated by spaces or commas.</summary>
    [ObservableProperty] public partial string WriteValues { get; set; } = "";
    [ObservableProperty] public partial string? ReadWriteResult { get; set; }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task ReadWrite()
    {
        if (!AddressDisplay.TryParse(ReadAddress, 4, out var ra) || !AddressDisplay.TryParse(WriteAddress, 4, out var wa))
        {
            ReadWriteResult = "Not a register address.";
            return;
        }
        if (!TryParseValues(WriteValues, out var values, out var error))
        {
            ReadWriteResult = error;
            return;
        }
        if (values.Length is < 1 or > 121 || ReadCount is < 1 or > 125)
        {
            ReadWriteResult = "Write 1-121 registers and read 1-125.";
            return;
        }
        var r = await SendAsync(ModbusFunctions.ReadWriteMultiple(ra, (ushort)ReadCount, wa, values), changes: true);
        ReadWriteResult = Parse(r, pdu =>
        {
            var regs = ModbusFunctions.ParseReadWriteMultiple(pdu, (ushort)ReadCount);
            return $"Wrote {values.Length} at {AddressDisplay.Format(4, wa)} · read from {AddressDisplay.Format(4, ra)}: " +
                   string.Join(" ", regs.Select(v => $"{v} (0x{v:X4})"));
        });
        Log($"FC23 slave {SlaveId}: {ReadWriteResult}");
    }

    /// <summary>"1, 2 0x10 -5" → words; negative numbers are Int16.</summary>
    public static bool TryParseValues(string text, out ushort[] values, out string? error)
    {
        var list = new List<ushort>();
        foreach (var t in text.Split([' ', ',', ';', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && ushort.TryParse(t[2..], NumberStyles.HexNumber, Inv, out var h))
                list.Add(h);
            else if (int.TryParse(t, NumberStyles.AllowLeadingSign, Inv, out var d) && d is >= short.MinValue and <= ushort.MaxValue)
                list.Add(unchecked((ushort)d));
            else
            {
                values = [];
                error = $"'{t}' is not a 16-bit value.";
                return false;
            }
        }
        values = [.. list];
        error = list.Count == 0 ? "Enter the values to write." : null;
        return list.Count > 0;
    }

    // ---------- common ----------

    private bool CanSend() => !IsBusy && Connection is { IsOpen: true };

    /// <summary>Re-evaluates the buttons (the connection opened or closed).</summary>
    public void Refresh()
    {
        ReadDeviceIdCommand.NotifyCanExecuteChanged();
        ReadServerIdCommand.NotifyCanExecuteChanged();
        ReadEventCounterCommand.NotifyCanExecuteChanged();
        SendDiagnosticCommand.NotifyCanExecuteChanged();
        MaskWriteCommand.NotifyCanExecuteChanged();
        ReadWriteCommand.NotifyCanExecuteChanged();
        ReadExceptionStatusCommand.NotifyCanExecuteChanged();
        ReadFifoCommand.NotifyCanExecuteChanged();
        ReadFileCommand.NotifyCanExecuteChanged();
        WriteFileCommand.NotifyCanExecuteChanged();
    }

    partial void OnConnectionChanged(ConnectionViewModel? oldValue, ConnectionViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= OnConnectionPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += OnConnectionPropertyChanged;
        Refresh();
    }

    private void OnConnectionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConnectionViewModel.IsOpen))
            Refresh();
        if (e.PropertyName is nameof(ConnectionViewModel.ConnectionKind))
            OnPropertyChanged(nameof(SerialOnlyNote));
    }

    private async Task<PduExchangeResult> SendAsync(byte[] pdu, bool changes, bool noResponse = false)
    {
        if (Connection is not { } conn)
            return new PduExchangeResult(null, TimeSpan.Zero, "Pick a connection.");
        IsBusy = true;
        try
        {
            return await conn.Service.ExchangePduAsync(SlaveId, pdu, changes, noResponse, "Device Functions");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string Parse(PduExchangeResult r, Func<byte[], string> describe)
    {
        if (r.Response is not { } pdu)
            return $"Failed: {r.Error}";
        try
        {
            return describe(pdu);
        }
        catch (FormatException ex)
        {
            return $"Bad response: {ex.Message}";
        }
    }

    private static bool TryHex(string? s, out ushort v) =>
        ushort.TryParse((s ?? "").Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, Inv, out v);

    private void Log(string line)
    {
        History.Insert(0, $"{DateTime.Now:HH:mm:ss}  {line}");
        while (History.Count > 100)
            History.RemoveAt(History.Count - 1);
    }
}
