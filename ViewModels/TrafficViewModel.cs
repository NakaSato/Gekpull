using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>
/// Communication traffic page and protocol analyzer: every Tx/Rx frame as hex next to its decoded meaning
/// (RTU CRC, ASCII LRC, TCP MBAP; FC01-06/08/11/15/16/17/22/23/43 requests, responses and exceptions). Entries are queued from the
/// polling thread and added in batches every 100 ms, so the UI keeps up even at fast poll rates.
/// </summary>
public partial class TrafficViewModel : ViewModelBase, IDocument
{
    public string DocTitle => "Traffic";

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => DocTitle;

    private const int MaxLines = 2000;
    private readonly ConcurrentQueue<TrafficEntry> _pending = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly System.Collections.Generic.Dictionary<string, ModbusRequestInfo?> _lastRequestBySource = [];
    private Regex? _highlight;

    /// <summary>Entries arrive through <see cref="Add"/> (any thread), from every connection and the simulator.</summary>
    public TrafficViewModel()
    {
        _timer.Tick += (_, _) => Drain();
        _timer.Start();
    }

    public ObservableCollection<TrafficLine> Lines { get; } = [];

    [ObservableProperty] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial bool AutoScroll { get; set; } = true;
    [ObservableProperty] public partial long TxCount { get; set; }
    [ObservableProperty] public partial long RxCount { get; set; }
    [ObservableProperty] public partial long ErrorCount { get; set; }

    public TrafficViewMode[] ViewModes { get; } = Enum.GetValues<TrafficViewMode>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHex), nameof(ShowDecoded))]
    public partial TrafficViewMode ViewMode { get; set; } = TrafficViewMode.Both;

    public bool ShowHex => ViewMode != TrafficViewMode.Decoded;
    public bool ShowDecoded => ViewMode != TrafficViewMode.Hex;

    /// <summary>Regex; matching lines are highlighted. Invalid patterns set HighlightError.</summary>
    [ObservableProperty] public partial string? HighlightPattern { get; set; }
    [ObservableProperty] public partial string? HighlightError { get; set; }
    [ObservableProperty] public partial int HighlightCount { get; set; }

    partial void OnHighlightPatternChanged(string? value)
    {
        HighlightError = null;
        _highlight = null;
        if (!string.IsNullOrEmpty(value))
        {
            try
            {
                _highlight = new Regex(value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));
            }
            catch (ArgumentException ex)
            {
                HighlightError = ex.Message;
            }
        }
        int count = 0;
        foreach (var line in Lines)
            if (line.IsHighlighted = Matches(line))
                count++;
        HighlightCount = count;
    }

    private bool Matches(TrafficLine line)
    {
        if (_highlight is null)
            return false;
        try
        {
            return _highlight.IsMatch(line.SearchText);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>Raised after a batch was appended (the view scrolls to the end if AutoScroll).</summary>
    public event EventHandler? LinesAppended;

    /// <summary>Adds an info line (any thread). Used to show MCP client actions in the log.</summary>
    /// <summary>Adds an entry from another source (any thread), e.g. the slave simulator.</summary>
    public void Add(TrafficEntry entry)
    {
        if (!IsPaused)
            _pending.Enqueue(entry);
    }

    public void Note(string message) =>
        _pending.Enqueue(new TrafficEntry(DateTime.Now, TrafficKind.Info, Message: message));

    /// <summary>The newest <paramref name="count"/> lines (UI thread).</summary>
    public TrafficLine[] Snapshot(int count, bool problemsOnly)
    {
        Drain();
        var src = problemsOnly ? Lines.Where(l => l.IsProblem) : Lines;
        return src.TakeLast(Math.Clamp(count, 1, MaxLines)).ToArray();
    }

    [RelayCommand]
    private void Clear()
    {
        _pending.Clear();
        Lines.Clear();
        _lastRequestBySource.Clear();
        TxCount = RxCount = ErrorCount = HighlightCount = 0;
    }

    private void Drain()
    {
        bool any = false;
        while (_pending.TryDequeue(out var e))
        {
            switch (e.Kind)
            {
                case TrafficKind.Tx: TxCount++; break;
                case TrafficKind.Rx: RxCount++; break;
                case TrafficKind.Error: ErrorCount++; break;
            }
            // pair requests/responses per source: master and simulator frames can interleave
            _lastRequestBySource.TryGetValue(e.Source ?? "", out var last);
            var line = TrafficLine.From(e, ref last);
            _lastRequestBySource[e.Source ?? ""] = last;
            if (Matches(line))
            {
                line.IsHighlighted = true;
                HighlightCount++;
            }
            Lines.Add(line);
            any = true;
        }
        if (!any)
            return;
        while (Lines.Count > MaxLines)
        {
            if (Lines[0].IsHighlighted)
                HighlightCount--;
            Lines.RemoveAt(0);
        }
        LinesAppended?.Invoke(this, EventArgs.Empty);
    }
}

public enum TrafficViewMode { Both, Hex, Decoded }

/// <summary>
/// One log line. Text: hex dump of the frame (or the message). Check: checksum/header verdict. Summary: decoded PDU.
/// Note: Check + Summary in one string (used by the MCP get_traffic tool).
/// </summary>
public sealed partial class TrafficLine : ObservableObject
{
    public TrafficLine(string time, TrafficKind kind, string text, string? check, string? summary, bool isProblem, string? source = null)
    {
        Source = source;
        Time = time;
        Kind = kind;
        Text = text;
        Check = check;
        Summary = summary;
        IsProblem = isProblem;
    }

    public string Time { get; }
    public TrafficKind Kind { get; }
    public string Text { get; }
    public string? Check { get; }
    public string? Summary { get; }
    public bool IsProblem { get; }
    public bool HasData => Check is not null;
    public string? Source { get; }
    public string KindText => Source is null ? Kind.ToString().ToUpperInvariant() : $"{Source} {Kind.ToString().ToUpperInvariant()}";

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => $"{Time} {KindText} {Text}{(Note is null ? "" : ", " + Note)}";

    public string? Note => (Check, Summary) switch
    {
        (null, _) => null,
        (var c, null or "") => c,
        var (c, sm) => $"{c} · {sm}",
    };

    /// <summary>Set when the line matches the highlight regex.</summary>
    [ObservableProperty] public partial bool IsHighlighted { get; set; }

    /// <summary>Text searched by the highlight regex.</summary>
    public string SearchText => Note is null ? Text : $"{Text} {Note}";

    /// <summary>
    /// Builds a line, decoding frames with <see cref="ModbusFrameDecoder"/>. <paramref name="lastRequest"/> is the
    /// last request seen (updated when this entry is a request) so the response can be interpreted.
    /// </summary>
    public static TrafficLine From(TrafficEntry e, ref ModbusRequestInfo? lastRequest)
    {
        string time = e.Timestamp.ToString("HH:mm:ss.fff");
        if (e.Data is not { } d)
            return new(time, e.Kind, e.Message ?? "", null, null, e.Kind == TrafficKind.Error, e.Source);

        bool isRequest = e.IsRequest ?? e.Kind == TrafficKind.Tx;
        var decoded = ModbusFrameDecoder.Decode(e.Protocol, d, isRequest, isRequest ? null : lastRequest);
        if (isRequest)
            lastRequest = decoded.Request;
        string hex = ModbusFrameDecoder.FormatBytes(d, decoded.Protocol);
        return new(time, e.Kind, hex, decoded.Check, decoded.Summary, decoded.IsProblem, e.Source);
    }
}

public static class TrafficConverters
{
    public static readonly Avalonia.Data.Converters.IValueConverter IsTx =
        new Avalonia.Data.Converters.FuncValueConverter<TrafficKind, bool>(k => k == TrafficKind.Tx);
    public static readonly Avalonia.Data.Converters.IValueConverter IsRx =
        new Avalonia.Data.Converters.FuncValueConverter<TrafficKind, bool>(k => k == TrafficKind.Rx);
}
