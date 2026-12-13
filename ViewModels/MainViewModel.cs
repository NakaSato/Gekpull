using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Mcp;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>
/// Shell: the connection tree (connections → polls), the open document tabs, the toolbar/menu commands,
/// the simulator and the MCP server. Every connection's traffic goes to the one Traffic log, tagged with the
/// connection's name.
/// </summary>
public partial class MainViewModel : ViewModelBase, IAsyncDisposable, ISimulatorHost
{
    private readonly McpServerHost _mcp;

    public MainViewModel()
    {
        Traffic = new TrafficViewModel();
        WriteLog.Failed += OnWriteLogFailed;
        Chart = new ChartViewModel(AllPolls);
        AddSimulatorNetwork(open: false);
        Scanner = new ScannerViewModel(this);
        Scripts = new ScriptsViewModel(this);
        Converter = new ConverterViewModel();
        DeviceFunctions = new DeviceFunctionsViewModel(this);
        Monitor = new BusMonitorViewModel();
        PassThrough = new PassThroughViewModel();
        SerialPassThrough = new SerialPassThroughViewModel();
        _mcp = new McpServerHost(new GekpullTools(this), new SimulatorTools(this), new PassThroughTools(this), new SerialPassThroughTools(this));

        // Start with one serial connection and one poll, opened as a document.
        var conn = AddConnection();
        var poll = conn.AddPoll();
        Open(poll);
        SelectedTreeItem = poll;
    }

    public ObservableCollection<ConnectionViewModel> Connections { get; } = [];

    /// <summary>Every poll of every connection, flattened (the graph's source list).</summary>
    public ObservableCollection<ModbusPollViewModel> AllPolls { get; } = [];

    public ObservableCollection<IDocument> Documents { get; } = [];

    public TrafficViewModel Traffic { get; }
    public ChartViewModel Chart { get; }
    /// <summary>The first simulator network (the one the toolbar opens, and the default for scripts and MCP).</summary>
    public SimulatorViewModel Simulator => Simulators[0];

    /// <summary>Every simulator network, each a document with its own transport and slaves. Never empty.</summary>
    public ObservableCollection<SimulatorViewModel> Simulators { get; } = [];

    private int _simulatorTags;

    /// <summary>Adds a simulator network with the next free name and port, wired to the Traffic log.</summary>
    public SimulatorViewModel AddSimulatorNetwork(bool open)
    {
        int n = ++_simulatorTags;
        var sim = new SimulatorViewModel { TrafficTag = n == 1 ? "SIM" : $"SIM{n}", Host = this };
        if (Simulators.Count > 0)
        {
            int k = 2;
            while (Simulators.Any(s => s.Name == $"Simulator {k}"))
                k++;
            sim.Name = $"Simulator {k}";
            int port = 1502;
            while (Simulators.Any(s => s.TcpPort == port))
                port++;
            sim.TcpPort = port;
        }
        // Simulator frames go to the same Traffic log, tagged per network. It receives requests (Rx) and sends responses (Tx).
        sim.Service.Traffic += (_, e) => Traffic.Add(e with
        {
            Source = sim.TrafficTag,
            IsRequest = e.Data is null ? null : e.Kind == TrafficKind.Rx,
        });
        Simulators.Add(sim);
        foreach (var s in Simulators)
            s.NetworksChanged();
        if (open)
            Open(sim);
        return sim;
    }

    /// <summary>Stops and removes a simulator network (never the last one).</summary>
    public async Task RemoveSimulatorNetworkAsync(SimulatorViewModel sim)
    {
        if (Simulators.Count <= 1 || !Simulators.Contains(sim))
            return;
        Close(sim);
        Simulators.Remove(sim);
        await sim.DisposeAsync();
        foreach (var s in Simulators)
            s.NetworksChanged();
        OnPropertyChanged(nameof(Simulator));
    }

    public SimulatorViewModel? FindSimulator(string? name) =>
        name is null ? Simulator : Simulators.FirstOrDefault(s => string.Equals(s.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
    public ScannerViewModel Scanner { get; }
    public ScriptsViewModel Scripts { get; }
    public ConverterViewModel Converter { get; }
    public DeviceFunctionsViewModel DeviceFunctions { get; }
    public BusMonitorViewModel Monitor { get; }
    public PassThroughViewModel PassThrough { get; }
    public SerialPassThroughViewModel SerialPassThrough { get; }

    public DataFormat[] ToolbarFormats { get; } = Enum.GetValues<DataFormat>();
    public ByteOrder[] ByteOrders { get; } = Enum.GetValues<ByteOrder>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivePoll))]
    public partial IDocument? ActiveDocument { get; set; }

    /// <summary>Selected node in the tree: a ConnectionViewModel or a ModbusPollViewModel.</summary>
    [ObservableProperty] public partial object? SelectedTreeItem { get; set; }

    /// <summary>The connection the toolbar acts on: the selected tree node's connection, else the active poll's.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(AddPollCommand),
        nameof(RemoveSelectedCommand), nameof(EditConnectionCommand))]
    public partial ConnectionViewModel? SelectedConnection { get; set; }

    /// <summary>The poll in the active tab (format buttons and inspector act on it).</summary>
    public ModbusPollViewModel? ActivePoll => ActiveDocument as ModbusPollViewModel;

    [ObservableProperty] public partial ByteOrder ToolbarByteOrder { get; set; } = ByteOrder.ABCD;

    /// <summary>Raised when the view should show the connection settings dialog.</summary>
    public event EventHandler<ConnectionViewModel>? EditConnectionRequested;

    /// <summary>Raised when the view should open the Send Packet window for a connection.</summary>
    public event EventHandler<ConnectionViewModel>? SendPacketRequested;

    partial void OnSelectedTreeItemChanged(object? value)
    {
        switch (value)
        {
            case ModbusPollViewModel poll:
                Open(poll);
                SelectedConnection = poll.Connection;
                break;
            case ConnectionViewModel conn:
                SelectedConnection = conn;
                break;
        }
    }

    partial void OnActiveDocumentChanged(IDocument? value)
    {
        if (value is ModbusPollViewModel poll)
        {
            SelectedConnection = poll.Connection;
            if (!Chart.HasSeries)
                Chart.PlotAll(poll); // the graph shows something until the user picks series
        }
    }

    partial void OnSelectedConnectionChanged(ConnectionViewModel? oldValue, ConnectionViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= OnSelectedConnectionPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += OnSelectedConnectionPropertyChanged;
    }

    private void OnSelectedConnectionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionViewModel.IsOpen))
        {
            ConnectCommand.NotifyCanExecuteChanged();
            DisconnectCommand.NotifyCanExecuteChanged();
            EditConnectionCommand.NotifyCanExecuteChanged();
        }
    }

    // ---------- connections & polls ----------

    public ConnectionViewModel AddConnection(string? name = null)
    {
        var conn = new ConnectionViewModel(name ?? NextConnectionName());
        conn.Service.Traffic += (_, e) => Traffic.Add(e with { Source = conn.Name });
        conn.Service.WriteAttempted += (_, a) => WriteLog.Record(conn.Name, a);
        conn.Polls.CollectionChanged += OnPollsChanged;
        Connections.Add(conn);
        return conn;
    }

    private string NextConnectionName()
    {
        for (int i = 1; ; i++)
            if (Connections.All(c => c.Name != $"Conn {i}"))
                return $"Conn {i}";
    }

    private void OnPollsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (ModbusPollViewModel p in e.OldItems ?? Array.Empty<ModbusPollViewModel>())
        {
            p.StopCsvLog();
            AllPolls.Remove(p);
            Close(p);
        }
        foreach (ModbusPollViewModel p in e.NewItems ?? Array.Empty<ModbusPollViewModel>())
            AllPolls.Add(p);
    }

    [RelayCommand]
    private void NewConnection()
    {
        var conn = AddConnection();
        var poll = conn.AddPoll();
        Open(poll);
        SelectedTreeItem = conn;
        EditConnectionRequested?.Invoke(this, conn);
    }

    [RelayCommand(CanExecute = nameof(HasConnection))]
    private void AddPoll()
    {
        if (SelectedConnection is not { } conn)
            return;
        var poll = conn.AddPoll();
        conn.IsExpanded = true;
        Open(poll);
        SelectedTreeItem = poll;
    }

    private bool HasConnection() => SelectedConnection is not null;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private void Connect() => SelectedConnection?.ConnectCommand.Execute(null);
    private bool CanConnect() => SelectedConnection is { IsOpen: false };

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private Task DisconnectAsync() => SelectedConnection?.DisconnectCommand.ExecuteAsync(null) ?? Task.CompletedTask;
    private bool CanDisconnect() => SelectedConnection is { IsOpen: true };

    [RelayCommand(CanExecute = nameof(CanEditConnection))]
    private void EditConnection()
    {
        if (SelectedConnection is { } conn)
            EditConnectionRequested?.Invoke(this, conn);
    }
    private bool CanEditConnection() => SelectedConnection is not null;

    /// <summary>Removes the selected poll, or the selected connection (closing it first).</summary>
    [RelayCommand(CanExecute = nameof(HasConnection))]
    private async Task RemoveSelectedAsync()
    {
        switch (SelectedTreeItem)
        {
            case ModbusPollViewModel poll:
                poll.Connection.Polls.Remove(poll);
                SelectedTreeItem = poll.Connection;
                break;
            case ConnectionViewModel conn:
                await RemoveConnectionAsync(conn);
                SelectedTreeItem = null;
                SelectedConnection = Connections.FirstOrDefault();
                break;
        }
    }

    private async Task RemoveConnectionAsync(ConnectionViewModel conn)
    {
        if (Scanner.Connection == conn)
            Scanner.Connection = null;
        if (DeviceFunctions.Connection == conn)
            DeviceFunctions.Connection = null;
        await conn.DisposeAsync();
        foreach (var p in conn.Polls.ToList())
            conn.Polls.Remove(p);
        Connections.Remove(conn);
    }

    // ---------- workspace ----------

    /// <summary>The file the workspace was last loaded from or saved to (null = never saved).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial string? WorkspacePath { get; set; }

    public string WindowTitle => WorkspacePath is null ? "Gekpull" : $"{WorkspaceName(WorkspacePath)} — Gekpull";

    private static string WorkspaceName(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(Workspace.Extension, StringComparison.OrdinalIgnoreCase) ? name[..^Workspace.Extension.Length] : name;
    }

    /// <summary>Last workspace error or result, shown in the status bar.</summary>
    [ObservableProperty] public partial string? Notice { get; set; }

    /// <summary>Raised when the view should show an open-file picker and call <see cref="LoadWorkspaceAsync"/>.</summary>
    public event EventHandler? OpenWorkspaceRequested;

    /// <summary>Raised when the view should show a save-file picker and call <see cref="SaveWorkspaceAsync"/>.</summary>
    public event EventHandler? SaveWorkspaceAsRequested;

    [RelayCommand] private void OpenWorkspace() => OpenWorkspaceRequested?.Invoke(this, EventArgs.Empty);
    [RelayCommand] private void SaveWorkspaceAs() => SaveWorkspaceAsRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task SaveWorkspace()
    {
        if (WorkspacePath is { } path)
            await SaveWorkspaceAsync(path);
        else
            SaveWorkspaceAsRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Closes every connection and starts over with one empty connection and poll.</summary>
    [RelayCommand]
    private async Task NewWorkspace()
    {
        await ClearAsync();
        Scripts.Apply([new WorkspaceScript("Example", ScriptsViewModel.Example)]);
        var poll = AddConnection().AddPoll();
        Open(poll);
        SelectedTreeItem = poll;
        WorkspacePath = null;
        Notice = null;
    }

    public Workspace ToModel() => new(Workspace.CurrentVersion, [.. Connections.Select(c => c.ToModel())], Simulator.ToModel(), Scripts.ToModel(),
        AddressDisplay.Mode, Chart.HasSeries ? Chart.ToModel() : null,
        Simulators.Count > 1 ? [.. Simulators.Skip(1).Select(s => s.ToModel())] : null, LayoutToModel(),
        Monitor.PortName is null ? null : Monitor.ToModel(),
        string.IsNullOrWhiteSpace(PassThrough.TargetHost) ? null : PassThrough.ToModel(),
        string.IsNullOrWhiteSpace(SerialPassThrough.DevicePort) && string.IsNullOrWhiteSpace(SerialPassThrough.ApplicationPort) ? null : SerialPassThrough.ToModel());

    // ---------- layout: open tabs and the window ----------

    /// <summary>Set by the main window: its current size and place, for saving. Null in tests (no window).</summary>
    public Func<WorkspaceWindow?>? CaptureWindow { get; set; }

    /// <summary>Raised when a loaded workspace carries a window layout; the main window applies it.</summary>
    public event EventHandler<WorkspaceWindow>? WindowLayoutRequested;

    public WorkspaceLayout LayoutToModel()
    {
        var docs = Documents.Select(DocumentToModel).OfType<WorkspaceDocument>().ToList();
        int active = ActiveDocument is { } a ? Math.Max(0, Documents.Where(d => DocumentToModel(d) is not null).ToList().IndexOf(a)) : 0;
        return new WorkspaceLayout([.. docs], active, CaptureWindow?.Invoke());
    }

    private WorkspaceDocument? DocumentToModel(IDocument d) => d switch
    {
        ModbusPollViewModel p => new("Poll", p.Connection.Name, p.Name),
        SimulatorViewModel s => new("Simulator", Name: s.Name),
        ChartViewModel => new("Graph"),
        TrafficViewModel => new("Traffic"),
        ScriptsViewModel => new("Scripts"),
        ConverterViewModel => new("Converter"),
        DeviceFunctionsViewModel f => new("DeviceFunctions", f.Connection?.Name),
        ScannerViewModel s => new("Scanner", s.Connection?.Name),
        BusMonitorViewModel => new("BusMonitor"),
        PassThroughViewModel => new("PassThrough"),
        SerialPassThroughViewModel => new("SerialPassThrough"),
        _ => null,
    };

    /// <summary>Opens the saved tabs in order and selects the saved active one. False when none could be opened.</summary>
    private bool ApplyLayout(WorkspaceLayout layout)
    {
        ConnectionViewModel? Conn(string? name) => Connections.FirstOrDefault(c => c.Name == name);
        var opened = new List<IDocument?>();
        foreach (var d in layout.Documents)
        {
            IDocument? doc = d.Kind switch
            {
                "Poll" => Conn(d.Connection)?.Polls.FirstOrDefault(p => p.Name == d.Name),
                "Simulator" => Simulators.FirstOrDefault(s => s.Name == d.Name),
                "Graph" => Chart,
                "Traffic" => Traffic,
                "Scripts" => Scripts,
                "Converter" => Converter,
                "DeviceFunctions" => DeviceFunctions,
                "Scanner" => Scanner,
                "BusMonitor" => Monitor,
                "PassThrough" => PassThrough,
                "SerialPassThrough" => SerialPassThrough,
                _ => null, // a kind from a newer version
            };
            if (doc == DeviceFunctions)
                DeviceFunctions.Connection = Conn(d.Connection) ?? Connections.FirstOrDefault();
            if (doc == Scanner)
                Scanner.Connection = Conn(d.Connection) ?? Connections.FirstOrDefault();
            if (doc is not null && !Documents.Contains(doc))
                Documents.Add(doc);
            opened.Add(doc);
        }
        if (Documents.Count == 0)
            return false;
        var active = layout.Active >= 0 && layout.Active < opened.Count ? opened[layout.Active] : null;
        ActiveDocument = active ?? Documents[0];
        if (ActiveDocument is ModbusPollViewModel poll)
            SelectedTreeItem = poll;
        return true;
    }

    public async Task<bool> SaveWorkspaceAsync(string path)
    {
        try
        {
            await ToModel().SaveAsync(path);
            WorkspacePath = path;
            Notice = $"Saved {Path.GetFileName(path)}";
            return true;
        }
        catch (Exception ex)
        {
            Notice = $"Save failed: {ex.Message}";
            return false;
        }
    }

    /// <summary>Replaces all connections and polls with the ones in <paramref name="path"/>. They start disconnected.</summary>
    public async Task<bool> LoadWorkspaceAsync(string path)
    {
        Workspace ws;
        try
        {
            ws = await Workspace.LoadAsync(path);
        }
        catch (Exception ex)
        {
            Notice = $"Can't open {Path.GetFileName(path)}: {ex.Message}";
            return false;
        }

        await ClearAsync();
        UsePlcAddresses = ws.AddressMode == AddressMode.Plc;
        // simulator first: a saved setup that polls the simulator then finds it listening
        if (ws.Simulator is { } sim)
        {
            foreach (var extra in Simulators.Skip(1).ToList())
                await RemoveSimulatorNetworkAsync(extra);
            await Simulator.ApplyAsync(sim);
            foreach (var more in ws.MoreSimulators ?? [])
                await AddSimulatorNetwork(open: false).ApplyAsync(more);
        }
        foreach (var m in ws.Connections)
            AddConnection(m.Name).Apply(m);
        if (ws.Scripts is { } scripts)
            Scripts.Apply(scripts);
        if (Connections.Count == 0)
            AddConnection().AddPoll();
        if (ws.Chart is { } chart)
            Chart.Apply(chart);
        if (ws.Monitor is { } monitor)
            await Monitor.ApplyAsync(monitor);
        if (ws.PassThrough is { } pass)
            await PassThrough.ApplyAsync(pass);
        if (ws.SerialPassThrough is { } serialPass)
            await SerialPassThrough.ApplyAsync(serialPass);
        if (ws.Layout is not null)
            foreach (var d in Documents.ToList())
                Close(d); // a saved layout decides what is open (older files keep today's tabs)
        if (!(ws.Layout is { } layout && ApplyLayout(layout)) && AllPolls.FirstOrDefault() is { } first)
        {
            Open(first);
            SelectedTreeItem = first;
        }
        if (ws.Layout?.Window is { } window)
            WindowLayoutRequested?.Invoke(this, window);
        WorkspacePath = path;
        Notice = $"Opened {Path.GetFileName(path)}";
        Traffic.Note($"Workspace {path}: {Connections.Count} connection(s), {AllPolls.Count} poll(s)");
        return true;
    }

    private async Task ClearAsync()
    {
        foreach (var c in Connections.ToList())
            await RemoveConnectionAsync(c);
        SelectedTreeItem = null;
        SelectedConnection = null;
    }

    [RelayCommand]
    private void SendPacket()
    {
        var conn = SelectedConnection ?? Connections.FirstOrDefault();
        if (conn is not null)
            SendPacketRequested?.Invoke(this, conn);
    }

    // ---------- documents ----------

    public void Open(IDocument doc)
    {
        if (!Documents.Contains(doc))
            Documents.Add(doc);
        ActiveDocument = doc;
    }

    [RelayCommand]
    private void CloseActiveDocument()
    {
        if (ActiveDocument is { } d)
            Close(d);
    }

    [RelayCommand] private void NextDocument() => CycleDocument(1);
    [RelayCommand] private void PreviousDocument() => CycleDocument(-1);

    /// <summary>Selects the next (or, with -1, previous) tab, wrapping around.</summary>
    private void CycleDocument(int step)
    {
        if (Documents.Count < 2)
            return;
        int i = ActiveDocument is { } d ? Documents.IndexOf(d) : -1;
        ActiveDocument = Documents[((i + step) % Documents.Count + Documents.Count) % Documents.Count];
    }

    [RelayCommand]
    private void CloseDocument(IDocument? doc)
    {
        if (doc is not null)
            Close(doc);
    }

    private void Close(IDocument doc)
    {
        int i = Documents.IndexOf(doc);
        if (i < 0)
            return;
        Documents.RemoveAt(i);
        if (ActiveDocument == doc || ActiveDocument is null)
            ActiveDocument = Documents.Count == 0 ? null : Documents[Math.Min(i, Documents.Count - 1)];
    }

    [RelayCommand] private void OpenTraffic() => Open(Traffic);
    [RelayCommand] private void OpenGraph() => Open(Chart);
    [RelayCommand] private void OpenSimulator() => Open(Simulator);
    [RelayCommand] private void OpenScripts() => Open(Scripts);
    [RelayCommand] private void OpenConverter() => Open(Converter);
    [RelayCommand] private void OpenBusMonitor() => Open(Monitor);
    [RelayCommand] private void OpenPassThrough() => Open(PassThrough);
    [RelayCommand] private void OpenSerialPassThrough() => Open(SerialPassThrough);

    /// <summary>Opens Device Functions on the selected connection (FC08/11/17/22/23/43).</summary>
    [RelayCommand]
    private void OpenDeviceFunctions()
    {
        DeviceFunctions.Connection = SelectedConnection ?? DeviceFunctions.Connection ?? Connections.FirstOrDefault();
        if (ActivePoll is { } p && p.Connection == DeviceFunctions.Connection)
            DeviceFunctions.SlaveId = Math.Max((byte)1, p.SlaveId);
        Open(DeviceFunctions);
    }

    /// <summary>Opens the bus scanner on the selected connection.</summary>
    [RelayCommand]
    private void OpenScanner()
    {
        if (SelectedConnection is { } c && !Scanner.IsScanning)
            Scanner.Connection = c;
        Scanner.Connection ??= Connections.FirstOrDefault();
        Open(Scanner);
    }

    // ---------- address display ----------

    /// <summary>Show and type PLC addresses (40001) instead of 0-based protocol addresses. Saved in the workspace.</summary>
    public bool UsePlcAddresses
    {
        get => AddressDisplay.Mode == AddressMode.Plc;
        set
        {
            if (value == UsePlcAddresses)
                return;
            AddressDisplay.Mode = value ? AddressMode.Plc : AddressMode.Protocol;
            OnPropertyChanged();
        }
    }

    [RelayCommand] private void ToggleAddressMode() => UsePlcAddresses = !UsePlcAddresses;

    // ---------- format toolbar ----------

    /// <summary>Sets the format of the selected rows in the active poll (all rows when none are selected).</summary>
    [RelayCommand]
    private void ApplyFormat(DataFormat format) => ActivePoll?.ApplyFormat(format);

    partial void OnToolbarByteOrderChanged(ByteOrder value) => ActivePoll?.ApplyByteOrder(value);

    // ---------- MCP server ----------

    [ObservableProperty] public partial bool McpRunning { get; set; }
    [ObservableProperty] public partial string McpStatus { get; set; } = "MCP: off";

    // ---------- write audit log (safety W-9) ----------

    /// <summary>Appends every device write (and refused write) to a CSV file while on. An app setting, not a workspace one.</summary>
    public WriteAuditLog WriteLog { get; } = new();

    /// <summary>"Write log: writes.csv" while on, else null (the status bar hides it).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWriteLogOn))]
    [NotifyCanExecuteChangedFor(nameof(StopWriteLogCommand))]
    public partial string? WriteLogStatus { get; set; }

    public bool IsWriteLogOn => WriteLogStatus is not null;

    /// <summary>Raised when the view should pick a file and call <see cref="StartWriteLog"/>.</summary>
    public event EventHandler? StartWriteLogRequested;

    /// <summary>Raised when the write log was turned on or off, with the file (or null), so the app can remember it.</summary>
    public event EventHandler<string?>? WriteLogChanged;

    [RelayCommand] private void ChooseWriteLog() => StartWriteLogRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Turns the write log on, appending to <paramref name="path"/>. Returns the error, or null.</summary>
    public string? StartWriteLog(string path)
    {
        try
        {
            WriteLog.Start(path);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            WriteLogStatus = null;
            Notice = $"Write log: can't open {System.IO.Path.GetFileName(path)}: {ex.Message}";
            return Notice;
        }
        WriteLogStatus = $"Write log: {System.IO.Path.GetFileName(path)}";
        Traffic.Note($"Write log on: every device write is appended to {path}");
        WriteLogChanged?.Invoke(this, path);
        return null;
    }

    [RelayCommand(CanExecute = nameof(IsWriteLogOn))]
    public void StopWriteLog()
    {
        WriteLog.Stop();
        WriteLogStatus = null;
        Traffic.Note("Write log off");
        WriteLogChanged?.Invoke(this, null);
    }

    private void OnWriteLogFailed(object? sender, string message) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        WriteLogStatus = null;
        Notice = message;
        Traffic.Note(message);
    });

    /// <summary>Starts the MCP server on GEKPULL_MCP_PORT (default 5020). Errors such as a busy port show in the status bar.</summary>
    public async Task StartMcpAsync()
    {
        int port = McpServerHost.ConfiguredPort;
        try
        {
            await _mcp.StartAsync(port);
            McpRunning = true;
            McpStatus = $"MCP: {_mcp.Url}";
            Traffic.Note($"MCP server listening on {_mcp.Url}");
        }
        catch (Exception ex)
        {
            McpRunning = false;
            McpStatus = $"MCP: failed on port {port} ({ex.GetBaseException().Message})";
        }
    }

    [RelayCommand]
    private async Task ToggleMcp()
    {
        if (McpRunning)
        {
            await _mcp.StopAsync();
            McpRunning = false;
            McpStatus = "MCP: off";
            Traffic.Note("MCP server stopped");
        }
        else
        {
            await StartMcpAsync();
        }
    }

    // ---------- updates ----------

    private readonly AppUpdater _updater = new();
    private bool _updateBusy;

    public string AppVersion => _updater.CurrentVersion;

    /// <summary>Shown in the status bar while an update downloads or waits for a restart; null otherwise.</summary>
    [ObservableProperty] public partial string? UpdateStatus { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestartToUpdateCommand))]
    public partial bool UpdateReady { get; set; }

    /// <summary>Quiet check shortly after start (installed app only); finds, downloads and offers an update.</summary>
    public async Task CheckForUpdatesOnStartAsync()
    {
        if (!_updater.CanUpdate)
            return;
        await Task.Delay(TimeSpan.FromSeconds(5));
        await CheckForUpdatesCoreAsync(quiet: true);
    }

    [RelayCommand]
    private Task CheckForUpdates() => CheckForUpdatesCoreAsync(quiet: false);

    private async Task CheckForUpdatesCoreAsync(bool quiet)
    {
        if (_updateBusy || UpdateReady)
        {
            if (!quiet && UpdateReady)
                Notice = $"Gekpull {_updater.ReadyVersion} is ready: restart to install it.";
            return;
        }
        _updateBusy = true;
        try
        {
            if (!quiet)
                Notice = "Checking for updates…";
            var update = await _updater.CheckAsync();
            if (update is null)
            {
                if (!quiet)
                    Notice = $"Gekpull {AppVersion} is up to date.";
                return;
            }
            var version = update.TargetFullRelease.Version.ToString();
            UpdateStatus = $"Downloading Gekpull {version}…";
            await _updater.DownloadAsync(update, pct =>
                Avalonia.Threading.Dispatcher.UIThread.Post(() => UpdateStatus = $"Downloading Gekpull {version}… {pct}%"));
            UpdateStatus = $"Gekpull {version} is ready";
            UpdateReady = true;
            Traffic.Note($"Update {version} downloaded; it installs on restart");
        }
        catch (Exception ex)
        {
            UpdateStatus = null;
            if (!quiet)
                Notice = $"Update check failed: {ex.Message.ReplaceLineEndings(" ")}";
        }
        finally
        {
            _updateBusy = false;
        }
    }

    /// <summary>Closes connections and the simulator cleanly, then lets Velopack install the update and relaunch.</summary>
    [RelayCommand(CanExecute = nameof(UpdateReady))]
    private async Task RestartToUpdate()
    {
        await DisposeAsync();
        _updater.ApplyAndRestart();
    }

    [RelayCommand]
    private void Exit() =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();

    public async ValueTask DisposeAsync()
    {
        await _mcp.DisposeAsync();
        Scripts.Stop();
        WriteLog.Dispose();
        foreach (var p in AllPolls)
            p.StopCsvLog();
        foreach (var c in Connections)
            await c.DisposeAsync();
        foreach (var s in Simulators)
            await s.DisposeAsync();
        await Monitor.DisposeAsync();
        await PassThrough.DisposeAsync();
        await SerialPassThrough.DisposeAsync();
    }
}
