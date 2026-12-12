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
/// Values are plotted after decoding and scaling, using the Poll page's row settings.
/// </summary>
public partial class ChartViewModel : ViewModelBase
{
    private readonly ConcurrentQueue<PollResult> _pending = new();
    private readonly ModbusPollViewModel _poll;

    public ChartViewModel(ModbusPollingService poller, ModbusPollViewModel poll)
    {
        _poll = poll;
        // Background thread: enqueue only.
        poller.DataReceived += (_, r) => _pending.Enqueue(r);
        // UI thread (raised by Start()).
        poller.Started += (_, _) => ResetSeries();
    }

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
            values = _poll.ComputeEngineering(r);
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
        foreach (var row in _poll.Registers)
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
