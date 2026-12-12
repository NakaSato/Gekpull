using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>Identifies a plotted register: a poll and an address in it.</summary>
public readonly record struct SeriesKey(Guid Poll, ushort Address);

/// <summary>One plotted value from a sample.</summary>
public readonly record struct SeriesPoint(SeriesKey Key, double Value);

/// <summary>
/// Real-time chart page. Any registers of any polls can be plotted together: the series panel lists every poll
/// with its registers, and each one ticked is a line. Samples are queued as the polls read them (UI thread) and
/// ChartView takes them off the queue on its own render timer (about 20 fps), so the redraw rate doesn't depend on
/// the poll rate. Values are plotted after decoding and scaling, with each poll's row settings.
/// </summary>
public partial class ChartViewModel : ViewModelBase, IDocument
{
    private readonly ConcurrentQueue<(ModbusPollViewModel Poll, PollResult Result)> _pending = new();
    /// <summary>What is ticked, kept apart from the rows so it survives range changes and rebuilt rows.</summary>
    private readonly HashSet<SeriesKey> _plotted = [];
    /// <summary>Series drawn against the right-hand Y axis.</summary>
    private readonly HashSet<SeriesKey> _right = [];

    public ChartViewModel(ObservableCollection<ModbusPollViewModel> allPolls)
    {
        AllPolls = allPolls;
        AllPolls.CollectionChanged += OnPollsChanged;
        foreach (var p in AllPolls)
            AddGroup(p);
    }

    public string DocTitle => "Graph";

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => DocTitle;

    /// <summary>Every poll of every connection (maintained by MainViewModel).</summary>
    public ObservableCollection<ModbusPollViewModel> AllPolls { get; }

    /// <summary>The series panel: one group per poll, with a tick box per register.</summary>
    public ObservableCollection<ChartPollGroup> Groups { get; } = [];

    /// <summary>Raised on the UI thread when the plotted series changed; the view adds or removes lines to match <see cref="PlottedSeries"/>.</summary>
    public event EventHandler? PlottedChanged;

    /// <summary>Raised when the history is cleared; the view empties every line.</summary>
    public event EventHandler? Cleared;

    public double[] WindowOptions { get; } = [10, 30, 60, 300];

    /// <summary>Width of the sliding time window, in seconds.</summary>
    [ObservableProperty] public partial double WindowSeconds { get; set; } = 30;

    /// <summary>When on, the X axis follows the newest data and Y fits automatically. Turn off to pan/zoom freely.</summary>
    [ObservableProperty] public partial bool Follow { get; set; } = true;

    public bool HasSeries => _plotted.Count > 0;

    /// <summary>Ticked series that exist in a poll's current range, in panel order.</summary>
    public IReadOnlyList<SeriesItemViewModel> PlottedSeries =>
        [.. Groups.SelectMany(g => g.Items).Where(i => i.IsPlotted)];

    // ---------- polls ----------

    private void OnPollsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var g in Groups.ToList())
                RemoveGroup(g);
            foreach (var p in AllPolls)
                AddGroup(p);
            return;
        }
        foreach (ModbusPollViewModel p in e.OldItems ?? Array.Empty<ModbusPollViewModel>())
            if (Groups.FirstOrDefault(g => g.Poll == p) is { } g)
                RemoveGroup(g);
        foreach (ModbusPollViewModel p in e.NewItems ?? Array.Empty<ModbusPollViewModel>())
            AddGroup(p);
    }

    private void AddGroup(ModbusPollViewModel poll)
    {
        var g = new ChartPollGroup(this, poll);
        poll.Sampled += OnSampled;
        poll.RowsRebuilt += OnRowsRebuilt;
        Groups.Add(g);
    }

    private void RemoveGroup(ChartPollGroup g)
    {
        g.Poll.Sampled -= OnSampled;
        g.Poll.RowsRebuilt -= OnRowsRebuilt;
        Groups.Remove(g);
        if (_plotted.RemoveWhere(k => k.Poll == g.Poll.Id) > 0)
        {
            OnPropertyChanged(nameof(HasSeries));
            PlottedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnRowsRebuilt(object? sender, EventArgs e)
    {
        if (sender is ModbusPollViewModel p && Groups.FirstOrDefault(g => g.Poll == p) is { } g)
        {
            g.Rebuild();
            PlottedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // ---------- what is plotted ----------

    internal bool IsPlotted(SeriesKey key) => _plotted.Contains(key);

    public bool IsOnRightAxis(SeriesKey key) => _right.Contains(key);

    /// <summary>True when any plotted series uses the right axis (the view shows it then).</summary>
    public bool UsesRightAxis => _plotted.Any(_right.Contains);

    /// <summary>Called by a series item when its R toggle changes.</summary>
    internal void SetRightAxis(SeriesKey key, bool on)
    {
        if (on ? _right.Add(key) : _right.Remove(key))
        {
            OnPropertyChanged(nameof(UsesRightAxis));
            PlottedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // ---------- cursors ----------

    /// <summary>When on, clicks on the plot place cursor A, then B, then A again…</summary>
    [ObservableProperty] public partial bool CursorsOn { get; set; }

    /// <summary>Cursor positions in seconds since the first sample.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CursorText), nameof(HasCursor))]
    public partial double? CursorA { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CursorText), nameof(HasCursor))]
    public partial double? CursorB { get; set; }

    private bool _nextIsB;

    public bool HasCursor => CursorA is not null || CursorB is not null;

    public string CursorText
    {
        get
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var parts = new List<string>();
            if (CursorA is { } a) parts.Add($"A {a.ToString("0.###", inv)} s");
            if (CursorB is { } b) parts.Add($"B {b.ToString("0.###", inv)} s");
            if (CursorA is { } a2 && CursorB is { } b2) parts.Add($"Δt {(b2 - a2).ToString("0.###", inv)} s");
            return string.Join("  ·  ", parts);
        }
    }

    /// <summary>One row per plotted series: its value at each cursor and the difference (filled by the view).</summary>
    public ObservableCollection<CursorReadout> Readout { get; } = [];

    /// <summary>A click on the plot at time <paramref name="x"/>: places A, then B, alternately.</summary>
    public void PlaceCursor(double x)
    {
        if (_nextIsB)
            CursorB = x;
        else
            CursorA = x;
        _nextIsB = !_nextIsB;
    }

    [RelayCommand]
    private void ClearCursors()
    {
        CursorA = CursorB = null;
        _nextIsB = false;
        Readout.Clear();
    }

    partial void OnCursorsOnChanged(bool value)
    {
        if (!value)
            ClearCursors();
        else
            Follow = false; // cursors sit at fixed times: stop the window from scrolling away
    }

    /// <summary>Rebuilds <see cref="Readout"/> from each series' history (time, value) pairs.</summary>
    public void UpdateReadout(IEnumerable<(SeriesItemViewModel Item, IReadOnlyList<(double X, double Y)> Points)> series)
    {
        Readout.Clear();
        if (!HasCursor)
            return;
        foreach (var (item, points) in series)
        {
            double? a = CursorA is { } x1 ? ChartData.ValueAt(points, x1) : null;
            double? b = CursorB is { } x2 ? ChartData.ValueAt(points, x2) : null;
            Readout.Add(new CursorReadout(item.Label, item.Brush, Num(a), Num(b), a is { } va && b is { } vb ? Num(vb - va) : ""));
        }
    }

    private static string Num(double? v) =>
        v is { } d ? d.ToString("G7", System.Globalization.CultureInfo.InvariantCulture) : "";

    /// <summary>Called by a series item when its tick box changes.</summary>
    internal void SetPlotted(SeriesKey key, bool on)
    {
        if (on ? _plotted.Add(key) : _plotted.Remove(key))
        {
            OnPropertyChanged(nameof(HasSeries));
            PlottedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Plots every value of <paramref name="poll"/> (the first register of each value; not continuations or strings).</summary>
    public void PlotAll(ModbusPollViewModel poll)
    {
        if (Groups.FirstOrDefault(g => g.Poll == poll) is not { } g)
            return;
        foreach (var item in g.Items)
            item.IsPlotted = !item.Row.IsContinuation && item.Row.Format != DataFormat.String;
        g.IsExpanded = true;
    }

    /// <summary>Ticks one register of a poll (it must be in the poll's current range).</summary>
    public bool Plot(ModbusPollViewModel poll, ushort address)
    {
        var item = Groups.FirstOrDefault(g => g.Poll == poll)?.Items.FirstOrDefault(i => i.Row.Address == address);
        if (item is null)
            return false;
        item.IsPlotted = true;
        return true;
    }

    [RelayCommand]
    private void UnplotAll()
    {
        foreach (var item in Groups.SelectMany(g => g.Items))
            item.IsPlotted = false;
        _plotted.Clear();
        OnPropertyChanged(nameof(HasSeries));
        PlottedChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---------- samples ----------

    // UI thread (raised by the poll after each read); the view drains the queue on its render timer.
    private void OnSampled(object? sender, PollResult r)
    {
        if (sender is ModbusPollViewModel p && _plotted.Any(k => k.Poll == p.Id))
            _pending.Enqueue((p, r));
    }

    /// <summary>Takes the next queued sample: the engineering value of each plotted register it contains.</summary>
    public bool TryDequeue(out DateTime timestamp, out List<SeriesPoint> points)
    {
        points = [];
        if (!_pending.TryDequeue(out var s))
        {
            timestamp = default;
            return false;
        }
        timestamp = s.Result.Timestamp;
        var values = s.Poll.ComputeEngineering(s.Result);
        for (int i = 0; i < values.Length; i++)
        {
            var key = new SeriesKey(s.Poll.Id, (ushort)(s.Result.StartAddress + i));
            if (values[i] is { } v && _plotted.Contains(key))
                points.Add(new SeriesPoint(key, v));
        }
        return true;
    }

    /// <summary>Drops the plotted history (the selection of series stays).</summary>
    [RelayCommand]
    private void Clear()
    {
        _pending.Clear();
        Cleared?.Invoke(this, EventArgs.Empty);
    }

    // ---------- workspace ----------

    public WorkspaceChartSeries[] ToModel() =>
        [.. Groups.SelectMany(g => _plotted.Where(k => k.Poll == g.Poll.Id).OrderBy(k => k.Address)
            .Select(k => new WorkspaceChartSeries(g.Poll.Connection.Name, g.Poll.Name, k.Address, _right.Contains(k))))];

    public void Apply(IEnumerable<WorkspaceChartSeries> series)
    {
        _plotted.Clear();
        _right.Clear();
        foreach (var s in series)
            if (Groups.FirstOrDefault(g => g.Poll.Name == s.Poll && g.Poll.Connection.Name == s.Connection) is { } g)
            {
                _plotted.Add(new SeriesKey(g.Poll.Id, s.Address));
                if (s.RightAxis)
                    _right.Add(new SeriesKey(g.Poll.Id, s.Address));
                g.IsExpanded = true;
            }
        foreach (var g in Groups)
            g.Rebuild();
        OnPropertyChanged(nameof(HasSeries));
        OnPropertyChanged(nameof(UsesRightAxis));
        PlottedChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>A series' values at the cursors.</summary>
public sealed record CursorReadout(string Label, IBrush? Brush, string AtA, string AtB, string Delta);

/// <summary>A poll in the chart's series panel, with a tick box per register of its current range.</summary>
public partial class ChartPollGroup : ViewModelBase
{
    private readonly ChartViewModel _chart;

    public ChartPollGroup(ChartViewModel chart, ModbusPollViewModel poll)
    {
        _chart = chart;
        Poll = poll;
        Rebuild();
    }

    public ModbusPollViewModel Poll { get; }
    public ObservableCollection<SeriesItemViewModel> Items { get; } = [];

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    internal void Rebuild()
    {
        Items.Clear();
        foreach (var row in Poll.Registers)
            Items.Add(new SeriesItemViewModel(_chart, Poll, row));
    }
}

public partial class SeriesItemViewModel : ViewModelBase
{
    private readonly ChartViewModel _chart;

    internal SeriesItemViewModel(ChartViewModel chart, ModbusPollViewModel poll, RegisterItemViewModel row)
    {
        _chart = chart;
        Poll = poll;
        Row = row;
        Key = new SeriesKey(poll.Id, row.Address);
        IsPlotted = chart.IsPlotted(Key);
        OnRightAxis = chart.IsOnRightAxis(Key);
    }

    public ModbusPollViewModel Poll { get; }

    /// <summary>The register row: its DisplayName and IsContinuation are bound in the series list.</summary>
    public RegisterItemViewModel Row { get; }

    public SeriesKey Key { get; }

    /// <summary>Ticked: drawn as a line.</summary>
    [ObservableProperty] public partial bool IsPlotted { get; set; }

    /// <summary>Line colour, set by the view while plotted.</summary>
    [ObservableProperty] public partial IBrush? Brush { get; set; }

    /// <summary>Legend text, e.g. "Meter / Voltage L1".</summary>
    public string Label => $"{Poll.Name} / {Row.DisplayName}";

    /// <summary>Drawn against the right-hand Y axis (for a value on a very different scale).</summary>
    [ObservableProperty] public partial bool OnRightAxis { get; set; }

    partial void OnIsPlottedChanged(bool value) => _chart.SetPlotted(Key, value);
    partial void OnOnRightAxisChanged(bool value) => _chart.SetRightAxis(Key, value);
}
