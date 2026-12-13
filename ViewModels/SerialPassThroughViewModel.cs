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

/// <summary>
/// The Serial Pass-through document (spec 14 CAP-3, MON-4): Gekpull opens the device's real serial port and one end of a
/// virtual serial pair (a pty it creates on macOS/Linux, a com0com port on Windows); the application opens the other end.
/// Every byte is relayed unchanged and shown decoded, with the direction known for certain and the device's response
/// time. Splitting and pairing are the Bus Monitor's two-port tap (<see cref="BusTapMerger"/>: A = application, B = device).
/// </summary>
public partial class SerialPassThroughViewModel : ViewModelBase, IDocument, IAsyncDisposable
{
    public string DocTitle => "Serial Pass-through";
    public override string ToString() => DocTitle;

    public const int MaxLines = 20000;
    private const int MaxLog = 200;
    /// <summary>The capture keeps at most this many bytes; the oldest chunks go first.</summary>
    public const int MaxCaptureBytes = 32 * 1024 * 1024;

    private readonly SerialPassThroughService _service;
    private readonly ConcurrentQueue<PassChunk> _incoming = new();
    private readonly ConcurrentQueue<string> _notes = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private BusTapMerger? _merger;
    private readonly List<byte> _noResponse = [];
    private readonly List<MonitorLine> _all = [];
    private readonly List<MonitorLine> _new = [];
    private readonly Dictionary<byte, ModbusRequestInfo?> _lastRequest = [];
    private long _startTicks;
    private FrameProtocol _framing;

    // the recording (spec 14 SE-1): every relayed chunk, A = from the application, B = from the device
    private readonly List<CaptureChunk> _chunks = [];
    private long _chunkChars;
    private DateTimeOffset _started = DateTimeOffset.Now;
    private long _recordTicks;
    private SerialPassCaptureSettings? _recorded;

    public SerialPassThroughViewModel(Func<SerialPassSettings, IApplicationSide>? openApp = null, Func<SerialPassSettings, IPassDevice>? openDevice = null)
    {
        _service = new SerialPassThroughService(openApp, openDevice);
        _service.Relayed += _incoming.Enqueue;
        _service.Note += _notes.Enqueue;
        _service.StateChanged += st => Dispatcher.UIThread.Post(() => ApplyState(st));
        _service.Stopped += ex => Dispatcher.UIThread.Post(() => OnStopped(ex));
        _timer.Tick += (_, _) => Drain();
        UsePty = CanCreatePty;
        RefreshPorts();
    }

    // ---------- settings ----------

    public ObservableCollection<string> Ports { get; } = [];
    public int[] BaudRates { get; } = [1200, 2400, 4800, 9600, 14400, 19200, 38400, 57600, 115200];
    public Parity[] Parities { get; } = [Parity.None, Parity.Even, Parity.Odd];
    public int[] DataBitsChoices { get; } = [7, 8];
    public StopBits[] StopBitsChoices { get; } = [StopBits.One, StopBits.Two];
    public FrameProtocol[] Framings { get; } = [FrameProtocol.Rtu, FrameProtocol.Ascii];
    public RtsControl[] RtsChoices { get; } = Enum.GetValues<RtsControl>();

    /// <summary>macOS and Linux: Gekpull can create the virtual port (a pty) itself.</summary>
    public static bool CanCreatePty => PseudoTerminal.IsSupported;

    /// <summary>The device's real serial port.</summary>
    [ObservableProperty] public partial string? DevicePort { get; set; }
    [ObservableProperty] public partial int BaudRate { get; set; } = 9600;
    [ObservableProperty] public partial Parity Parity { get; set; } = Parity.None;
    [ObservableProperty] public partial int DataBits { get; set; } = 8;
    [ObservableProperty] public partial StopBits StopBits { get; set; } = StopBits.One;
    [ObservableProperty] public partial FrameProtocol Framing { get; set; } = FrameProtocol.Rtu;
    /// <summary>RS-485 direction control on the device port, for adapters that don't switch on their own (spec 14 MT-4).</summary>
    [ObservableProperty] public partial RtsControl Rts { get; set; } = RtsControl.Off;

    /// <summary>Create a pty for the application (macOS/Linux), or use an existing virtual pair's port (<see cref="ApplicationPort"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesNamedPort), nameof(Help))]
    public partial bool UsePty { get; set; }

    public bool UsesNamedPort => !UsePty;

    /// <summary>Gekpull's end of a virtual serial pair, e.g. COM20 of com0com's COM20 ↔ COM21 (the application opens COM21).</summary>
    [ObservableProperty] public partial string? ApplicationPort { get; set; }

    public string Help => UsePty
        ? "Gekpull creates a virtual serial port; the application (SCADA, HMI, another master) opens it instead of the real port. Every byte is relayed unchanged both ways, so direction is known for certain. Times are approximate (OS and adapter buffering)."
        : "Install a virtual serial pair (com0com on Windows), enter Gekpull's end here and open the other end in the application. Every byte is relayed unchanged both ways. Times are approximate (OS and adapter buffering).";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStopped))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    public partial bool IsRunning { get; set; }
    public bool IsStopped => !IsRunning;

    [ObservableProperty] public partial string Status { get; set; } =
        "Stopped. Gekpull sits between the application and the device: it forwards every byte unchanged and sends none of its own.";

    /// <summary>What the application must open (the pty path, or Gekpull's end of the pair) while running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasApplicationPath))]
    public partial string? ApplicationPath { get; set; }
    public bool HasApplicationPath => ApplicationPath is not null;

    /// <summary>True/false when the pair tells (a pty); null when it can't or while stopped.</summary>
    [ObservableProperty] public partial bool? ApplicationConnected { get; set; }
    [ObservableProperty] public partial bool DeviceOpen { get; set; }
    [ObservableProperty] public partial string ApplicationState { get; set; } = "not open";
    [ObservableProperty] public partial string DeviceState { get; set; } = "closed";

    public SerialPassSettings Settings => new(DevicePort?.Trim() ?? "", BaudRate, Parity, DataBits, StopBits, Framing, Rts,
        UsePty && CanCreatePty ? null : ApplicationPort?.Trim() ?? "");

    [RelayCommand]
    private void RefreshPorts()
    {
        var current = DevicePort;
        Ports.Clear();
        foreach (var p in SerialPort.GetPortNames().Where(p => !p.StartsWith("/dev/tty.", StringComparison.Ordinal)).Order())
            Ports.Add(p);
        if (!string.IsNullOrEmpty(current) && !Ports.Contains(current))
            Ports.Add(current);
        DevicePort = current ?? Ports.FirstOrDefault();
    }

    private string? Validate()
    {
        if (string.IsNullOrWhiteSpace(DevicePort))
            return "Choose the device's serial port.";
        if (!UsePty || !CanCreatePty)
        {
            if (string.IsNullOrWhiteSpace(ApplicationPort))
                return CanCreatePty
                    ? "Enter Gekpull's end of the virtual serial pair, or let Gekpull create a virtual port."
                    : "Enter Gekpull's end of the virtual serial pair (install com0com; e.g. COM20 here, and COM21 in the application).";
            if (string.Equals(ApplicationPort.Trim(), DevicePort.Trim(), StringComparison.OrdinalIgnoreCase))
                return "The application side and the device port must be different ports.";
        }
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
        var rec = new SerialPassCaptureSettings(s.DevicePort, s.BaudRate, s.Parity, s.DataBits, s.StopBits, s.Framing, s.Rts, s.ApplicationPort);
        // a new session continues the live recording on the same clock, unless a file is shown or a setting that the
        // recorded bytes depend on changed (port, serial format; the framing is only how they are decoded)
        if (CaptureName is not null || _chunks.Count > 0 && _recorded is { } r && r with { Framing = rec.Framing, Rts = rec.Rts } != rec with { Framing = rec.Framing, Rts = rec.Rts })
            Clear();
        if (_chunks.Count == 0)
        {
            _started = DateTimeOffset.Now;
            _recordTicks = Stopwatch.GetTimestamp();
        }
        _recorded = rec;
        _framing = Framing;
        NewMerger(s);
        _startTicks = _recordTicks;
        try
        {
            _service.Start(s);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException or InvalidOperationException)
        {
            Status = s.UsesPty ? $"Can't create the virtual serial port: {ex.Message}" : $"Can't open {s.ApplicationPort}: {ex.Message}";
            return;
        }
        ApplicationPath = _service.ApplicationPath;
        IsRunning = true;
        _timer.Start();
        Status = s.UsesPty
            ? $"Relaying {s.Describe()}. Open {ApplicationPath} in the application instead of the device's port."
            : $"Relaying {s.Describe()} through {ApplicationPath}. Open the other end of the pair in the application.";
        AddLog($"Started: application side {ApplicationPath}, device {s.Describe()}");
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public Task StopAsync() => _service.StopAsync();

    private void ApplyState(SerialPassState st)
    {
        if (!IsRunning)
            return;
        ApplicationConnected = st.ApplicationConnected;
        DeviceOpen = st.DeviceOpen;
        ApplicationState = st.ApplicationConnected switch
        {
            true => "connected",
            false => "not connected (waiting for the application to open the port)",
            null => "open (a virtual pair can't tell whether the application has its end open)",
        };
        DeviceState = st.DeviceOpen ? "open" : st.DeviceError is { } e ? $"not open: {e}" : "opening…";
    }

    private void OnStopped(Exception? ex)
    {
        if (!IsRunning)
            return;
        Drain();
        FlushMerger();
        Show();
        _timer.Stop();
        IsRunning = false;
        ApplicationPath = null;
        ApplicationConnected = null;
        DeviceOpen = false;
        ApplicationState = "not open";
        DeviceState = "closed";
        Status = ex is null ? $"Stopped. {Frames} frames relayed." : $"Stopped: {ex.Message}";
        AddLog(Status);
    }

    // ---------- frames ----------

    public ObservableCollection<MonitorLine> Lines { get; } = [];
    public ObservableCollection<MonitorSlaveStats> UnitStats { get; } = [];
    /// <summary>The application and device sides opening and closing, newest last.</summary>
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

    private void NewMerger(SerialPassSettings s)
    {
        double silenceMs = BusFrameSplitter.SilenceMs(s.BaudRate, s.BitsPerChar, BusMonitorService.SilenceFloorMs);
        _merger = new BusTapMerger(s.Framing, BusCapture.Ticks((long)(silenceMs * 1000)));
        _merger.NoResponse += _noResponse.Add;
        _lastRequest.Clear();
    }

    /// <summary>Takes relayed chunks onto the list and into the recording (UI thread). Public for tests and MCP.</summary>
    public void Drain()
    {
        while (_notes.TryDequeue(out var note))
            AddLog(note);
        if (_merger is null)
            return;
        long now = _service.Timestamp(); // every chunk stamped before this is already queued
        bool hadCapture = _chunks.Count > 0;
        while (_incoming.TryDequeue(out var c))
        {
            var port = c.FromApplication ? BusPort.A : BusPort.B;
            var chunk = new CaptureChunk(BusCapture.Microseconds(c.Ticks - _recordTicks), BusCapture.Hex(c.Data), port);
            _chunks.Add(chunk);
            _chunkChars += chunk.Hex.Length;
            // the time the capture keeps (whole microseconds), so a reopened capture shows exactly these response times;
            // then as BusCapture.Split does on a replay: what silence ended before this chunk, then the chunk
            long t = _recordTicks + BusCapture.Ticks(chunk.Us);
            AddFrames(_merger.Idle(t));
            AddFrames(_merger.Add(port, c.Data, t));
        }
        if (_chunkChars > 2L * MaxCaptureBytes)
        {
            int drop = 0;
            while (_chunkChars > 2L * MaxCaptureBytes && drop < _chunks.Count)
                _chunkChars -= _chunks[drop++].Hex.Length;
            _chunks.RemoveRange(0, drop);
        }
        if (!hadCapture && _chunks.Count > 0)
            OnPropertyChanged(nameof(HasCapture));
        if (IsRunning)
            AddFrames(_merger.Idle(now));
        Show();
    }

    private void FlushMerger()
    {
        if (_merger is not null)
            AddFrames(_merger.Flush());
    }

    private void AddFrames(List<BusFrame> frames)
    {
        foreach (var f in frames)
            AddFrame(f);
        foreach (var slave in _noResponse)
            Stats(slave).NoResponse++;
        _noResponse.Clear();
    }

    private void Show()
    {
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
        bool added = false;
        for (int i = Math.Max(0, _new.Count - MaxLines); i < _new.Count; i++)
        {
            if (gone?.Contains(_new[i]) == true)
                continue;
            Lines.Add(_new[i]);
            added = true;
        }
        _new.Clear();
        if (added)
            LinesAdded?.Invoke(this, EventArgs.Empty);
    }

    private void AddFrame(BusFrame f)
    {
        double secs = (f.StartTicks - _startTicks) / (double)Stopwatch.Frequency;
        string hex = ModbusFrameDecoder.FormatBytes(f.Data, _framing);
        string dir, decoded;
        bool problem;
        if (f.Kind == BusFrameKind.Garbage)
        {
            dir = "ERR";
            decoded = $"{f.Data.Length} byte(s) from the {(f.Port == BusPort.B ? "device" : "application")} that are no {(_framing == FrameProtocol.Ascii ? "ASCII" : "RTU")} frame (wrong framing or serial settings?)";
            problem = true;
        }
        else
        {
            bool isRequest = f.Direction == BusDirection.Request;
            var last = f.AnsweredRequest ?? (f.Slave is { } sl && _lastRequest.TryGetValue(sl, out var r) ? r : null);
            var d = ModbusFrameDecoder.Decode(_framing, f.Data, isRequest, isRequest ? null : last);
            if (isRequest && d.Request is { } req)
                _lastRequest[req.Slave] = req;
            dir = isRequest ? "REQ" : "RSP";
            decoded = d.Text;
            problem = d.IsProblem || f.Kind == BusFrameKind.BadChecksum || d.Text.Contains("EXCEPTION", StringComparison.Ordinal);
        }
        var line = new MonitorLine { Frame = f, Time = secs.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture), Dir = dir, Hex = hex, Decoded = decoded, IsProblem = problem };
        Count(line);
        _all.Add(line);
        _new.Add(line);
    }

    private void Count(MonitorLine line)
    {
        var f = line.Frame;
        Frames++;
        if (line.IsProblem)
            Problems++;
        if (f.Kind == BusFrameKind.Garbage || f.Slave is not { } unit)
            return;
        var st = Stats(unit);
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

    private MonitorSlaveStats Stats(byte unit)
    {
        var st = UnitStats.FirstOrDefault(s => s.Slave == unit);
        if (st is null)
        {
            st = new MonitorSlaveStats(unit);
            int i = 0;
            while (i < UnitStats.Count && UnitStats[i].Slave < unit)
                i++;
            UnitStats.Insert(i, st);
        }
        return st;
    }

    /// <summary>Clears the frames and the recording (a running relay keeps its half-received frames).</summary>
    [RelayCommand]
    private void Clear()
    {
        ClearFrames();
        _chunks.Clear();
        _chunkChars = 0;
        if (!IsRunning)
            _recorded = null; // a running relay keeps its settings and clock
        CaptureName = null;
        OnPropertyChanged(nameof(HasCapture));
    }

    private void ClearFrames()
    {
        if (!IsRunning)
            _merger = null;
        _all.Clear();
        _new.Clear();
        Lines.Clear();
        UnitStats.Clear();
        Frames = Problems = 0;
    }

    // ---------- capture files and export (spec 14 SE-1, SE-3, SE-4) ----------

    /// <summary>The opened capture file's name; null for a live session.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCapture))]
    public partial string? CaptureName { get; set; }

    public bool HasCapture => _chunks.Count > 0 || CaptureName is not null;
    public int CaptureChunks => _chunks.Count;

    public SerialPassCaptureFile ToCapture()
    {
        var s = Settings;
        var r = _recorded ?? new SerialPassCaptureSettings(s.DevicePort, s.BaudRate, s.Parity, s.DataBits, s.StopBits, Framing, s.Rts, s.ApplicationPort);
        return new(SerialPassCaptureFile.CurrentVersion, _started, r with { Framing = _chunks.Count > 0 ? _framing : Framing },
            [.. _chunks], "Gekpull " + (typeof(SerialPassThroughViewModel).Assembly.GetName().Version?.ToString(3) ?? ""), SerialPassCaptureFile.KindName);
    }

    public async Task SaveCaptureAsync(string path)
    {
        Drain();
        await ToCapture().SaveAsync(path);
        Status = $"Saved {_chunks.Count} chunks ({_all.Count} frames) to {System.IO.Path.GetFileName(path)}";
    }

    /// <summary>Opens a saved capture: its settings, and its frames decoded again (a running relay stops).</summary>
    public async Task OpenCaptureAsync(string path)
    {
        var file = await SerialPassCaptureFile.LoadAsync(path);
        for (int i = 0; i < file.Chunks.Length; i++)
        {
            var c = file.Chunks[i];
            if (c?.Hex is null || c.Hex.Length % 2 != 0 || !System.Text.RegularExpressions.Regex.IsMatch(c.Hex, "^[0-9A-Fa-f]*$"))
                throw new System.IO.InvalidDataException($"Chunk {i + 1} of the capture is damaged (its bytes aren't hex).");
            if (c.Us < 0 || c.Port is not (BusPort.A or BusPort.B))
                throw new System.IO.InvalidDataException($"Chunk {i + 1} of the capture is damaged (bad time or side).");
        }
        if (IsRunning)
        {
            await StopAsync();
            OnStopped(null);
        }
        Clear();
        var s = file.Settings;
        DevicePort = s.PortName ?? "";
        if (!Ports.Contains(DevicePort) && DevicePort.Length > 0)
            Ports.Add(DevicePort);
        BaudRate = s.BaudRate > 0 ? s.BaudRate : 9600;
        Parity = s.Parity;
        DataBits = s.DataBits is 7 or 8 ? s.DataBits : 8;
        StopBits = s.StopBits == StopBits.Two ? StopBits.Two : StopBits.One;
        Framing = s.Framing == FrameProtocol.Ascii ? FrameProtocol.Ascii : FrameProtocol.Rtu;
        Rts = s.Rts;
        _chunks.AddRange(file.Chunks);
        _chunkChars = file.Chunks.Sum(c => (long)c.Hex.Length);
        _started = file.Started;
        _recordTicks = 0;
        _recorded = s with { PortName = DevicePort, Framing = Framing };
        CaptureName = System.IO.Path.GetFileName(path);
        Replay();
        Status = $"Opened {CaptureName}: recorded {file.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss} relaying {s.PortName}, {_all.Count} frames.";
    }

    /// <summary>Splits and decodes the recorded chunks again with the Framing and serial settings now chosen.</summary>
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
        _startTicks = _recordTicks;
        _lastRequest.Clear();
        var s = Settings;
        var frames = BusCapture.Split(_chunks, Framing, s.BaudRate, s.BitsPerChar, _noResponse.Add);
        // Split counts from the capture's start (0); a live recording's chunks count from _recordTicks
        AddFrames(_recordTicks == 0 ? frames : frames.ConvertAll(f => f with { StartTicks = f.StartTicks + _recordTicks, EndTicks = f.EndTicks + _recordTicks }));
        Show();
        OnPropertyChanged(nameof(HasCapture));
    }

    /// <summary>The frames now shown as CSV.</summary>
    public void ExportCsv(string path)
    {
        using var w = new System.IO.StreamWriter(path, false, new System.Text.UTF8Encoding(true));
        w.WriteLine(BusCapture.CsvHeader);
        foreach (var l in Lines)
            w.WriteLine(BusCapture.CsvLine(_started, l.Time, l.Dir, l.Frame, l.IsProblem, l.Hex, l.Decoded));
        Status = $"Exported {Lines.Count} frames to {System.IO.Path.GetFileName(path)}";
    }

    /// <summary>The frames now shown (garbage left out) as PCAP for Wireshark, link type DLT_USER0.</summary>
    public void ExportPcap(string path)
    {
        using (var stream = System.IO.File.Create(path))
            BusCapture.WritePcap(stream, Lines.Select(l => l.Frame), _started, _startTicks);
        Status = $"Exported {Lines.Count(l => l.Frame.Kind != BusFrameKind.Garbage)} frames to {System.IO.Path.GetFileName(path)} " +
                 "(Wireshark: map DLT_USER 147 to mbrtu)";
    }

    // ---------- workspace ----------

    public WorkspaceSerialPassThrough ToModel() =>
        new(DevicePort, BaudRate, Parity, DataBits, StopBits, Framing, Rts, UsePty, string.IsNullOrWhiteSpace(ApplicationPort) ? null : ApplicationPort.Trim());

    public async Task ApplyAsync(WorkspaceSerialPassThrough m)
    {
        if (IsRunning)
            await StopAsync();
        DevicePort = m.DevicePort;
        if (!string.IsNullOrEmpty(m.DevicePort) && !Ports.Contains(m.DevicePort))
            Ports.Add(m.DevicePort);
        BaudRate = m.BaudRate > 0 ? m.BaudRate : 9600;
        Parity = m.Parity;
        DataBits = m.DataBits is 7 or 8 ? m.DataBits : 8;
        StopBits = m.StopBits == StopBits.Two ? StopBits.Two : StopBits.One;
        Framing = m.Framing == FrameProtocol.Ascii ? FrameProtocol.Ascii : FrameProtocol.Rtu;
        Rts = m.Rts;
        UsePty = m.UsePty && CanCreatePty;
        ApplicationPort = m.ApplicationPort;
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Stop();
        await _service.DisposeAsync();
    }
}
