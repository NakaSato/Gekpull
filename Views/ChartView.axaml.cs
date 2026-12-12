using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Gekpull.ViewModels;
using ScottPlot.Plottables;

namespace Gekpull.Views;

/// <summary>
/// AvaPlot is a control rather than a bindable property, so the plot is driven from here.
/// A DispatcherTimer takes queued samples off the ChartViewModel queue and redraws at most
/// every 50 ms, however fast polling runs.
/// </summary>
public partial class ChartView : UserControl
{
    private readonly DispatcherTimer _renderTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    /// <summary>Plottable per series index (index i = register StartAddress + i).</summary>
    private readonly Dictionary<int, DataLogger> _loggers = [];
    private readonly ScottPlot.IPalette _palette = new ScottPlot.Palettes.Category10();
    private ChartViewModel? _vm;
    private DateTime? _t0;

    public ChartView()
    {
        InitializeComponent();
        Plot.Plot.XLabel("Time (s)");
        Plot.Plot.YLabel("Value");
        _renderTimer.Tick += (_, _) => Render();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
            _vm.SeriesReset -= OnSeriesReset;
        _vm = DataContext as ChartViewModel;
        if (_vm is not null)
            _vm.SeriesReset += OnSeriesReset;
        OnSeriesReset(null, EventArgs.Empty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _renderTimer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _renderTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnSeriesReset(object? sender, EventArgs e)
    {
        Plot.Plot.Clear();
        // The Series panel is the legend (it hides the 2nd-4th words of 32/64-bit values); ScottPlot's own would list them all.
        Plot.Plot.HideLegend();
        _loggers.Clear();
        _t0 = null;

        if (_vm is not null)
        {
            for (int i = 0; i < _vm.Series.Count; i++)
            {
                var item = _vm.Series[i];
                var color = _palette.GetColor(i);
                var logger = Plot.Plot.Add.DataLogger();
                logger.Color = color;
                logger.LineWidth = 2;
                logger.LegendText = item.Row.DisplayName;
                logger.ManageAxisLimits = false; // axes are handled in Render() across all series together
                _loggers[i] = logger;

                item.Brush = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
                item.PropertyChanged += OnSeriesItemChanged;
            }
        }
        Plot.Refresh();
    }

    private void OnSeriesItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SeriesItemViewModel.IsVisible)
            && sender is SeriesItemViewModel item
            && _vm is not null
            && _loggers.TryGetValue(_vm.Series.IndexOf(item), out var logger))
        {
            logger.IsVisible = item.IsVisible;
            if (_vm.Follow)
                FitY(Plot.Plot.Axes.GetLimits().Left);
            Plot.Refresh();
        }
    }

    private void Render()
    {
        if (_vm is null)
            return;

        bool added = false;
        double lastX = 0;
        while (_vm.TryDequeue(out var timestamp, out var values))
        {
            _t0 ??= timestamp;
            lastX = (timestamp - _t0.Value).TotalSeconds;
            for (int i = 0; i < values.Length; i++)
                if (values[i] is { } v && double.IsFinite(v) && _loggers.TryGetValue(i, out var logger))
                    logger.Add(lastX, v);
            added = true;
        }

        if (!added)
            return;

        if (_vm.Follow)
        {
            double w = _vm.WindowSeconds;
            double x0 = Math.Max(0, lastX - w);
            Plot.Plot.Axes.SetLimitsX(x0, Math.Max(w, lastX));
            FitY(x0);
        }
        Plot.Refresh();
    }

    /// <summary>
    /// Fits Y to the visible series inside the time window. (ScottPlot's AutoScaleY also counts hidden series,
    /// so hiding a large value like an energy counter wouldn't zoom in on the rest.)
    /// </summary>
    private void FitY(double fromX)
    {
        double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
        foreach (var logger in _loggers.Values)
        {
            if (!logger.IsVisible)
                continue;
            foreach (var c in logger.Data.Coordinates)
                if (c.X >= fromX)
                {
                    lo = Math.Min(lo, c.Y);
                    hi = Math.Max(hi, c.Y);
                }
        }
        if (!double.IsFinite(lo))
            return;
        double pad = hi > lo ? (hi - lo) * 0.08 : Math.Max(Math.Abs(hi) * 0.05, 1);
        Plot.Plot.Axes.SetLimitsY(lo - pad, hi + pad);
    }

    private void OnFitAll(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _vm.Follow = false;
        Plot.Plot.Axes.AutoScale();
        Plot.Refresh();
    }
}
