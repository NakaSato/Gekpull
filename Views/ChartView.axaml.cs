using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Gekpull.Services;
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
    private VerticalLine? _cursorA, _cursorB;
    private Point? _pressedAt;

    public ChartView()
    {
        InitializeComponent();
        Plot.Plot.XLabel("Time (s)");
        Plot.Plot.YLabel("Value");
        _renderTimer.Tick += (_, _) => Render();
        // A click (not a drag, which pans) places a cursor when cursors are on. handledEventsToo: AvaPlot handles the pointer.
        Plot.AddHandler(PointerPressedEvent, (_, e) => _pressedAt = e.GetPosition(Plot), RoutingStrategies.Tunnel, true);
        Plot.AddHandler(PointerReleasedEvent, OnPlotReleased, RoutingStrategies.Tunnel, true);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.PlottedChanged -= OnPlottedChanged;
            _vm.Cleared -= OnCleared;
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }
        _vm = DataContext as ChartViewModel;
        if (_vm is not null)
        {
            _vm.PlottedChanged += OnPlottedChanged;
            _vm.Cleared += OnCleared;
            _vm.PropertyChanged += OnVmPropertyChanged;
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
        _cursorA = _cursorB = null;
        _t0 = null;
        _vm?.ClearCursorsCommand.Execute(null);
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
            if (!_loggers.TryGetValue(item.Key, out var logger))
            {
                logger = Plot.Plot.Add.DataLogger();
                logger.Color = color;
                logger.LineWidth = 2;
                logger.LegendText = item.Label;
                logger.ManageAxisLimits = false; // axes are handled in Render() across all series together
                _loggers[item.Key] = logger;
            }
            logger.Axes.YAxis = item.OnRightAxis ? Plot.Plot.Axes.Right : Plot.Plot.Axes.Left;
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
        Plot.Plot.Axes.Right.Label.Text = _vm.UsesRightAxis ? "Value (R)" : "";
        if (_vm.Follow)
            FitY(Plot.Plot.Axes.GetLimits().Left);
        UpdateCursors();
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
        FitY(fromX, Plot.Plot.Axes.Left);
        FitY(fromX, Plot.Plot.Axes.Right);
    }

    private void FitY(double fromX, ScottPlot.IYAxis axis)
    {
        double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
        foreach (var logger in _loggers.Values.Where(l => l.Axes.YAxis == axis))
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
        Plot.Plot.Axes.SetLimitsY(lo - pad, hi + pad, axis);
    }

    private void OnFitAll(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _vm.Follow = false;
        Plot.Plot.Axes.AutoScale();
        Plot.Refresh();
    }

    // ---------- cursors ----------

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChartViewModel.CursorA) or nameof(ChartViewModel.CursorB))
        {
            UpdateCursors();
            Plot.Refresh();
        }
    }

    private void OnPlotReleased(object? sender, PointerReleasedEventArgs e)
    {
        var at = e.GetPosition(Plot);
        if (_vm is not { CursorsOn: true } || e.InitialPressMouseButton != MouseButton.Left
            || _pressedAt is not { } p || Math.Abs(p.X - at.X) > 4 || Math.Abs(p.Y - at.Y) > 4)
            return;
        float scale = Plot.DisplayScale;
        var c = Plot.Plot.GetCoordinates(new ScottPlot.Pixel((float)at.X * scale, (float)at.Y * scale));
        _vm.PlaceCursor(Math.Max(0, c.X));
    }

    /// <summary>Moves (or adds/removes) the two cursor lines and refreshes the readout.</summary>
    private void UpdateCursors()
    {
        if (_vm is null)
            return;
        _cursorA = PlaceLine(_cursorA, _vm.CursorA, "A");
        _cursorB = PlaceLine(_cursorB, _vm.CursorB, "B");
        var items = _vm.PlottedSeries;
        _vm.UpdateReadout(items.Where(i => _loggers.ContainsKey(i.Key)).Select(i => (i, History(_loggers[i.Key]))));
    }

    private VerticalLine? PlaceLine(VerticalLine? line, double? x, string label)
    {
        if (x is null)
        {
            if (line is not null)
                Plot.Plot.Remove(line);
            return null;
        }
        if (line is null)
        {
            line = Plot.Plot.Add.VerticalLine(x.Value);
            line.LineWidth = 1.5f;
            line.LinePattern = ScottPlot.LinePattern.Dashed;
            line.Color = ScottPlot.Colors.DimGray;
            line.LabelText = label;
            line.LabelFontColor = ScottPlot.Colors.White;
            line.LabelBackgroundColor = ScottPlot.Colors.DimGray;
        }
        line.X = x.Value;
        return line;
    }

    private static IReadOnlyList<(double X, double Y)> History(DataLogger logger) =>
        [.. logger.Data.Coordinates.Select(c => (c.X, c.Y))];

    // ---------- export ----------

    private async void OnExportPng(object? sender, RoutedEventArgs e)
    {
        if (await PickAsync("Export chart image", "png", "PNG image") is not { } path)
            return;
        int w = Math.Max(400, (int)Plot.Bounds.Width), h = Math.Max(300, (int)Plot.Bounds.Height);
        Plot.Plot.ShowLegend(); // the series panel isn't in the image, so the picture carries its own legend
        try
        {
            Plot.Plot.SavePng(path, w, h);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            await ShowError(path, ex);
        }
        finally
        {
            Plot.Plot.HideLegend();
            Plot.Refresh();
        }
    }

    private async void OnExportCsv(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || await PickAsync("Export chart data", "csv", "CSV") is not { } path)
            return;
        var series = _vm.PlottedSeries.Where(i => _loggers.ContainsKey(i.Key))
            .Select(i => (i.Label, History(_loggers[i.Key]))).ToList();
        try
        {
            await System.IO.File.WriteAllTextAsync(path, ChartData.ToCsv((_t0 ?? DateTime.Now).ToLocalTime(), series));
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            await ShowError(path, ex);
        }
    }

    private async System.Threading.Tasks.Task<string?> PickAsync(string title, string ext, string kind)
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return null;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = $"graph-{DateTime.Now:yyyyMMdd-HHmmss}.{ext}",
            DefaultExtension = ext,
            FileTypeChoices = [new FilePickerFileType(kind) { Patterns = [$"*.{ext}"] }],
        });
        return file?.TryGetLocalPath();
    }

    private async System.Threading.Tasks.Task ShowError(string path, Exception ex)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
            await MessageDialog.ShowAsync(owner, "Export", $"Can't write {System.IO.Path.GetFileName(path)}: {ex.Message}", []);
    }
}
