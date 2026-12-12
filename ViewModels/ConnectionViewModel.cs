using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO.Ports;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>
/// One master connection (serial port or TCP/UDP endpoint) and the polls it serves. Owns its own
/// <see cref="ModbusPollingService"/>; all polls of this connection run in that one loop, taking turns.
/// Service events arrive on the polling thread and are posted to the UI thread here.
/// </summary>
public partial class ConnectionViewModel : ViewModelBase, IAsyncDisposable
{
    public ConnectionViewModel(string name)
    {
        Name = name;
        Service.DataReceived += (_, r) => Dispatcher.UIThread.Post(() => OnData(r));
        Service.PollFailed += (_, f) => Dispatcher.UIThread.Post(() => OnFailure(f));
        Service.Stopped += (_, ex) => Dispatcher.UIThread.Post(() => OnStopped(ex));
        Polls.CollectionChanged += OnPollsChanged;
        RefreshPorts();
    }

    public ModbusPollingService Service { get; } = new();
    public ObservableCollection<ModbusPollViewModel> Polls { get; } = [];

    // ---- choice lists ----
    public ObservableCollection<string> Ports { get; } = [];
    public int[] BaudRates { get; } = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200];
    public ConnectionKind[] ConnectionKinds { get; } = Enum.GetValues<ConnectionKind>();
    public Parity[] Parities { get; } = [Parity.None, Parity.Even, Parity.Odd, Parity.Mark, Parity.Space];
    public int[] DataBitsOptions { get; } = [7, 8];
    public StopBits[] StopBitsOptions { get; } = [StopBits.One, StopBits.OnePointFive, StopBits.Two];

    // ---- settings (editable while closed) ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Description))]
    public partial string Name { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSerial), nameof(IsNetwork), nameof(Description))]
    public partial ConnectionKind ConnectionKind { get; set; } = ConnectionKind.RtuSerial;

    [ObservableProperty][NotifyPropertyChangedFor(nameof(Description))] public partial string? PortName { get; set; }
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Description))] public partial int BaudRate { get; set; } = 9600;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Description))] public partial Parity Parity { get; set; } = Parity.None;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Description))] public partial int DataBits { get; set; } = 8;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Description))] public partial StopBits StopBits { get; set; } = StopBits.One;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Description))] public partial string Host { get; set; } = "127.0.0.1";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Description))] public partial int TcpPort { get; set; } = 502;
    [ObservableProperty] public partial int TimeoutMs { get; set; } = 500;

    /// <summary>Minimum gap (ms) after a transaction before the next request, 0-1000: for slow devices and RS-485 turnaround.</summary>
    [ObservableProperty] public partial int InterFrameDelayMs { get; set; }
    /// <summary>RS-485 direction control by RTS (serial only).</summary>
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Description))] public partial RtsControl Rts { get; set; }
    public RtsControl[] RtsChoices { get; } = Enum.GetValues<RtsControl>();

    /// <summary>Blocks every device write on this connection (UI, scripts, Send Packet). Can change while connected.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Description))]
    public partial bool IsReadOnly { get; set; }

    partial void OnIsReadOnlyChanged(bool value) => Service.IsReadOnly = value;

    partial void OnTimeoutMsChanged(int value) => TimingChanged();
    partial void OnBaudRateChanged(int value) => TimingChanged();
    partial void OnParityChanged(Parity value) => TimingChanged();
    partial void OnDataBitsChanged(int value) => TimingChanged();
    partial void OnStopBitsChanged(StopBits value) => TimingChanged();

    /// <summary>Settings that change how long frames take (or the broadcast rule): the polls re-check theirs.</summary>
    private void TimingChanged()
    {
        foreach (var p in Polls)
            p.RefreshTiming();
    }

    // ---- state ----
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand))]
    [NotifyPropertyChangedFor(nameof(IsClosed))]
    public partial bool IsOpen { get; set; }

    [ObservableProperty] public partial string Status { get; set; } = "Disconnected";
    [ObservableProperty] public partial Health Health { get; set; } = Health.Idle;
    [ObservableProperty] public partial bool IsExpanded { get; set; } = true;

    public bool IsClosed => !IsOpen;
    public bool IsSerial => ConnectionKind is ConnectionKind.RtuSerial or ConnectionKind.AsciiSerial;
    public bool IsNetwork => !IsSerial;

    /// <summary>The connection described by the current fields.</summary>
    public ConnectionSettings CurrentSettings => new(ConnectionKind, PortName, BaudRate, Parity, DataBits, StopBits, Host.Trim(), TcpPort,
        Math.Clamp(InterFrameDelayMs, 0, 1000), Rts);

    /// <summary>e.g. "RTU /dev/cu.usbserial 9600 8N1", with " · read-only" when writes are blocked.</summary>
    public string Description => CurrentSettings.Describe() + (IsReadOnly ? " · read-only" : "");

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => AccessibleName;

    /// <summary>The tree item's screen-reader name; raised again whenever anything about the connection changes.</summary>
    public string AccessibleName => $"{Name}, {Description}, {Status}";

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName != nameof(AccessibleName))
            OnPropertyChanged(nameof(AccessibleName));
    }

    partial void OnConnectionKindChanged(ConnectionKind value)
    {
        TimingChanged();
        // ASCII is usually 7 data bits, RTU always 8.
        if (value == ConnectionKind.AsciiSerial && DataBits == 8 && Parity == Parity.None)
            (DataBits, Parity) = (7, Parity.Even);
        else if (value == ConnectionKind.RtuSerial && DataBits == 7)
            DataBits = 8;
    }

    [RelayCommand]
    private void RefreshPorts()
    {
        var keep = PortName;
        Ports.Clear();
        foreach (var p in SerialPort.GetPortNames().OrderBy(p => p.Contains("/dev/tty.") ? 1 : 0)) // macOS: cu.* first
            Ports.Add(p);
        PortName = keep is not null && Ports.Contains(keep) ? keep : Ports.FirstOrDefault();
    }

    /// <summary>Why the connection can't open, or null when the settings look valid.</summary>
    public string? Validate()
    {
        if (IsSerial && string.IsNullOrWhiteSpace(PortName)) return "Select a serial port first";
        if (IsNetwork && string.IsNullOrWhiteSpace(Host)) return "Enter a host name or IP address";
        if (IsNetwork && TcpPort is < 1 or > 65535) return "Port must be between 1 and 65535";
        return null;
    }

    [RelayCommand(CanExecute = nameof(IsClosed))]
    private void Connect()
    {
        if (Validate() is { } problem)
        {
            Status = problem;
            Health = Health.Error;
            return;
        }
        foreach (var p in Polls)
            p.ResetCounters();
        var settings = CurrentSettings;
        Service.Start(settings, Math.Clamp(TimeoutMs, 50, 30_000));
        IsOpen = true;
        Health = Health.Ok;
        Status = $"Connected · {Description}";
        PushPolls();
    }

    [RelayCommand(CanExecute = nameof(IsOpen))]
    private Task DisconnectAsync() => Service.StopAsync();

    public WorkspaceConnection ToModel() => new(Name, ConnectionKind, PortName, BaudRate, Parity, DataBits, StopBits,
        Host, TcpPort, TimeoutMs, [.. Polls.Select(p => p.ToModel())], InterFrameDelayMs, IsReadOnly, Rts);

    /// <summary>Applies saved settings (the connection must be closed) and creates its polls.</summary>
    public void Apply(WorkspaceConnection m)
    {
        Name = m.Name;
        ConnectionKind = m.Kind; // first: switching kind may preset data bits/parity
        BaudRate = m.BaudRate;
        Parity = m.Parity;
        DataBits = m.DataBits;
        StopBits = m.StopBits;
        Host = m.Host;
        TcpPort = m.TcpPort;
        TimeoutMs = m.TimeoutMs;
        InterFrameDelayMs = m.InterFrameDelayMs;
        IsReadOnly = m.ReadOnly;
        Rts = m.Rts;
        if (m.PortName is { } port)
        {
            if (!Ports.Contains(port))
                Ports.Add(port); // keep the saved port even if it isn't plugged in now
            PortName = port;
        }
        foreach (var p in m.Polls)
            AddPoll(p.Name).Apply(p);
    }

    /// <summary>Adds a poll (a new document) and returns it.</summary>
    public ModbusPollViewModel AddPoll(string? name = null)
    {
        var poll = new ModbusPollViewModel(this, name ?? NextPollName());
        Polls.Add(poll);
        return poll;
    }

    private string NextPollName()
    {
        for (int i = 1; ; i++)
            if (Polls.All(p => p.Name != $"Poll {i}"))
                return $"Poll {i}";
    }

    /// <summary>Sends the active, valid polls to the polling loop. Called whenever a poll's request changes.</summary>
    public void PushPolls() =>
        Service.SetPolls(IsScanning ? [] : Polls.Where(p => p.IsActive && p.IsValid).Select(p => p.ToRequest()));

    /// <summary>True while the bus scanner uses this connection: polls are paused so the bus is quiet.</summary>
    [ObservableProperty] public partial bool IsScanning { get; set; }

    partial void OnIsScanningChanged(bool value)
    {
        PushPolls();
        if (IsOpen)
            Status = value ? "Scanning the bus (polls paused)" : $"Connected · {Description}";
    }

    private void OnPollsChanged(object? sender, NotifyCollectionChangedEventArgs e) => PushPolls();

    private void OnData(PollResult r)
    {
        Polls.FirstOrDefault(p => p.Id == r.PollId)?.OnData(r);
        UpdateHealth();
    }

    private void OnFailure(PollFailure f)
    {
        if (f.PollId is { } id && Polls.FirstOrDefault(p => p.Id == id) is { } poll)
            poll.OnError(f.Error);
        else
            Status = $"Error: {f.Error.Message}";
        UpdateHealth();
    }

    private void UpdateHealth()
    {
        if (!IsOpen)
            return;
        var active = Polls.Where(p => p.IsActive).ToList();
        Health = active.Count == 0 ? Health.Ok
            : active.All(p => p.Health == Health.Error) ? Health.Error
            : active.Any(p => p.Health is Health.Error or Health.Warning) ? Health.Warning
            : Health.Ok;
    }

    private void OnStopped(Exception? fatal)
    {
        IsOpen = false;
        Health = fatal is null ? Health.Idle : Health.Error;
        Status = fatal is null ? "Disconnected" : $"Failed: {fatal.Message}";
        foreach (var p in Polls)
            p.OnConnectionClosed();
    }

    public async ValueTask DisposeAsync() => await Service.DisposeAsync();
}
