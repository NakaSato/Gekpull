using System;
using System.Collections.Generic;
using System.Linq;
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
    /// <summary>One line per plotted register (poll + address).</summary>
    private readonly Dictionary<SeriesKey, DataLogger> _loggers = [];
    /// <summary>Colour of each series ever plotted, so a line keeps its colour when others come and go.</summary>
    private readonly Dictionary<SeriesKey, ScottPlot.Color> _colors = [];
    private readonly ScottPlot.IPalette _palette = new ScottPlot.Palettes.Category20();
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
        {
            _vm.PlottedChanged -= OnPlottedChanged;
            _vm.Cleared -= OnCleared;
        }
        _vm = DataContext as ChartViewModel;
        if (_vm is not null)
        {
            _vm.PlottedChanged += OnPlottedChanged;
            _vm.Cleared += OnCleared;
        }
        OnCleared(null, EventArgs.Empty);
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

    /// <summary>Empties every line: removes them all and adds back the plotted ones.</summary>
    private void OnCleared(object? sender, EventArgs e)
    {
        Plot.Plot.Clear();
        // The Series panel is the legend; ScottPlot's own would be crowded
        Plot.Plot.HideLegend();
        _loggers.Clear();
        _t0 = null;
        OnPlottedChanged(null, EventArgs.Empty);
    }

    /// <summary>Adds a line for each newly ticked register and removes the lines of unticked ones.</summary>
    private void OnPlottedChanged(object? sender, EventArgs e)
    {
        if (_vm is null)
            return;
        var plotted = _vm.PlottedSeries;
        var keys = new HashSet<SeriesKey>();
        foreach (var item in plotted)
        {
            keys.Add(item.Key);
            if (!_colors.TryGetValue(item.Key, out var color))
                _colors[item.Key] = color = _palette.GetColor(_colors.Count);
            if (!_loggers.ContainsKey(item.Key))
            {
                var logger = Plot.Plot.Add.DataLogger();
                logger.Color = color;
                logger.LineWidth = 2;
                logger.LegendText = item.Label;
                logger.ManageAxisLimits = false; // axes are handled in Render() across all series together
                _loggers[item.Key] = logger;
            }
            item.Brush = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
        }
        foreach (var g in _vm.Groups)
            foreach (var item in g.Items)
                if (!item.IsPlotted)
                    item.Brush = null;
        foreach (var key in _loggers.Keys.Where(k => !keys.Contains(k)).ToList())
        {
            Plot.Plot.Remove(_loggers[key]);
            _loggers.Remove(key);
        }
        if (_vm.Follow)
            FitY(Plot.Plot.Axes.GetLimits().Left);
        Plot.Refresh();
    }

    private void Render()
    {
        if (_vm is null)
            return;

        bool added = false;
        double lastX = 0;
        while (_vm.TryDequeue(out var timestamp, out var points))
        {
            _t0 ??= timestamp;
            lastX = Math.Max(lastX, (timestamp - _t0.Value).TotalSeconds);
            foreach (var p in points)
                if (double.IsFinite(p.Value) && _loggers.TryGetValue(p.Key, out var logger))
                    logger.Add((timestamp - _t0.Value).TotalSeconds, p.Value);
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
