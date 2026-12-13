using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO.Ports;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

public enum MonitorDirectionFilter { All, Requests, Responses }

/// <summary>One captured frame as the monitor shows it (spec 14 V-1).</summary>
public sealed class MonitorLine
{
    public required BusFrame Frame { get; init; }
    /// <summary>Seconds since the session started, to 0.1 ms (TM-1).</summary>
    public required string Time { get; init; }
    /// <summary>REQ, RSP, ? (direction unknown) or ERR (garbage).</summary>
    public required string Dir { get; init; }
    public required string Hex { get; init; }
    public required string Decoded { get; init; }
    public required bool IsProblem { get; init; }
    public string? ResponseText => Frame.ResponseMs is { } ms ? $"{ms:0.0} ms" : null;
    public bool IsRequest => Frame.Direction == BusDirection.Request;
    public bool IsResponse => Frame.Direction == BusDirection.Response;

    /// <summary>What a screen reader says for the row.</summary>
    public override string ToString() => $"{Time} s {Dir} {Decoded}{(ResponseText is null ? "" : ", " + ResponseText)}";
}

/// <summary>Counters for one slave address (spec 14 V-5).</summary>
public sealed partial class MonitorSlaveStats(byte slave) : ObservableObject
{
    public byte Slave { get; } = slave;
    [ObservableProperty] public partial int Requests { get; set; }
    [ObservableProperty] public partial int Responses { get; set; }
    [ObservableProperty] public partial int Exceptions { get; set; }
    [ObservableProperty] public partial int BadFrames { get; set; }
    [ObservableProperty] public partial int NoResponse { get; set; }
    [ObservableProperty] public partial string Timing { get; set; } = "";

    private double _min = double.MaxValue, _max, _sum;
    private int _timed;

    public void AddResponseTime(double ms)
    {
        _min = Math.Min(_min, ms);
        _max = Math.Max(_max, ms);
        _sum += ms;
        _timed++;
        Timing = $"{_min:0.0} / {_sum / _timed:0.0} / {_max:0.0} ms";
    }

    public override string ToString() =>
        $"Slave {Slave}: {Requests} requests, {Responses} responses, {Exceptions} exceptions, {BadFrames} bad frames, {NoResponse} no response" +
        (Timing.Length > 0 ? $", response min/avg/max {Timing}" : "");
}

/// <summary>One input control line's indicator on one capture port (spec 14 V-4): on, off, or unknown (not reported).</summary>
public sealed partial class ControlLineIndicator(BusPort port, ControlLine line) : ObservableObject
{
    public BusPort Port { get; } = port;
    public ControlLine Line { get; } = line;
    public string Label => ControlLineLogEntry.LineName(Line);

    /// <summary>True = asserted, false = not, null = the port hasn't reported it. RI is on only briefly after a ring.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOn), nameof(IsOff), nameof(IsUnknown), nameof(AccessibleName))]
    public partial bool? State { get; set; }

    public bool IsOn => State == true;
    public bool IsOff => State == false;
    public bool IsUnknown => State is null;

    /// <summary>Stopwatch time a ring's "on" ends (RI is a pulse).</summary>
    internal long RingOffAt { get; set; }

    /// <summary>What a screen reader says, e.g. "Port A CTS on".</summary>
    public string AccessibleName => ToString();

    public override string ToString() =>
        $"{ControlLineLogEntry.PortPrefix(Port)}{Label} {(State switch { true => "on", false => "off", null => "unknown" })}";
}

/// <summary>The indicators of one capture port: the bus port, or A / B of a two-port tap.</summary>
public sealed class ControlLinePort(BusPort port)
{
    public BusPort Port { get; } = port;
    public string Title => Port == BusPort.Bus ? "Port" : $"Port {Port}";
    public ControlLineIndicator[] Lines { get; } = [.. Enum.GetValues<ControlLine>().Select(l => new ControlLineIndicator(port, l))];
    public override string ToString() => $"{Title}: {string.Join(", ", Lines.Select(l => l.ToString()))}";
}

/// <summary>One line of the control-line change log: time (seconds, like the frames), port, line and its new state.</summary>
public sealed record ControlLineLogEntry(string Time, BusPort Port, ControlLine Line, bool State)
{
    public string PortText => Port == BusPort.Bus ? "" : Port.ToString();
    public string Text => Line == ControlLine.Ri ? "RI ring" : $"{LineName(Line)} {(State ? "on" : "off")}";
    public override string ToString() => $"{Time} s {PortPrefix(Port)}{Text}";

    public static string LineName(ControlLine l) => l switch
    {
        ControlLine.Cts => "CTS",
        ControlLine.Dsr => "DSR",
        ControlLine.Dcd => "DCD",
        _ => "RI",
    };

    internal static string PortPrefix(BusPort p) => p == BusPort.Bus ? "" : $"Port {p} ";
}

/// <summary>
/// The Bus Monitor document (spec 14, CAP-1 bus tap): listens on a serial port receive-only and shows every frame on the
/// line, both directions, including traffic between other devices. Frames are queued on the monitor's task and added in
/// batches every 100 ms; the list keeps the last <see cref="MaxLines"/> frames, filtered by direction, slave and problems.
/// </summary>
public partial class BusMonitorViewModel : ViewModelBase, IDocument, IAsyncDisposable
{
    public string DocTitle => "Bus Monitor";
    public override string ToString() => DocTitle;

    public const int MaxLines = 20000;

    private readonly BusMonitorService _service;
    private readonly ConcurrentQueue<BusFrame> _incoming = new();
    private readonly ConcurrentQueue<byte> _noResponse = new();
    private readonly ConcurrentQueue<CaptureChunk> _incomingChunks = new();
    private readonly ConcurrentQueue<ControlLineEvent> _lineEvents = new();
    /// <summary>The control-line changes of this recording (or of the opened capture), for the capture file.</summary>
    private readonly List<CaptureLineChange> _lineChanges = [];
    /// <summary>The raw chunks of this session (or of the opened capture), for saving and decoding again.</summary>
    private readonly List<CaptureChunk> _chunks = [];
    private long _chunkChars;
    private DateTimeOffset _started = DateTimeOffset.Now;
    /// <summary>Raw bytes kept for the capture file; past this the oldest chunks go (the list keeps its own 20 000 frames).</summary>
    public const int MaxCaptureBytes = 32 * 1024 * 1024;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly List<MonitorLine> _all = [];
    private readonly Dictionary<byte, ModbusRequestInfo?> _lastRequest = [];
    private long _startTicks;
    /// <summary>The Stopwatch time the live recording in <see cref="_chunks"/> started at, and its serial settings.</summary>
    private long _recordTicks;
    private BusMonitorSettings? _recorded;
    private FrameProtocol _framing;
    private HashSet<int>? _slaveSet;

    public BusMonitorViewModel(Func<BusMonitorSettings, IBusSource>? open = null)
    {
        _service = new BusMonitorService(open);
        _service.FramesCaptured += frames => { foreach (var f in frames) _incoming.Enqueue(f); };
        _service.NoResponse += _noResponse.Enqueue;
        _service.ControlLineChanged += _lineEvents.Enqueue;
        _service.ChunkReceived += (data, ticks, port) => _incomingChunks.Enqueue(new CaptureChunk(BusCapture.Microseconds(ticks - _startTicks), BusCapture.Hex(data), port));
        _service.Listening += () => Dispatcher.UIThread.Post(() => Status = $"Listening on {_settingsText} · receive-only");
        _service.Stopped += ex => Dispatcher.UIThread.Post(() => OnStopped(ex));
        _timer.Tick += (_, _) => Drain();
        RefreshPorts();
        RebuildControlLinePorts();
    }

    // ---------- settings ----------

    public ObservableCollection<string> Ports { get; } = [];
    public int[] BaudRates { get; } = [1200, 2400, 4800, 9600, 14400, 19200, 38400, 57600, 115200];
    public Parity[] Parities { get; } = [Parity.None, Parity.Even, Parity.Odd];
    public int[] DataBitsChoices { get; } = [7, 8];
    public StopBits[] StopBitsChoices { get; } = [StopBits.One, StopBits.Two];
    public FrameProtocol[] Framings { get; } = [FrameProtocol.Rtu, FrameProtocol.Ascii];
    public MonitorDirectionFilter[] DirectionFilters { get; } = Enum.GetValues<MonitorDirectionFilter>();
    public BusTapMode[] Modes { get; } = Enum.GetValues<BusTapMode>();

    /// <summary>Bus (one port in parallel on the bus) or two-port tap (A = master's line, B = slaves' line; spec 14 CAP-2).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTwoPort), nameof(WiringHelp), nameof(PortLabel))]
    public partial BusTapMode Mode { get; set; } = BusTapMode.Bus;

    public bool IsTwoPort => Mode == BusTapMode.TwoPort;

    partial void OnModeChanged(BusTapMode value) => RebuildControlLinePorts();

    /// <summary>The first port's label (and screen-reader name): the bus port, or port A of a two-port tap.</summary>
    public string PortLabel => IsTwoPort ? "Port A (master → slave)" : "Serial port";

    /// <summary>Port A in two-port mode (master → slave), else the one bus port.</summary>
    [ObservableProperty] public partial string? PortName { get; set; }
    /// <summary>Port B of a two-port tap (slave → master); kept while in bus mode.</summary>
    [ObservableProperty] public partial string? PortNameB { get; set; }

    public string WiringHelp => IsTwoPort
        ? "Two receive-only ports, one on each signal direction: port A on the master's transmit line (requests), port B on the slaves' (responses), e.g. the TX and RX of an RS-232 or 4-wire RS-422/485 link through a Y-cable or a dual-channel tap. Both use the serial settings above. Times are approximate (OS and adapter buffering)."
        : "Wire a spare USB-RS485 adapter in parallel on the bus (A to A, B to B, no extra termination). Frames are split by content; times come from the OS and the adapter's buffering, so they are approximate.";
    [ObservableProperty] public partial int BaudRate { get; set; } = 9600;
    [ObservableProperty] public partial Parity Parity { get; set; } = Parity.None;
    [ObservableProperty] public partial int DataBits { get; set; } = 8;
    [ObservableProperty] public partial StopBits StopBits { get; set; } = StopBits.One;
    [ObservableProperty] public partial FrameProtocol Framing { get; set; } = FrameProtocol.Rtu;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStopped))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(AutoDetectCommand))]
    public partial bool IsRunning { get; set; }
    public bool IsStopped => !IsRunning && !IsDetecting;

    [ObservableProperty] public partial string Status { get; set; } = "Stopped. The monitor only listens: it never sends on its port.";

    public BusMonitorSettings Settings => new(PortName ?? "", BaudRate, Parity, DataBits, StopBits, Framing, IsTwoPort ? PortNameB ?? "" : null);
    private string _settingsText = "";

    [RelayCommand]
    private void RefreshPorts()
    {
        var current = PortName;
        var currentB = PortNameB;
        Ports.Clear();
        foreach (var p in SerialPort.GetPortNames().Where(p => !p.StartsWith("/dev/tty.", StringComparison.Ordinal)).Order())
            Ports.Add(p);
        if (current is not null && !Ports.Contains(current))
            Ports.Add(current);
        if (currentB is not null && !Ports.Contains(currentB))
            Ports.Add(currentB);
        PortName = current ?? Ports.FirstOrDefault();
        PortNameB = currentB ?? Ports.FirstOrDefault(p => p != PortName);
    }

    // ---------- session ----------

    [RelayCommand(CanExecute = nameof(IsStopped))]
    public void Start()
    {
        if (string.IsNullOrWhiteSpace(PortName))
        {
            Status = IsTwoPort ? "Choose port A: the adapter on the master's transmit line." : "Choose the serial port of the adapter wired to the bus.";
            return;
        }
        if (IsTwoPort && string.IsNullOrWhiteSpace(PortNameB))
        {
            Status = "Choose port B: the adapter on the slaves' transmit line.";
            return;
        }
        if (IsTwoPort && PortNameB == PortName)
        {
            Status = "Ports A and B must be two different ports, one on each signal direction.";
            return;
        }
        var s = Settings;
        _settingsText = s.Describe();
        _framing = s.Framing;
        if (IsDetecting)
        {
            Status = "Auto-detect is using the port: wait for it or cancel it first.";
            return;
        }
        // a new session continues the live recording on the same clock (the gap between sessions stays real, so wall
        // times and silences stay right), unless an opened file is shown or the serial settings changed
        if (CaptureName is not null || _chunks.Count > 0 && _recorded != s with { Framing = _recorded!.Framing })
            Clear();
        if (_chunks.Count == 0)
        {
            _started = DateTimeOffset.Now;
            _recordTicks = Stopwatch.GetTimestamp();
            _recorded = s;
        }
        _startTicks = _recordTicks;
        _lastRequest.Clear();
        foreach (var p in ControlLinePorts)
            foreach (var l in p.Lines)
                l.State = null; // until the new session reads them
        Status = s.IsTwoPort ? $"Opening {s.PortName} and {s.PortB}…" : $"Opening {s.PortName}…";
        IsRunning = true;
        _timer.Start();
        _service.Start(s);
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public Task StopAsync() => _service.StopAsync();

    // ---------- auto-detect (spec 14 MON-3) ----------

    private System.Threading.CancellationTokenSource? _detectCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStopped))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(AutoDetectCommand))]
    public partial bool IsDetecting { get; set; }

    /// <summary>How long auto-detect listens with each setting.</summary>
    public TimeSpan DetectListenTime { get; set; } = TimeSpan.FromSeconds(2);

    private bool CanAutoDetect => !IsRunning && !IsDetecting;

    /// <summary>
    /// Listens with the common baud rates and formats in turn and keeps the one that decodes the most valid frames.
    /// It only works while some master is talking on the bus.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAutoDetect))]
    public async Task AutoDetectAsync()
    {
        if (string.IsNullOrWhiteSpace(PortName))
        {
            Status = "Choose the serial port of the adapter wired to the bus.";
            return;
        }
        var candidates = BusMonitorService.DetectCandidates(PortName);
        _detectCts = new System.Threading.CancellationTokenSource();
        IsDetecting = true;
        var progress = new Progress<(int Index, BusMonitorSettings Settings)>(p =>
            Status = $"Auto-detect: listening with {p.Settings.Describe()} ({p.Index + 1}/{candidates.Count})… needs traffic on the bus");
        try
        {
            var results = await _service.DetectAsync(candidates, DetectListenTime, progress, _detectCts.Token);
            var best = results.FirstOrDefault();
            if (_detectCts.IsCancellationRequested)
                Status = "Auto-detect cancelled.";
            else if (best is null || best.ValidFrames < 2)
                Status = "Auto-detect found no Modbus traffic. Is a master polling, and are A and B the right way round?";
            else
            {
                BaudRate = best.Settings.BaudRate;
                Parity = best.Settings.Parity;
                DataBits = best.Settings.DataBits;
                StopBits = best.Settings.StopBits;
                Framing = best.Settings.Framing;
                Status = $"Auto-detect: {best.Settings.Describe()} ({best.ValidFrames} valid frames" +
                         (best.BadFrames + best.GarbageBytes > 0 ? $", {best.BadFrames} bad, {best.GarbageBytes} garbage bytes" : "") +
                         "). Press Start listening.";
            }
        }
        catch (Exception ex)
        {
            Status = $"Auto-detect stopped: {ex.Message}";
        }
        finally
        {
            IsDetecting = false;
            _detectCts.Dispose();
            _detectCts = null;
        }
    }

    [RelayCommand]
    private void CancelAutoDetect() => _detectCts?.Cancel();

    private void OnStopped(Exception? ex)
    {
        Drain();
        UpdateHints();
        _timer.Stop();
        IsRunning = false;
        Status = ex is null ? $"Stopped. {Frames} frames captured." : $"Stopped: {ex.Message}";
    }

    // ---------- frames ----------

    public ObservableCollection<MonitorLine> Lines { get; } = [];
    public ObservableCollection<MonitorSlaveStats> SlaveStats { get; } = [];

    [ObservableProperty] public partial bool AutoScroll { get; set; } = true;
    [ObservableProperty] public partial long Frames { get; set; }
    [ObservableProperty] public partial long BadFrames { get; set; }
    [ObservableProperty] public partial long GarbageBytes { get; set; }
    [ObservableProperty] public partial long NoResponses { get; set; }

    /// <summary>Raised after lines were added, so the view can scroll to the end.</summary>
    public event EventHandler? LinesAdded;

    /// <summary>Takes queued frames onto the list (UI thread). Public for tests.</summary>
    public void Drain()
    {
        var shown = new List<MonitorLine>();
        while (_incoming.TryDequeue(out var f))
        {
            _hintsDirty = true;
            var line = ToLine(f);
            Count(line);
            _all.Add(line);
            if (Passes(line))
                shown.Add(line);
        }
        bool hadCapture = _chunks.Count > 0;
        while (_incomingChunks.TryDequeue(out var chunk))
        {
            _chunks.Add(chunk);
            _chunkChars += chunk.Hex.Length;
        }
        if (!hadCapture && _chunks.Count > 0)
            OnPropertyChanged(nameof(HasCapture));
        if (_chunkChars > 2L * MaxCaptureBytes)
        {
            int drop = 0;
            while (_chunkChars > 2L * MaxCaptureBytes && drop < _chunks.Count)
                _chunkChars -= _chunks[drop++].Hex.Length;
            _chunks.RemoveRange(0, drop);
        }
        DrainControlLines();
        while (_noResponse.TryDequeue(out byte slave))
        {
            NoResponses++;
            Stats(slave).NoResponse++;
        }
        // trim before showing, so a replay of millions of frames adds only the last MaxLines to the list
        HashSet<MonitorLine>? gone = null;
        if (_all.Count > MaxLines)
        {
            int drop = _all.Count - MaxLines;
            gone = _all.GetRange(0, drop).ToHashSet();
            _all.RemoveRange(0, drop);
            int old = 0;
            while (old < Lines.Count && gone.Contains(Lines[old]))
                old++;
            if (old == Lines.Count)
                Lines.Clear();
            else
                for (int i = 0; i < old; i++)
                    Lines.RemoveAt(0);
        }
        int first = Math.Max(0, shown.Count - MaxLines);
        bool added = false;
        for (int i = first; i < shown.Count; i++)
        {
            if (gone?.Contains(shown[i]) == true)
                continue;
            Lines.Add(shown[i]);
            added = true;
        }
        if (added)
            LinesAdded?.Invoke(this, EventArgs.Empty);
        if (_hintsDirty && Stopwatch.GetElapsedTime(_hintsAt) >= HintInterval)
            UpdateHints();
    }

    // ---------- control lines (spec 14 V-4) ----------

    /// <summary>Change-log lines kept on screen; the capture file keeps up to <see cref="MaxCaptureLineChanges"/>.</summary>
    public const int MaxControlLineLog = 500;
    public const int MaxCaptureLineChanges = 100_000;
    /// <summary>How long RI shows "on" after a ring (it has no level, only pulses).</summary>
    public static readonly TimeSpan RingShownFor = TimeSpan.FromSeconds(1);

    /// <summary>The indicators per capture port: one port in bus mode, A and B in two-port mode.</summary>
    public ObservableCollection<ControlLinePort> ControlLinePorts { get; } = [];
    /// <summary>Control-line changes in time order (initial levels set the indicators but aren't changes).</summary>
    public ObservableCollection<ControlLineLogEntry> ControlLineLog { get; } = [];

    private void RebuildControlLinePorts()
    {
        ControlLinePorts.Clear();
        if (IsTwoPort)
        {
            ControlLinePorts.Add(new ControlLinePort(BusPort.A));
            ControlLinePorts.Add(new ControlLinePort(BusPort.B));
        }
        else
            ControlLinePorts.Add(new ControlLinePort(BusPort.Bus));
    }

    private ControlLineIndicator Indicator(BusPort port, ControlLine line)
    {
        var p = ControlLinePorts.FirstOrDefault(x => x.Port == port);
        if (p is null)
        {
            p = new ControlLinePort(port);
            ControlLinePorts.Add(p);
        }
        return p.Lines[(int)line];
    }

    private void DrainControlLines()
    {
        long now = Stopwatch.GetTimestamp();
        while (_lineEvents.TryDequeue(out var e))
        {
            var ind = Indicator(e.Port, e.Line);
            ind.State = e.State;
            if (e.Line == ControlLine.Ri)
                ind.RingOffAt = now + (long)(RingShownFor.TotalSeconds * Stopwatch.Frequency);
            if (e.Initial)
                continue;
            long ticks = e.Ticks - _startTicks;
            AddLogEntry(new ControlLineLogEntry(SecondsText(ticks / (double)Stopwatch.Frequency), e.Port, e.Line, e.State));
            _lineChanges.Add(new CaptureLineChange(BusCapture.Microseconds(ticks), e.Line, e.State, e.Port));
            if (_lineChanges.Count > MaxCaptureLineChanges)
                _lineChanges.RemoveRange(0, _lineChanges.Count - MaxCaptureLineChanges);
        }
        foreach (var p in ControlLinePorts)
            if (p.Lines[(int)ControlLine.Ri] is { State: true } ri && now >= ri.RingOffAt)
                ri.State = false;
    }

    private void AddLogEntry(ControlLineLogEntry entry)
    {
        if (ControlLineLog.Count >= MaxControlLineLog)
            ControlLineLog.RemoveAt(0);
        ControlLineLog.Add(entry);
    }

    private static string SecondsText(double s) => s.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);

    // ---------- troubleshooting assistant (spec 14 §7) ----------

    /// <summary>Hints recomputed from the last <see cref="BusDiagnostics.Window"/> frames, at most this often while frames arrive.</summary>
    public static readonly TimeSpan HintInterval = TimeSpan.FromSeconds(1);
    private long _hintsAt;
    private bool _hintsDirty;

    /// <summary>Likely causes of what the monitor sees, each with its evidence (never verdicts).</summary>
    public ObservableCollection<BusHint> Hints { get; } = [];
    public bool HasHints => Hints.Count > 0;

    /// <summary>Recomputes <see cref="Hints"/> now (UI thread). Public for tests.</summary>
    public void UpdateHints()
    {
        _hintsDirty = false;
        _hintsAt = Stopwatch.GetTimestamp();
        var hints = BusDiagnostics.Analyze(_all.Count > BusDiagnostics.Window
            ? _all.GetRange(_all.Count - BusDiagnostics.Window, BusDiagnostics.Window).ConvertAll(l => l.Frame)
            : _all.ConvertAll(l => l.Frame));
        // TM-3, per port: each adapter has its own timer
        int from = Math.Max(0, _chunks.Count - 4 * BusDiagnostics.Window);
        foreach (var port in new[] { BusPort.Bus, BusPort.A, BusPort.B })
        {
            var times = new List<long>();
            for (int i = from; i < _chunks.Count; i++)
                if (_chunks[i].Port == port)
                    times.Add(_chunks[i].Us);
            if (BusDiagnostics.LatencyHint(times) is { } latency)
            {
                hints.Add(port == BusPort.Bus ? latency : latency with { Title = $"Port {port}: {latency.Title}" });
                break; // one is enough: both adapters are usually the same kind
            }
        }
        if (hints.SequenceEqual(Hints))
            return;
        Hints.Clear();
        foreach (var h in hints)
            Hints.Add(h);
        OnPropertyChanged(nameof(HasHints));
    }

    private MonitorLine ToLine(BusFrame f)
    {
        double s = (f.StartTicks - _startTicks) / (double)Stopwatch.Frequency;
        string hex = ModbusFrameDecoder.FormatBytes(f.Data, _framing);
        string dir;
        string decoded;
        bool problem;
        switch (f.Kind)
        {
            case BusFrameKind.Garbage:
                dir = "ERR";
                decoded = $"{f.Data.Length} byte(s) that are no frame (noise, a cut frame, or wrong serial settings)";
                problem = true;
                break;
            default:
                bool isRequest = f.Direction != BusDirection.Response && f.Port != BusPort.B && (f.Function ?? 0) < 0x80;
                var last = f.AnsweredRequest ?? (f.Slave is { } sl && _lastRequest.TryGetValue(sl, out var r) ? r : null);
                var d = ModbusFrameDecoder.Decode(_framing, f.Data, isRequest, isRequest ? null : last);
                if (isRequest && d.Request is { } req && f.Direction == BusDirection.Request)
                    _lastRequest[req.Slave] = req;
                dir = f.Direction switch { BusDirection.Request => "REQ", BusDirection.Response => "RSP", _ => "?" };
                decoded = d.Text;
                problem = d.IsProblem || f.Kind == BusFrameKind.BadChecksum || d.Text.Contains("EXCEPTION", StringComparison.Ordinal);
                break;
        }
        return new MonitorLine { Frame = f, Time = SecondsText(s), Dir = dir, Hex = hex, Decoded = decoded, IsProblem = problem };
    }

    private void Count(MonitorLine line)
    {
        var f = line.Frame;
        if (f.Kind == BusFrameKind.Garbage)
        {
            GarbageBytes += f.Data.Length;
            return;
        }
        Frames++;
        if (f.Slave is not { } slave)
            return;
        var st = Stats(slave);
        if (f.Kind == BusFrameKind.BadChecksum)
        {
            BadFrames++;
            st.BadFrames++;
            return;
        }
        if (f.Direction == BusDirection.Request)
            st.Requests++;
        else if (f.Direction == BusDirection.Response)
        {
            st.Responses++;
            if ((f.Function ?? 0) >= 0x80)
                st.Exceptions++;
            if (f.ResponseMs is { } ms)
                st.AddResponseTime(ms);
        }
    }

    private MonitorSlaveStats Stats(byte slave)
    {
        var st = SlaveStats.FirstOrDefault(s => s.Slave == slave);
        if (st is not null)
            return st;
        st = new MonitorSlaveStats(slave);
        int i = 0;
        while (i < SlaveStats.Count && SlaveStats[i].Slave < slave)
            i++;
        SlaveStats.Insert(i, st);
        return st;
    }

    [RelayCommand]
    private void Clear()
    {
        ClearFrames();
        _chunks.Clear();
        _chunkChars = 0;
        _lineChanges.Clear();
        ControlLineLog.Clear();
        _recorded = null;
        CaptureName = null;
        OnPropertyChanged(nameof(HasCapture));
    }

    private void ClearFrames()
    {
        _lastRequest.Clear();
        _all.Clear();
        Lines.Clear();
        SlaveStats.Clear();
        Frames = BadFrames = GarbageBytes = NoResponses = 0;
        _hintsDirty = false;
        if (Hints.Count > 0)
        {
            Hints.Clear();
            OnPropertyChanged(nameof(HasHints));
        }
    }

    // ---------- capture files and export (spec 14 SE-1, SE-3, SE-4) ----------

    /// <summary>The opened capture file's name; null for a live session.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCapture))]
    public partial string? CaptureName { get; set; }

    public bool HasCapture => _chunks.Count > 0 || CaptureName is not null;
    public int CaptureChunks => _chunks.Count;

    /// <summary>The recording with the serial settings it was made with (the framing is the one it was last decoded as).</summary>
    public BusCaptureFile ToCapture()
    {
        var r = _recorded ?? Settings;
        return new(BusCaptureFile.CurrentVersion, _started,
            new CaptureSettings(r.PortName, r.BaudRate, r.Parity, r.DataBits, r.StopBits, _chunks.Count > 0 ? _framing : Framing, r.PortB),
        [.. _chunks], "Gekpull " + (typeof(BusMonitorViewModel).Assembly.GetName().Version?.ToString(3) ?? ""),
            _lineChanges.Count > 0 ? [.. _lineChanges] : null);
    }

    public async Task SaveCaptureAsync(string path)
    {
        Drain();
        await ToCapture().SaveAsync(path);
        Status = $"Saved {_chunks.Count} chunks ({_all.Count} frames) to {System.IO.Path.GetFileName(path)}";
    }

    /// <summary>Opens a saved capture: its settings, and its frames decoded again (the live session, if any, stops).</summary>
    public async Task OpenCaptureAsync(string path)
    {
        var file = await BusCaptureFile.LoadAsync(path);
        // check every chunk before anything changes, so a damaged file leaves the monitor as it was
        for (int i = 0; i < file.Chunks.Length; i++)
        {
            var c = file.Chunks[i];
            if (c?.Hex is null || c.Hex.Length % 2 != 0 || !System.Text.RegularExpressions.Regex.IsMatch(c.Hex, "^[0-9A-Fa-f]*$"))
                throw new System.IO.InvalidDataException($"Chunk {i + 1} of the capture is damaged (its bytes aren't hex).");
        }
        if (file.ControlLines?.FirstOrDefault(c => c is not null && !Enum.IsDefined(c.Line)) is { } badLine)
            throw new System.IO.InvalidDataException($"The capture names an unknown control line ({(int)badLine.Line}).");
        if (IsRunning)
            await StopAsync();
        Clear();
        var s = file.Settings;
        BaudRate = s.BaudRate;
        Parity = s.Parity;
        DataBits = s.DataBits;
        StopBits = s.StopBits;
        Framing = s.Framing == FrameProtocol.Ascii ? FrameProtocol.Ascii : FrameProtocol.Rtu;
        if (!string.IsNullOrEmpty(s.PortName))
        {
            if (!Ports.Contains(s.PortName))
                Ports.Add(s.PortName);
            PortName = s.PortName;
        }
        bool twoPort = s.PortB is not null || file.Chunks.Any(c => c.Port != BusPort.Bus);
        Mode = twoPort ? BusTapMode.TwoPort : BusTapMode.Bus;
        if (!string.IsNullOrEmpty(s.PortB))
        {
            if (!Ports.Contains(s.PortB))
                Ports.Add(s.PortB);
            PortNameB = s.PortB;
        }
        _chunks.AddRange(file.Chunks);
        RebuildControlLinePorts(); // the file's lines, not the last live session's
        foreach (var c in file.ControlLines ?? [])
        {
            if (c is null)
                continue;
            var port = c.Port is BusPort.A or BusPort.B ? c.Port : BusPort.Bus;
            _lineChanges.Add(c with { Port = port });
            AddLogEntry(new ControlLineLogEntry(SecondsText(c.Us / 1e6), port, c.Line, c.State));
            // the indicators show the levels the capture ended with; a ring was a pulse, long over
            Indicator(port, c.Line).State = c.Line == ControlLine.Ri ? false : c.State;
        }
        _chunkChars = file.Chunks.Sum(c => (long)c.Hex.Length);
        _started = file.Started;
        _recorded = new BusMonitorSettings(s.PortName ?? "", s.BaudRate, s.Parity, s.DataBits, s.StopBits, Framing, twoPort ? s.PortB ?? "" : null);
        CaptureName = System.IO.Path.GetFileName(path);
        Replay();
        Status = $"Opened {CaptureName}: recorded {file.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss} on " +
                 (twoPort ? $"{s.PortName} (A) and {s.PortB} (B)" : s.PortName) + $", {_all.Count} frames.";
    }

    /// <summary>Splits and decodes the captured chunks again with the current framing (RTU or ASCII) and serial settings.</summary>
    [RelayCommand]
    public void Redecode()
    {
        if (IsRunning || _chunks.Count == 0)
            return;
        Replay();
        Status = $"Decoded again as {(Framing == FrameProtocol.Ascii ? "ASCII" : "RTU")}: {_all.Count} frames.";
    }

    private void Replay()
    {
        ClearFrames();
        _framing = Framing;
        // on the recording's own clock, so a live session that continues it (Start) lines up with these frames
        _startTicks = _recordTicks;
        var noResponse = new List<byte>();
        foreach (var f in BusCapture.Split(_chunks, Framing, BaudRate, Settings.BitsPerChar, noResponse.Add))
            _incoming.Enqueue(f with { StartTicks = f.StartTicks + _recordTicks, EndTicks = f.EndTicks + _recordTicks });
        foreach (var slave in noResponse)
            _noResponse.Enqueue(slave);
        Drain();
        UpdateHints();
        OnPropertyChanged(nameof(HasCapture));
    }

    /// <summary>The frames now shown (filters apply) as CSV.</summary>
    public void ExportCsv(string path)
    {
        using var w = new System.IO.StreamWriter(path, false, new System.Text.UTF8Encoding(true));
        w.WriteLine(BusCapture.CsvHeader);
        foreach (var l in Lines)
            w.WriteLine(BusCapture.CsvLine(_started, l.Time, l.Dir, l.Frame, l.IsProblem, l.Hex, l.Decoded));
        Status = $"Exported {Lines.Count} frames to {System.IO.Path.GetFileName(path)}";
    }

    /// <summary>The frames now shown (filters apply; garbage left out) as PCAP for Wireshark.</summary>
    public void ExportPcap(string path)
    {
        using var stream = System.IO.File.Create(path);
        BusCapture.WritePcap(stream, Lines.Select(l => l.Frame), _started, _startTicks);
        Status = $"Exported {Lines.Count(l => l.Frame.Kind != BusFrameKind.Garbage)} frames to {System.IO.Path.GetFileName(path)} " +
                 "(Wireshark: map DLT_USER 147 to mbrtu)";
    }

    // ---------- filters (spec 14 FL-1, FL-5) ----------

    [ObservableProperty] public partial bool ProblemsOnly { get; set; }
    [ObservableProperty] public partial MonitorDirectionFilter DirectionFilter { get; set; }
    /// <summary>Slave addresses to show, e.g. "1, 3-5"; empty shows all.</summary>
    [ObservableProperty] public partial string? SlaveFilter { get; set; }
    [ObservableProperty] public partial string? SlaveFilterError { get; set; }
    /// <summary>The filter in words, shown above the list so a filtered log isn't taken for the whole log (FL-5).</summary>
    [ObservableProperty] public partial string FilterText { get; set; } = "";

    partial void OnProblemsOnlyChanged(bool value) => Refilter();
    partial void OnDirectionFilterChanged(MonitorDirectionFilter value) => Refilter();

    partial void OnSlaveFilterChanged(string? value)
    {
        SlaveFilterError = null;
        _slaveSet = null;
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (TryParseSlaves(value, out var set))
                _slaveSet = set;
            else
                SlaveFilterError = "Use slave numbers and ranges, e.g. 1, 3-5";
        }
        Refilter();
    }

    /// <summary>"1, 3-5, 17" → {1, 3, 4, 5, 17}. Addresses 0-255.</summary>
    public static bool TryParseSlaves(string text, out HashSet<int> set)
    {
        set = [];
        foreach (var part in text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = part.Split('-');
            if (ends.Length is < 1 or > 2 || !int.TryParse(ends[0], out int a) || !int.TryParse(ends[^1], out int b)
                || a < 0 || b > 255 || a > b)
                return false;
            for (int i = a; i <= b; i++)
                set.Add(i);
        }
        return set.Count > 0;
    }

    private bool Passes(MonitorLine l)
    {
        if (ProblemsOnly && !l.IsProblem)
            return false;
        if (DirectionFilter == MonitorDirectionFilter.Requests && !l.IsRequest)
            return false;
        if (DirectionFilter == MonitorDirectionFilter.Responses && !l.IsResponse)
            return false;
        if (_slaveSet is { } set && (l.Frame.Slave is not { } s || !set.Contains(s)))
            return false;
        return true;
    }

    private void Refilter()
    {
        Lines.Clear();
        foreach (var l in _all)
            if (Passes(l))
                Lines.Add(l);
        var parts = new List<string>();
        if (DirectionFilter != MonitorDirectionFilter.All)
            parts.Add(DirectionFilter == MonitorDirectionFilter.Requests ? "requests only" : "responses only");
        if (_slaveSet is not null)
            parts.Add($"slaves {SlaveFilter!.Trim()}");
        if (ProblemsOnly)
            parts.Add("problems only");
        FilterText = parts.Count == 0 ? "" : $"Filtered: {string.Join(", ", parts)} · showing {Lines.Count} of {_all.Count}";
    }

    // ---------- workspace ----------

    public WorkspaceMonitor ToModel() => new(PortName, BaudRate, Parity, DataBits, StopBits, Framing, Mode, PortNameB);

    public async Task ApplyAsync(WorkspaceMonitor m)
    {
        if (IsRunning)
            await StopAsync();
        BaudRate = m.BaudRate;
        Parity = m.Parity;
        DataBits = m.DataBits;
        StopBits = m.StopBits;
        Framing = m.Framing == FrameProtocol.Ascii ? FrameProtocol.Ascii : FrameProtocol.Rtu;
        if (m.PortName is { } port)
        {
            if (!Ports.Contains(port))
                Ports.Add(port);
            PortName = port;
        }
        Mode = m.Mode == BusTapMode.TwoPort ? BusTapMode.TwoPort : BusTapMode.Bus;
        if (m.PortNameB is { } portB)
        {
            if (!Ports.Contains(portB))
                Ports.Add(portB);
            PortNameB = portB;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Stop();
        await _service.DisposeAsync();
    }
}
