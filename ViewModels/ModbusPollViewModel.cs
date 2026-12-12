using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO.Ports;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

public partial class ModbusPollViewModel : ViewModelBase
{
    private readonly ModbusPollingService _poller;
    /// <summary>Every row ever created, by address, so names/formats survive changing the range.</summary>
    private readonly Dictionary<ushort, RegisterItemViewModel> _rowCache = [];
    private ushort[]? _lastValues;

    public ModbusPollViewModel(ModbusPollingService poller)
    {
        _poller = poller;
        // These handlers run on the polling thread: hand the work to the UI thread with Post.
        _poller.DataReceived += (_, r) => Dispatcher.UIThread.Post(() => OnData(r));
        _poller.PollFailed += (_, ex) => Dispatcher.UIThread.Post(() => OnError(ex));
        _poller.Stopped += (_, ex) => Dispatcher.UIThread.Post(() => OnStopped(ex));
        RefreshPorts();
        RebuildRows();
    }

    /// <summary>The service this page drives (also used by the packet builder window).</summary>
    public ModbusPollingService Service => _poller;

    public ObservableCollection<string> Ports { get; } = [];
    public int[] BaudRates { get; } = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200];
    public ConnectionKind[] ConnectionKinds { get; } = Enum.GetValues<ConnectionKind>();
    public Parity[] Parities { get; } = [Parity.None, Parity.Even, Parity.Odd, Parity.Mark, Parity.Space];
    public int[] DataBitsOptions { get; } = [7, 8];
    public StopBits[] StopBitsOptions { get; } = [StopBits.One, StopBits.OnePointFive, StopBits.Two];
    public PollFunction[] Functions { get; } = Enum.GetValues<PollFunction>();
    public ObservableCollection<RegisterItemViewModel> Registers { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSerial), nameof(IsNetwork))]
    public partial ConnectionKind ConnectionKind { get; set; } = ConnectionKind.RtuSerial;

    [ObservableProperty] public partial string? PortName { get; set; }
    [ObservableProperty] public partial int BaudRate { get; set; } = 9600;
    [ObservableProperty] public partial Parity Parity { get; set; } = Parity.None;
    [ObservableProperty] public partial int DataBits { get; set; } = 8;
    [ObservableProperty] public partial StopBits StopBits { get; set; } = StopBits.One;
    [ObservableProperty] public partial string Host { get; set; } = "127.0.0.1";
    [ObservableProperty] public partial int TcpPort { get; set; } = 502;
    [ObservableProperty] public partial PollFunction Function { get; set; } = PollFunction.HoldingRegisters;
    [ObservableProperty] public partial int TimeoutMs { get; set; } = 500;
    [ObservableProperty] public partial byte SlaveId { get; set; } = 1;
    [ObservableProperty] public partial ushort StartAddress { get; set; } = 0;
    [ObservableProperty] public partial ushort Count { get; set; } = 10;
    [ObservableProperty] public partial int IntervalMs { get; set; } = 500;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyFormatToAllCommand))]
    public partial RegisterItemViewModel? SelectedRow { get; set; }

    [ObservableProperty] public partial string Status { get; set; } = "Idle";
    [ObservableProperty] public partial long OkCount { get; set; }
    [ObservableProperty] public partial long ErrorCount { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    public partial bool IsPolling { get; set; }

    public bool IsSerial => ConnectionKind is ConnectionKind.RtuSerial or ConnectionKind.AsciiSerial;
    public bool IsNetwork => !IsSerial;

    /// <summary>Largest Count for the selected function: 2000 bits or 125 registers.</summary>
    public int MaxCount => PollSettings.MaxCount(Function);

    /// <summary>The connection described by the current fields.</summary>
    public ConnectionSettings CurrentConnection => new(ConnectionKind, PortName, BaudRate, Parity, DataBits, StopBits, Host.Trim(), TcpPort);

    partial void OnStartAddressChanged(ushort value) => RebuildRows();
    partial void OnCountChanged(ushort value) => RebuildRows();
    partial void OnFunctionChanged(PollFunction value) => RebuildRows();

    partial void OnConnectionKindChanged(ConnectionKind value)
    {
        // ASCII is usually 7 data bits, RTU always 8.
        if (value == ConnectionKind.AsciiSerial && DataBits == 8 && Parity == Parity.None)
            (DataBits, Parity) = (7, Parity.Even);
        else if (value == ConnectionKind.RtuSerial && DataBits == 7)
            DataBits = 8;
    }

    private void RebuildRows()
    {
        var selected = SelectedRow;
        Registers.Clear();
        int n = Math.Min((int)Count, MaxCount);
        for (int i = 0; i < n && StartAddress + i <= ushort.MaxValue; i++)
        {
            ushort addr = (ushort)(StartAddress + i);
            if (!_rowCache.TryGetValue(addr, out var row))
            {
                row = new RegisterItemViewModel(addr);
                row.SettingsChanged += (_, _) => Redecode();
                _rowCache[addr] = row;
            }
            row.Display = "";
            row.IsAlarm = row.IsContinuation = false;
            Registers.Add(row);
        }
        _lastValues = null;
        SelectedRow = selected is not null && Registers.Contains(selected) ? selected : null;
    }

    [RelayCommand]
    private void RefreshPorts()
    {
        Ports.Clear();
        foreach (var p in SerialPort.GetPortNames())
            Ports.Add(p);
        PortName ??= Ports.Count > 0 ? Ports[0] : null;
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        if (IsSerial && string.IsNullOrWhiteSpace(PortName))
        {
            Status = "Select a serial port first";
            return;
        }
        if (IsNetwork && string.IsNullOrWhiteSpace(Host))
        {
            Status = "Enter a host name or IP address";
            return;
        }
        if (IsNetwork && TcpPort is < 1 or > 65535)
        {
            Status = "Port must be between 1 and 65535";
            return;
        }
        if (Count == 0 || Count > MaxCount)
        {
            Status = $"Count must be between 1 and {MaxCount}";
            return;
        }

        OkCount = ErrorCount = 0;
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(IntervalMs, 100, 60_000));
        var connection = CurrentConnection;
        _poller.Start(new PollSettings(connection, SlaveId, StartAddress, Count, interval,
            Math.Clamp(TimeoutMs, 50, 30_000), Function));

        IsPolling = true;
        Status = $"Polling {connection.Describe()} every {interval.TotalMilliseconds} ms";
    }

    private bool CanStart() => !IsPolling;

    [RelayCommand(CanExecute = nameof(IsPolling))]
    private Task StopAsync() => _poller.StopAsync();

    /// <summary>Copy the selected row's format, byte order, scale, offset and decimals to every row.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ApplyFormatToAll()
    {
        if (SelectedRow is not { } src)
            return;
        foreach (var row in Registers)
            if (row != src)
                row.CopySettingsFrom(src);
    }

    private bool HasSelection() => SelectedRow is not null;

    /// <summary>
    /// Engineering value per index of <paramref name="r"/> (null for continuation registers),
    /// using the current row settings. Used by the chart.
    /// </summary>
    public double?[] ComputeEngineering(PollResult r)
    {
        var result = new double?[r.Values.Length];
        int i = 0;
        while (i < r.Values.Length)
        {
            if (!_rowCache.TryGetValue((ushort)(r.StartAddress + i), out var row))
            {
                i++;
                continue;
            }
            int w = RegisterDecoder.WordCount(row.Format);
            if (i + w <= r.Values.Length)
                result[i] = row.Engineering(r.Values.AsSpan(i, w));
            i += w;
        }
        return result;
    }

    private void OnData(PollResult r)
    {
        if (r.StartAddress != StartAddress)
            return; // stale sample from before a range change
        _lastValues = r.Values;
        Redecode();
        OkCount++;
        Status = $"OK  {r.Timestamp:HH:mm:ss.fff}";
    }

    /// <summary>Re-run decoding for the last values (after new data or a settings change).</summary>
    private void Redecode()
    {
        if (_lastValues is not { } values)
            return;

        int n = Math.Min(values.Length, Registers.Count);
        for (int k = 0; k < n; k++)
            Registers[k].Raw = values[k];

        int i = 0;
        while (i < n)
        {
            var row = Registers[i];
            int w = RegisterDecoder.WordCount(row.Format);
            row.ShowDecoded(values.AsSpan(i, Math.Min(w, n - i)));
            for (int k = 1; k < w && i + k < n; k++)
                Registers[i + k].ShowContinuation(row);
            i += w;
        }
    }

    private void OnError(Exception ex)
    {
        ErrorCount++;
        Status = $"Error: {ex.Message}";
    }

    private void OnStopped(Exception? fatal)
    {
        IsPolling = false;
        Status = fatal is null ? "Stopped" : $"Stopped: {fatal.Message}";
    }
}
