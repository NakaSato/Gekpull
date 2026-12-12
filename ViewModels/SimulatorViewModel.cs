using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO.Ports;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Simulator;

namespace Gekpull.ViewModels;

/// <summary>
/// Slave Simulator tab: transport settings, Start/Stop, the simulated slaves and the 100 ms generator timer.
/// Owns its own <see cref="ModbusSimulatorService"/>; service events are posted to the UI thread here.
/// </summary>
public partial class SimulatorViewModel : ViewModelBase, IDocument, IAsyncDisposable
{
    public const string DefaultName = "Slave Simulator";

    public string DocTitle => Name;

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => DocTitle;

    /// <summary>The network's name: its tab title, and how MCP picks it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DocTitle))]
    public partial string Name { get; set; } = DefaultName;

    partial void OnNameChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            Name = DefaultName;
    }

    /// <summary>Tag of this network's lines in the Traffic log ("SIM", "SIM2", …): requests and answers pair per tag.</summary>
    public string TrafficTag { get; init; } = "SIM";

    /// <summary>The app, for the network list and the New/Remove network buttons (null in tests that build one alone).</summary>
    public ISimulatorHost? Host
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged(nameof(Networks));
            RemoveNetworkCommand.NotifyCanExecuteChanged();
        }
    }

    public ObservableCollection<SimulatorViewModel>? Networks => Host?.Simulators;

    /// <summary>Picking another network in the list opens its tab.</summary>
    public SimulatorViewModel? SwitchTo
    {
        get => this;
        set
        {
            if (value is not null && value != this)
                Host?.Open(value);
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void NewNetwork() => Host?.AddSimulatorNetwork(open: true);

    private bool CanRemoveNetwork() => Host is { Simulators.Count: > 1 };

    [RelayCommand(CanExecute = nameof(CanRemoveNetwork))]
    private async Task RemoveNetwork()
    {
        if (Host is { } host)
            await host.RemoveSimulatorNetworkAsync(this);
    }

    /// <summary>Re-checks whether this network can be removed (the list changed).</summary>
    public void NetworksChanged() => RemoveNetworkCommand.NotifyCanExecuteChanged();

    private readonly DispatcherTimer _generatorTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    public SimulatorViewModel()
    {
        Service.Listening += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            IsListening = true;
            Status = $"Serving {_running?.Describe()}";
        });
        Service.Stopped += (_, ex) =>
        {
            // Stopped fires before StopAsync returns, so this is still the ID of the run that ended.
            // A restart (RestartAround) may start a new run before this Post arrives: ignore it then.
            int run = Volatile.Read(ref _runId);
            Dispatcher.UIThread.Post(() =>
            {
                if (run == _runId)
                    OnStopped(ex);
            });
        };
        _generatorTimer.Tick += (_, _) => TickGenerators();
        _generatorTimer.Start();
        RefreshPorts();
        AddSlaveCore(1, 100);
        SelectedSlave = Slaves[0];
    }

    /// <summary>The slave network. Its Traffic event (background thread) is meant for the Traffic tab.</summary>
    public ModbusSimulatorService Service { get; } = new();

    /// <summary>Raw frames and simulator messages, raised on a background thread. Same as Service.Traffic.</summary>
    public event EventHandler<TrafficEntry>? Traffic
    {
        add => Service.Traffic += value;
        remove => Service.Traffic -= value;
    }

    private SimulatorSettings? _running;
    private int _runId;

    // ---------- choices ----------
    public SimTransport[] Transports { get; } = Enum.GetValues<SimTransport>();
    public int[] BaudRates { get; } = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200];
    public Parity[] Parities { get; } = [Parity.None, Parity.Even, Parity.Odd];
    public int[] DataBitsChoices { get; } = [7, 8];
    public StopBits[] StopBitsChoices { get; } = [StopBits.One, StopBits.Two];
    public ObservableCollection<string> Ports { get; } = [];

    // ---------- transport settings ----------
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNetwork), nameof(IsSerial))]
    public partial SimTransport Transport { get; set; } = SimTransport.Tcp;

    [ObservableProperty] public partial string BindAddress { get; set; } = "127.0.0.1";
    [ObservableProperty] public partial int TcpPort { get; set; } = 1502;
    [ObservableProperty] public partial string? PortName { get; set; }
    [ObservableProperty] public partial int BaudRate { get; set; } = 9600;
    [ObservableProperty] public partial Parity Parity { get; set; } = Parity.None;
    [ObservableProperty] public partial int DataBits { get; set; } = 8;
    [ObservableProperty] public partial StopBits StopBits { get; set; } = StopBits.One;
    /// <summary>RS-485 direction control by RTS on serial transports.</summary>
    [ObservableProperty] public partial RtsControl Rts { get; set; }
    public RtsControl[] RtsChoices { get; } = Enum.GetValues<RtsControl>();

    public bool IsSerial => SimulatorSettings.IsSerialTransport(Transport);
    public bool IsNetwork => !IsSerial;

    partial void OnTransportChanged(SimTransport value)
    {
        // ASCII lines usually run 7E1, RTU 8N1
        if (value == SimTransport.Ascii && DataBits == 8 && Parity == Parity.None)
            (DataBits, Parity) = (7, Parity.Even);
        else if (value == SimTransport.Rtu && DataBits == 7)
            (DataBits, Parity) = (8, Parity.None);
    }

    // ---------- state ----------
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial bool IsListening { get; set; }

    [ObservableProperty] public partial string Status { get; set; } = "Stopped";

    public string StateText => IsListening ? "Running" : IsRunning ? "Starting…" : "Stopped";

    // ---------- slaves ----------
    public ObservableCollection<SimSlaveViewModel> Slaves { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveSlaveCommand))]
    public partial SimSlaveViewModel? SelectedSlave { get; set; }

    /// <summary>Unit ID for the next "Add slave".</summary>
    [ObservableProperty] public partial int NewUnitId { get; set; } = 2;
    [ObservableProperty] public partial int NewRegisterCount { get; set; } = 100;

    public SimSlaveViewModel? FindSlave(int unitId) => Slaves.FirstOrDefault(s => s.UnitId == unitId);

    // ---------- commands ----------

    [RelayCommand]
    private void RefreshPorts()
    {
        var current = PortName;
        Ports.Clear();
        foreach (var p in SerialPort.GetPortNames().Where(p => !p.StartsWith("/dev/tty.", StringComparison.Ordinal)).Order())
            Ports.Add(p);
        PortName = current is not null && Ports.Contains(current) ? current : Ports.FirstOrDefault();
    }

    private bool CanStart() => !IsRunning;

    /// <summary>Starts the slave network with the current settings. Problems show in <see cref="Status"/>.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    public void Start()
    {
        if (Validate() is { } error)
        {
            Status = error;
            return;
        }
        var settings = new SimulatorSettings
        {
            Transport = Transport,
            BindAddress = BindAddress.Trim(),
            TcpPort = TcpPort,
            PortName = PortName ?? "",
            BaudRate = BaudRate,
            Parity = Parity,
            DataBits = DataBits,
            StopBits = StopBits,
            Rts = Rts,
            Slaves = Slaves.Select(s => new SimSlave(s.UnitId, s.Store)).ToArray(),
        };
        try
        {
            Interlocked.Increment(ref _runId);
            Service.Start(settings);
        }
        catch (InvalidOperationException ex)
        {
            Status = ex.Message;
            return;
        }
        _running = settings;
        IsRunning = true;
        IsListening = false;
        Status = $"Starting {settings.Describe()}…";
    }

    private string? Validate()
    {
        if (Slaves.Count == 0)
            return "Add at least one slave.";
        if (IsNetwork)
        {
            if (!IPAddress.TryParse(BindAddress?.Trim(), out _))
                return $"'{BindAddress}' is not an IP address (use 127.0.0.1, or 0.0.0.0 for all interfaces).";
            if (TcpPort is < 1 or > 65535)
                return "Port must be 1-65535.";
        }
        else if (string.IsNullOrEmpty(PortName))
        {
            return "Select a serial port.";
        }
        return null;
    }

    private bool CanStop() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanStop))]
    public async Task Stop()
    {
        Status = "Stopping…";
        await Service.StopAsync();
    }

    private void OnStopped(Exception? ex)
    {
        IsRunning = false;
        IsListening = false;
        _running = null;
        Status = ex is null ? "Stopped" : $"Stopped: {ex.Message}";
    }

    [RelayCommand]
    private async Task AddSlave()
    {
        try
        {
            SelectedSlave = await AddSlaveAsync(NewUnitId, NewRegisterCount);
            Status = IsRunning ? $"Added unit {SelectedSlave.UnitId}; the network was restarted." : $"Added unit {SelectedSlave.UnitId}.";
        }
        catch (InvalidOperationException ex)
        {
            Status = ex.Message;
        }
    }

    /// <summary>
    /// Adds a slave. The NModbus slave list isn't thread-safe, so if the network is running it is
    /// restarted with the new slave (masters reconnect). Throws InvalidOperationException for a bad/duplicate ID.
    /// </summary>
    public async Task<SimSlaveViewModel> AddSlaveAsync(int unitId, int count)
    {
        if (unitId is < 1 or > 247)
            throw new InvalidOperationException("Unit ID must be 1-247.");
        if (FindSlave(unitId) is not null)
            throw new InvalidOperationException($"Unit {unitId} already exists.");
        if (count is < 1 or > SimSlaveViewModel.MaxRegisters)
            throw new InvalidOperationException($"Register count must be 1-{SimSlaveViewModel.MaxRegisters}.");

        var slave = await RestartAround(() => AddSlaveCore((byte)unitId, count));
        NewUnitId = Enumerable.Range(1, 247).FirstOrDefault(id => FindSlave(id) is null, NewUnitId);
        return slave;
    }

    private SimSlaveViewModel AddSlaveCore(byte unitId, int count)
    {
        var slave = new SimSlaveViewModel(unitId, count);
        slave.Store.MasterWrote += (_, e) => Dispatcher.UIThread.Post(() => slave.OnMasterWrote(e));
        slave.Problem += (_, msg) => Status = msg;
        int i = 0;
        while (i < Slaves.Count && Slaves[i].UnitId < unitId)
            i++;
        Slaves.Insert(i, slave);
        return slave;
    }

    private bool CanRemoveSlave() => SelectedSlave is not null;

    [RelayCommand(CanExecute = nameof(CanRemoveSlave))]
    private async Task RemoveSlave()
    {
        if (SelectedSlave is not { } slave)
            return;
        if (IsRunning && Slaves.Count == 1)
        {
            Status = "Stop the simulator before removing the last slave.";
            return;
        }
        int index = Slaves.IndexOf(slave);
        await RestartAround(() => Slaves.Remove(slave));
        SelectedSlave = Slaves.Count == 0 ? null : Slaves[Math.Min(index, Slaves.Count - 1)];
        Status = $"Removed unit {slave.UnitId}.";
    }

    /// <summary>Runs <paramref name="change"/>; if the network is running, stops it first and starts it again after.</summary>
    private async Task<T> RestartAround<T>(Func<T> change)
    {
        bool wasRunning = IsRunning;
        if (wasRunning)
        {
            await Service.StopAsync();
            OnStopped(null); // the posted Stopped is ignored once the new run starts (see _runId)
        }
        var result = change();
        if (wasRunning)
            Start();
        return result;
    }

    // ---------- workspace ----------

    public WorkspaceSimulator ToModel() => new(Transport, BindAddress, TcpPort, PortName, BaudRate, Parity, DataBits, StopBits,
        IsRunning, [.. Slaves.Select(s => s.ToModel())], Name == DefaultName ? null : Name, Rts);

    /// <summary>Replaces the simulator's settings and slaves with saved ones; starts it if it was running when saved.</summary>
    public async Task ApplyAsync(WorkspaceSimulator m)
    {
        if (IsRunning)
        {
            await Service.StopAsync();
            OnStopped(null);
        }
        Slaves.Clear();
        Name = m.Name ?? DefaultName;
        Transport = m.Transport;
        BindAddress = m.BindAddress;
        TcpPort = m.TcpPort;
        BaudRate = m.BaudRate;
        Parity = m.Parity;
        DataBits = m.DataBits;
        StopBits = m.StopBits;
        Rts = m.Rts;
        if (m.PortName is { } port)
        {
            if (!Ports.Contains(port))
                Ports.Add(port);
            PortName = port;
        }
        foreach (var saved in m.Slaves)
        {
            if (saved.UnitId is < 1 or > 247 || FindSlave(saved.UnitId) is not null)
                continue;
            AddSlaveCore(saved.UnitId, saved.RegisterCount).Apply(saved);
        }
        SelectedSlave = Slaves.FirstOrDefault();
        NewUnitId = Enumerable.Range(1, 247).FirstOrDefault(id => FindSlave(id) is null, 1);
        Status = "Stopped";
        if (m.Running && Slaves.Count > 0)
            Start();
    }

    private void TickGenerators()
    {
        long now = Stopwatch.GetTimestamp();
        foreach (var slave in Slaves)
            slave.TickGenerators(now);
    }

    public async ValueTask DisposeAsync()
    {
        _generatorTimer.Stop();
        await Service.DisposeAsync();
    }
}
