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
    /// <summary>Lines made since the list was last updated (added to <see cref="Lines"/> by <see cref="Show"/>).</summary>
    private readonly List<MonitorLine> _new = [];
    /// <summary>The application connection of each line (MonitorLine is shared with the Bus Monitor, which has none).</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<MonitorLine, object> _clientOf = [];
    private long _startTicks;
    private FrameProtocol _framing;

    // the recording (spec 14 SE-1): every relayed chunk, capped at MaxCaptureBytes
    private readonly List<PassCaptureChunk> _chunks = [];
    private long _chunkChars;
    /// <summary>The capture keeps at most this many bytes; the oldest chunks go first.</summary>
    public const int MaxCaptureBytes = 32 * 1024 * 1024;
    private DateTimeOffset _started = DateTimeOffset.Now;
    /// <summary>The Stopwatch time chunk times count from (0 for an opened file), and the settings it was recorded with.</summary>
    private long _recordTicks;
    private PassCaptureSettings? _recorded;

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
        var rec = new PassCaptureSettings(s.BindAddress, s.ListenPort, s.TargetHost, s.TargetPort, Framing);
        // a new session continues the live recording on the same clock, unless an opened file is shown or the
        // endpoints changed
        if (CaptureName is not null || _chunks.Count > 0 && _recorded != rec with { Framing = _recorded!.Framing })
            Clear();
        if (_chunks.Count == 0)
        {
            _started = DateTimeOffset.Now;
            _recordTicks = Stopwatch.GetTimestamp();
            _recorded = rec;
        }
        _framing = Framing;
        _splitters.Clear();
        _pending.Clear();
        _startTicks = _recordTicks;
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
        if (!IsRunning)
            return; // already handled (opening a capture stops the relay and finishes at once)
        Drain();
        FlushSplitters(); // a replay ends the same way, so live and replayed lines match
        Show();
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

    /// <summary>Takes relayed chunks onto the list and into the recording (UI thread). Public for tests.</summary>
    public void Drain()
    {
        while (_notes.TryDequeue(out var note))
            AddLog(note);
        bool hadCapture = _chunks.Count > 0;
        while (_incoming.TryDequeue(out var c))
        {
            var chunk = new PassCaptureChunk(BusCapture.Microseconds(c.Ticks - _recordTicks), c.Client, c.FromApplication, BusCapture.Hex(c.Data));
            _chunks.Add(chunk);
            _chunkChars += chunk.Hex.Length;
            Split(c.Client, c.FromApplication, c.Data, c.Ticks);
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
        long now = Stopwatch.GetTimestamp();
        foreach (var ((client, _), splitter) in _splitters)
            foreach (var f in splitter.Idle(now))
                AddFrame(client, f);
        Show();
    }

    private void Split(int client, bool fromApplication, byte[] data, long ticks)
    {
        var key = (client, fromApplication);
        if (!_splitters.TryGetValue(key, out var splitter))
            _splitters[key] = splitter = new PassFrameSplitter(_framing, fromApplication);
        foreach (var f in splitter.Add(data, ticks))
            AddFrame(client, f);
    }

    private void FlushSplitters()
    {
        foreach (var ((client, _), splitter) in _splitters)
            foreach (var f in splitter.Flush())
                AddFrame(client, f);
    }

    /// <summary>
    /// Puts the new lines on the list. Trims to <see cref="MaxLines"/> before adding, so a replay of millions of frames
    /// adds only the last ones to the ObservableCollection.
    /// </summary>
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

    /// <summary>The application connection (#1, #2, …) a line belongs to.</summary>
    public int ClientOf(MonitorLine line) => _clientOf.TryGetValue(line, out var c) ? (int)c : 0;

    private void AddFrame(int client, BusFrame f)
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
        _clientOf.AddOrUpdate(line, client);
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

    /// <summary>Clears the frames and the recording (a running relay keeps its half-received frames).</summary>
    [RelayCommand]
    private void Clear()
    {
        ClearFrames();
        _chunks.Clear();
        _chunkChars = 0;
        _recorded = null;
        CaptureName = null;
        OnPropertyChanged(nameof(HasCapture));
    }

    private void ClearFrames()
    {
        if (!IsRunning)
        {
            _splitters.Clear();
            _pending.Clear();
        }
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

    private static string FramingName(FrameProtocol f) => f == FrameProtocol.Tcp ? "Modbus TCP" : "RTU over TCP";

    /// <summary>The recording with the settings it was made with (the framing is the one it was last decoded as).</summary>
    public PassCaptureFile ToCapture()
    {
        var s = Settings;
        var r = _recorded ?? new PassCaptureSettings(s.BindAddress, s.ListenPort, s.TargetHost, s.TargetPort, Framing);
        return new(PassCaptureFile.CurrentVersion, _started, r with { Framing = _chunks.Count > 0 ? _framing : Framing },
            [.. _chunks], "Gekpull " + (typeof(PassThroughViewModel).Assembly.GetName().Version?.ToString(3) ?? ""), PassCaptureFile.KindName);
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
        var file = await PassCaptureFile.LoadAsync(path);
        // check every chunk before anything changes, so a damaged file leaves the document as it was
        for (int i = 0; i < file.Chunks.Length; i++)
        {
            var c = file.Chunks[i];
            if (c?.Hex is null || c.Hex.Length % 2 != 0 || !System.Text.RegularExpressions.Regex.IsMatch(c.Hex, "^[0-9A-Fa-f]*$"))
                throw new System.IO.InvalidDataException($"Chunk {i + 1} of the capture is damaged (its bytes aren't hex).");
            if (c.Us < 0 || c.Client < 0)
                throw new System.IO.InvalidDataException($"Chunk {i + 1} of the capture is damaged (bad time or connection).");
        }
        if (IsRunning)
        {
            await StopAsync();
            OnStopped(null); // the Stopped event is posted: don't let it arrive after the replay
        }
        Clear();
        var s = file.Settings;
        BindAddress = s.BindAddress ?? "";
        ListenPort = s.ListenPort;
        TargetHost = s.TargetHost ?? "";
        TargetPort = s.TargetPort;
        Framing = s.Framing == FrameProtocol.Rtu ? FrameProtocol.Rtu : FrameProtocol.Tcp;
        _chunks.AddRange(file.Chunks);
        _chunkChars = file.Chunks.Sum(c => (long)c.Hex.Length);
        _started = file.Started;
        _recordTicks = 0;
        _recorded = s with { BindAddress = BindAddress, TargetHost = TargetHost, Framing = Framing };
        CaptureName = System.IO.Path.GetFileName(path);
        Replay();
        Status = $"Opened {CaptureName}: recorded {file.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss} relaying {s.TargetHost}:{s.TargetPort}, {_all.Count} frames.";
    }

    /// <summary>Splits and decodes the recorded chunks again with the Framing now chosen (Modbus TCP or RTU over TCP).</summary>
    [RelayCommand]
    public void Redecode()
    {
        if (IsRunning || _chunks.Count == 0)
            return;
        Replay();
        Status = $"Decoded again as {FramingName(Framing)}: {_all.Count} frames.";
    }

    /// <summary>
    /// Feeds the recording through fresh splitters, as the live relay did: per connection and side, paired per connection
    /// (by transaction ID for Modbus TCP), with the recorded times, so response times come out the same.
    /// </summary>
    private void Replay()
    {
        ClearFrames();
        _framing = Framing;
        _startTicks = _recordTicks;
        foreach (var c in _chunks)
        {
            long t = _recordTicks + BusCapture.Ticks(c.Us);
            // the live relay ends frames of unknown length on silence; here time only moves with the chunks
            foreach (var side in new[] { true, false })
                if (_splitters.TryGetValue((c.Client, side), out var sp))
                    foreach (var f in sp.Idle(t))
                        AddFrame(c.Client, f);
            Split(c.Client, c.FromApplication, Convert.FromHexString(c.Hex), t);
        }
        FlushSplitters();
        _splitters.Clear();
        _pending.Clear();
        Show();
        OnPropertyChanged(nameof(HasCapture));
    }

    /// <summary>The frames now shown as CSV.</summary>
    public void ExportCsv(string path)
    {
        using var w = new System.IO.StreamWriter(path, false, new System.Text.UTF8Encoding(true));
        w.WriteLine(PassCapture.CsvHeader);
        foreach (var l in Lines)
            w.WriteLine(PassCapture.CsvLine(_started, new PassCapture.MonitorLineData(l.Time, ClientOf(l), l.Dir, l.Frame, l.IsProblem, l.Hex, l.Decoded)));
        Status = $"Exported {Lines.Count} frames to {System.IO.Path.GetFileName(path)}";
    }

    /// <summary>The frames now shown (garbage left out) as PCAP for Wireshark, link type DLT_USER0.</summary>
    public void ExportPcap(string path)
    {
        using (var stream = System.IO.File.Create(path))
            BusCapture.WritePcap(stream, Lines.Select(l => l.Frame), _started, _startTicks);
        Status = $"Exported {Lines.Count(l => l.Frame.Kind != BusFrameKind.Garbage)} frames to {System.IO.Path.GetFileName(path)} " +
                 $"(Wireshark: map DLT_USER 147 to {PassCapture.Dissector(_framing)})";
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
