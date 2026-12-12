using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>
/// Real-time chart page. Samples are queued from the polling thread without touching the UI;
/// ChartView takes them off the queue on its own render timer (about 20 fps), so the
/// redraw rate doesn't depend on the poll rate.
/// Plots one poll at a time (<see cref="Source"/>, chosen from <see cref="AllPolls"/>); values are plotted
/// after decoding and scaling, using that poll's row settings.
/// </summary>
public partial class ChartViewModel : ViewModelBase, IDocument
{
    private readonly ConcurrentQueue<PollResult> _pending = new();

    public ChartViewModel(ObservableCollection<ModbusPollViewModel> allPolls)
    {
        AllPolls = allPolls;
    }

    public string DocTitle => "Graph";

    /// <summary>Every poll of every connection (maintained by MainViewModel).</summary>
    public ObservableCollection<ModbusPollViewModel> AllPolls { get; }

    /// <summary>The poll being plotted.</summary>
    [ObservableProperty] public partial ModbusPollViewModel? Source { get; set; }

    partial void OnSourceChanged(ModbusPollViewModel? oldValue, ModbusPollViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.Sampled -= OnSampled;
            oldValue.RowsRebuilt -= OnRowsRebuilt;
        }
        if (newValue is not null)
        {
            newValue.Sampled += OnSampled;
            newValue.RowsRebuilt += OnRowsRebuilt;
        }
        ResetSeries();
    }

    // UI thread (raised by the poll after each read); the view drains the queue on its render timer.
    private void OnSampled(object? sender, PollResult r) => _pending.Enqueue(r);
    private void OnRowsRebuilt(object? sender, EventArgs e) => ResetSeries();

    /// <summary>Raised on the UI thread when the series list was rebuilt; the view recreates its plottables.</summary>
    public event EventHandler? SeriesReset;

    public ObservableCollection<SeriesItemViewModel> Series { get; } = [];
    public double[] WindowOptions { get; } = [10, 30, 60, 300];

    /// <summary>Width of the sliding time window, in seconds.</summary>
    [ObservableProperty] public partial double WindowSeconds { get; set; } = 30;

    /// <summary>When on, the X axis follows the newest data and Y fits automatically. Turn off to pan/zoom freely.</summary>
    [ObservableProperty] public partial bool Follow { get; set; } = true;

    /// <summary>Takes the next queued sample, decoded to engineering values (index-aligned with Series).</summary>
    public bool TryDequeue(out DateTime timestamp, out double?[] values)
    {
        if (_pending.TryDequeue(out var r))
        {
            timestamp = r.Timestamp;
            values = Source?.ComputeEngineering(r) ?? [];
            return true;
        }
        timestamp = default;
        values = [];
        return false;
    }

    [RelayCommand]
    private void Clear() => ResetSeries();

    private void ResetSeries()
    {
        _pending.Clear();
        Series.Clear();
        if (Source is not null)
            foreach (var row in Source.Registers)
                Series.Add(new SeriesItemViewModel(row));
        SeriesReset?.Invoke(this, EventArgs.Empty);
    }
}

public partial class SeriesItemViewModel(RegisterItemViewModel row) : ViewModelBase
{
    /// <summary>The register row: its DisplayName and IsContinuation are bound in the series list.</summary>
    public RegisterItemViewModel Row { get; } = row;

    [ObservableProperty] public partial bool IsVisible { get; set; } = true;

    /// <summary>Line colour, assigned by the view from the plot palette.</summary>
    [ObservableProperty] public partial IBrush? Brush { get; set; }
}
