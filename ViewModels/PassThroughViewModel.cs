using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>
/// The TCP Pass-through document (spec 14 CAP-4): the application (SCADA, HMI, another master) connects to Gekpull
/// instead of the device; Gekpull relays every byte unchanged and shows each frame decoded, with its direction known
/// for certain and the device's response time. Modbus TCP frames are paired by transaction ID, RTU over TCP in order.
/// </summary>
public partial class PassThroughViewModel : ViewModelBase, IDocument, IAsyncDisposable
{
    public string DocTitle => "TCP Pass-through";
    public override string ToString() => DocTitle;

    public const int MaxLines = 20000;
    private const int MaxLog = 200;

    private readonly TcpPassThroughService _service = new();
    private readonly ConcurrentQueue<PassChunk> _incoming = new();
    private readonly ConcurrentQueue<string> _notes = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Dictionary<(int Client, bool FromApp), PassFrameSplitter> _splitters = [];
    /// <summary>Requests waiting for their response, per application connection (key: MBAP transaction ID, or 0 for RTU).</summary>
    private readonly Dictionary<(int Client, int Tid), (long EndTicks, ModbusRequestInfo? Info)> _pending = [];
    private readonly List<MonitorLine> _all = [];
    private long _startTicks;
    private FrameProtocol _framing;

    public PassThroughViewModel()
    {
        _service.Relayed += _incoming.Enqueue;
        _service.Note += _notes.Enqueue;
        _service.ConnectionsChanged += (apps, devices) => Dispatcher.UIThread.Post(() => (Applications, DeviceLinks) = (apps, devices));
        _service.Stopped += ex => Dispatcher.UIThread.Post(() => OnStopped(ex));
        _timer.Tick += (_, _) => Drain();
    }

    // ---------- settings ----------

    public FrameProtocol[] Framings { get; } = [FrameProtocol.Tcp, FrameProtocol.Rtu];

    [ObservableProperty] public partial string BindAddress { get; set; } = "127.0.0.1";
    [ObservableProperty] public partial int ListenPort { get; set; } = 1503;
    [ObservableProperty] public partial string TargetHost { get; set; } = "";
    [ObservableProperty] public partial int TargetPort { get; set; } = 502;
    /// <summary>Modbus TCP (MBAP) or RTU over TCP (gateways in transparent mode).</summary>
    [ObservableProperty] public partial FrameProtocol Framing { get; set; } = FrameProtocol.Tcp;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStopped))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    public partial bool IsRunning { get; set; }
    public bool IsStopped => !IsRunning;

    [ObservableProperty] public partial string Status { get; set; } =
        "Stopped. Point the application at this computer's listen port instead of the device; Gekpull relays every byte unchanged.";
    [ObservableProperty] public partial int Applications { get; set; }
    [ObservableProperty] public partial int DeviceLinks { get; set; }

    public PassThroughSettings Settings => new(BindAddress.Trim(), ListenPort, TargetHost.Trim(), TargetPort);

    private string? Validate()
    {
        if (!IPAddress.TryParse(BindAddress.Trim(), out _))
            return "The listen address must be an IP address, e.g. 127.0.0.1 or 0.0.0.0.";
        if (ListenPort is < 1 or > 65535 || TargetPort is < 1 or > 65535)
            return "Ports must be 1-65535.";
        if (string.IsNullOrWhiteSpace(TargetHost))
            return "Enter the device's (or gateway's) host name or IP address.";
        if (ListenPort == TargetPort && TargetHost.Trim() is "127.0.0.1" or "localhost")
            return "The device can't be this pass-through itself: use another listen port.";
        return null;
    }

    [RelayCommand(CanExecute = nameof(IsStopped))]
    public void Start()
    {
        if (Validate() is { } error)
        {
            Status = error;
            return;
        }
        var s = Settings;
        _framing = Framing;
        _splitters.Clear();
        _pending.Clear();
        _startTicks = Stopwatch.GetTimestamp();
        try
        {
            _service.Start(s);
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
        {
            Status = $"Can't listen on {s.BindAddress}:{s.ListenPort}: {ex.Message}";
            return;
        }
        IsRunning = true;
        _timer.Start();
        Status = $"Relaying {s.Describe()} ({(Framing == FrameProtocol.Tcp ? "Modbus TCP" : "RTU over TCP")}). Point the application at port {s.ListenPort}.";
        AddLog($"Listening on {s.BindAddress}:{s.ListenPort}, forwarding to {s.TargetHost}:{s.TargetPort}");
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public Task StopAsync() => _service.StopAsync();

    private void OnStopped(Exception? ex)
    {
        Drain();
        _timer.Stop();
        IsRunning = false;
        Status = ex is null ? $"Stopped. {Frames} frames relayed." : $"Stopped: {ex.Message}";
        AddLog(Status);
    }

    // ---------- frames ----------

    public ObservableCollection<MonitorLine> Lines { get; } = [];
    public ObservableCollection<MonitorSlaveStats> UnitStats { get; } = [];
    /// <summary>Connections opening and closing, newest last.</summary>
    public ObservableCollection<string> Log { get; } = [];

    [ObservableProperty] public partial bool AutoScroll { get; set; } = true;
    [ObservableProperty] public partial long Frames { get; set; }
    [ObservableProperty] public partial long Problems { get; set; }

    public event EventHandler? LinesAdded;

    private void AddLog(string text)
    {
        Log.Add($"{DateTime.Now:HH:mm:ss}  {text}");
        while (Log.Count > MaxLog)
            Log.RemoveAt(0);
    }

    /// <summary>Takes relayed chunks onto the list (UI thread). Public for tests.</summary>
    public void Drain()
    {
        while (_notes.TryDequeue(out var note))
            AddLog(note);
        bool added = false;
        long now = Stopwatch.GetTimestamp();
        while (_incoming.TryDequeue(out var c))
        {
            var key = (c.Client, c.FromApplication);
            if (!_splitters.TryGetValue(key, out var splitter))
                _splitters[key] = splitter = new PassFrameSplitter(_framing, c.FromApplication);
            foreach (var f in splitter.Add(c.Data, c.Ticks))
                added |= AddFrame(c.Client, f);
        }
        foreach (var ((client, _), splitter) in _splitters)
            foreach (var f in splitter.Idle(now))
                added |= AddFrame(client, f);
        if (_all.Count > MaxLines)
        {
            int drop = _all.Count - MaxLines;
            var gone = _all.GetRange(0, drop).ToHashSet();
            _all.RemoveRange(0, drop);
            while (Lines.Count > 0 && gone.Contains(Lines[0]))
                Lines.RemoveAt(0);
        }
        if (added)
            LinesAdded?.Invoke(this, EventArgs.Empty);
    }

    private bool AddFrame(int client, BusFrame f)
    {
        double secs = (f.StartTicks - _startTicks) / (double)Stopwatch.Frequency;
        string hex = ModbusFrameDecoder.FormatBytes(f.Data, _framing);
        string dir, decoded;
        bool problem;
        if (f.Kind == BusFrameKind.Garbage)
        {
            dir = "ERR";
            decoded = $"#{client} · {f.Data.Length} byte(s) that are no {(_framing == FrameProtocol.Tcp ? "Modbus TCP" : "RTU")} frame (is the framing right?)";
            problem = true;
        }
        else
        {
            bool isRequest = f.Direction == BusDirection.Request;
            int tid = _framing == FrameProtocol.Tcp && f.Data.Length >= 2 ? f.Data[0] << 8 | f.Data[1] : 0;
            ModbusRequestInfo? last = null;
            if (!isRequest && _pending.Remove((client, tid), out var p))
            {
                last = p.Info;
                f = f with { ResponseMs = Math.Max(0, (f.StartTicks - p.EndTicks) * 1000.0 / Stopwatch.Frequency), AnsweredRequest = p.Info };
            }
            var d = ModbusFrameDecoder.Decode(_framing, f.Data, isRequest, last);
            if (isRequest)
                _pending[(client, tid)] = (f.EndTicks, d.Request);
            dir = isRequest ? "REQ" : "RSP";
            decoded = $"#{client} · {d.Text}";
            problem = d.IsProblem || f.Kind == BusFrameKind.BadChecksum || d.Text.Contains("EXCEPTION", StringComparison.Ordinal);
        }
        var line = new MonitorLine { Frame = f, Time = secs.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture), Dir = dir, Hex = hex, Decoded = decoded, IsProblem = problem };
        Count(line);
        _all.Add(line);
        Lines.Add(line);
        return true;
    }

    private void Count(MonitorLine line)
    {
        var f = line.Frame;
        Frames++;
        if (line.IsProblem)
            Problems++;
        if (f.Kind == BusFrameKind.Garbage || f.Slave is not { } unit)
            return;
        var st = UnitStats.FirstOrDefault(s => s.Slave == unit);
        if (st is null)
        {
            st = new MonitorSlaveStats(unit);
            int i = 0;
            while (i < UnitStats.Count && UnitStats[i].Slave < unit)
                i++;
            UnitStats.Insert(i, st);
        }
        if (f.Kind == BusFrameKind.BadChecksum)
            st.BadFrames++;
        else if (f.Direction == BusDirection.Request)
            st.Requests++;
        else
        {
            st.Responses++;
            if ((f.Function ?? 0) >= 0x80)
                st.Exceptions++;
            if (f.ResponseMs is { } ms)
                st.AddResponseTime(ms);
        }
    }

    [RelayCommand]
    private void Clear()
    {
        _all.Clear();
        Lines.Clear();
        UnitStats.Clear();
        Frames = Problems = 0;
    }

    // ---------- workspace ----------

    public WorkspacePassThrough ToModel() => new(BindAddress, ListenPort, TargetHost, TargetPort, Framing);

    public async Task ApplyAsync(WorkspacePassThrough m)
    {
        if (IsRunning)
            await StopAsync();
        BindAddress = m.BindAddress;
        ListenPort = m.ListenPort;
        TargetHost = m.TargetHost;
        TargetPort = m.TargetPort;
        Framing = m.Framing == FrameProtocol.Rtu ? FrameProtocol.Rtu : FrameProtocol.Tcp;
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Stop();
        await _service.DisposeAsync();
    }
}
