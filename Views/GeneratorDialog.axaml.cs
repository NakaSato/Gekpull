using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Gekpull.Simulator;
using Gekpull.ViewModels;
using ScottPlot;
using ScottPlot.Plottables;

namespace Gekpull.Views;

/// <summary>
/// Edits a register's value generator. The chart redraws on every parameter change (value over the duration,
/// with Min/Max lines); Preview plays it in real time with a moving marker. Closes with the new
/// <see cref="GeneratorSettings"/> (OK) or null (Cancel). AvaPlot isn't bindable, so it's driven from here.
/// </summary>
public partial class GeneratorDialog : Window
{
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private GeneratorDialogViewModel? _vm;
    private GeneratorSettings _shown = GeneratorSettings.None;
    private double _span = 1;
    private long _previewStart;
    private VerticalLine? _cursor;
    private Marker? _marker;
    private readonly Random _previewRng = new();
    /// <summary>The curve drawn (a Script preview replays it rather than re-running the script).</summary>
    private double[] _ys = [];

    public GeneratorDialog()
    {
        InitializeComponent();
        Plot.Plot.XLabel("Time (s)");
        Plot.Plot.YLabel("Value");
        _previewTimer.Tick += (_, _) => MoveCursor();
    }

    public GeneratorDialog(GeneratorDialogViewModel vm) : this()
    {
        DataContext = vm;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
            _vm.Changed -= OnChanged;
        _vm = DataContext as GeneratorDialogViewModel;
        if (_vm is not null)
            _vm.Changed += OnChanged;
        Redraw();
    }

    protected override void OnClosed(EventArgs e)
    {
        _previewTimer.Stop();
        if (_vm is not null)
            _vm.Changed -= OnChanged;
        base.OnClosed(e);
    }

    private void OnChanged(object? sender, EventArgs e)
    {
        ErrorText.Text = "";
        Redraw();
    }

    /// <summary>How many seconds the chart shows: one run plus a bit for Stay, two cycles otherwise.</summary>
    private static double SpanOf(GeneratorSettings g) => g.Kind switch
    {
        GeneratorKind.Random or GeneratorKind.Script => 10,
        GeneratorKind.Sine => 2 * g.Duration,
        _ => g.End == EndBehavior.Stay ? 1.25 * g.Duration : 2 * g.Duration,
    };

    private void Redraw()
    {
        if (_vm is null)
            return;
        _shown = _vm.Build();
        var plot = Plot.Plot;
        plot.Clear();
        _cursor = null;
        _marker = null;
        if (!_shown.IsActive)
        {
            StopPreview();
            Plot.Refresh();
            return;
        }

        _span = SpanOf(_shown);
        bool script = _shown.Kind == GeneratorKind.Script;
        int n = _shown.Kind is GeneratorKind.Random or GeneratorKind.Script ? 101 : 600;
        var xs = new double[n];
        var ys = new double[n];
        var rng = new Random(1); // same random curve on every redraw
        // A script runs in a fresh engine, ticking every 0.1 s as the simulator does, with prev carried along
        string compileError = "";
        var gen = script ? ScriptGenerator.TryCreate(_shown.Expression, out compileError) : null;
        if (script && gen is null)
        {
            ErrorText.Text = compileError;
            StopPreview();
            Plot.Refresh();
            return;
        }
        double prev = double.NaN;
        for (int i = 0; i < n; i++)
        {
            xs[i] = _span * i / (n - 1);
            try
            {
                ys[i] = gen is not null ? prev = gen.Evaluate(xs[i], _vm.UnitId, _vm.Address, prev) : _shown.Evaluate(xs[i], rng);
            }
            catch (ScriptGeneratorException ex)
            {
                ErrorText.Text = $"At t = {xs[i]:0.0} s: {ex.Message}";
                StopPreview();
                Plot.Refresh();
                return;
            }
        }
        _ys = ys;

        var accent = new ScottPlot.Color(0x0F, 0x6C, 0xBD); // Fluent blue
        var curve = plot.Add.ScatterLine(xs, ys);
        curve.LineWidth = 2;
        curve.Color = accent;
        if (_shown.Kind is GeneratorKind.Random or GeneratorKind.Script)
        {
            curve.ConnectStyle = ConnectStyle.StepHorizontal;
        }

        var (lo, hi) = script ? (Min(ys), Max(ys)) : _shown.Range;
        AddLimit(plot, hi, $"max {hi:G6}", Alignment.LowerRight);
        AddLimit(plot, lo, $"min {lo:G6}", Alignment.UpperRight);
        if (_shown.Kind is GeneratorKind.Ramp or GeneratorKind.Easing && _shown.End != EndBehavior.Repeat || _shown.Kind == GeneratorKind.Sine)
        {
            var end = plot.Add.VerticalLine(_shown.Duration);
            end.Color = Colors.Gray.WithAlpha(0.6);
            end.LinePattern = LinePattern.Dotted;
            end.LineWidth = 1;
        }

        _cursor = plot.Add.VerticalLine(0);
        _cursor.Color = new ScottPlot.Color(0xE5, 0x48, 0x4D);
        _cursor.LineWidth = 1;
        _marker = plot.Add.Marker(0, ys[0]);
        _marker.Color = new ScottPlot.Color(0xE5, 0x48, 0x4D);
        _marker.MarkerSize = 10;
        _cursor.IsVisible = _marker.IsVisible = _previewTimer.IsEnabled;

        plot.Axes.SetLimitsX(0, _span);
        double pad = Math.Max((hi - lo) * 0.15, 1e-9);
        double yMin = Math.Min(lo, Min(ys)), yMax = Math.Max(hi, Max(ys));
        if (yMax - yMin < 1e-12) { yMin -= 1; yMax += 1; }
        plot.Axes.SetLimitsY(yMin - pad, yMax + pad);
        Plot.Refresh();
    }

    private void AddLimit(Plot plot, double y, string text, Alignment alignment)
    {
        var line = plot.Add.HorizontalLine(y);
        line.Color = Colors.Gray;
        line.LinePattern = LinePattern.Dashed;
        line.LineWidth = 1;
        var label = plot.Add.Text(text, _span, y);
        label.LabelAlignment = alignment;
        label.LabelFontColor = Colors.Gray;
        label.LabelFontSize = 11;
        label.LabelOffsetX = -4;
    }

    private static double Min(double[] a) { double m = double.PositiveInfinity; foreach (var v in a) m = Math.Min(m, v); return m; }
    private static double Max(double[] a) { double m = double.NegativeInfinity; foreach (var v in a) m = Math.Max(m, v); return m; }

    private void OnPreview(object? sender, RoutedEventArgs e)
    {
        if (_previewTimer.IsEnabled)
        {
            StopPreview();
            return;
        }
        _previewStart = Stopwatch.GetTimestamp();
        _previewTimer.Start();
        PreviewButton.Content = "■ Stop";
        if (_cursor is not null && _marker is not null)
            _cursor.IsVisible = _marker.IsVisible = true;
        MoveCursor();
    }

    private void StopPreview()
    {
        _previewTimer.Stop();
        PreviewButton.Content = "▶ Preview";
        if (_cursor is not null && _marker is not null)
        {
            _cursor.IsVisible = _marker.IsVisible = false;
            Plot.Refresh();
        }
    }

    private void MoveCursor()
    {
        if (_cursor is null || _marker is null)
            return;
        double t = Stopwatch.GetElapsedTime(_previewStart).TotalSeconds % _span;
        _cursor.X = t;
        double y = _shown.Kind == GeneratorKind.Script && _ys.Length > 1
            ? _ys[Math.Clamp((int)Math.Round(t / _span * (_ys.Length - 1)), 0, _ys.Length - 1)]
            : _shown.Evaluate(t, _previewRng);
        _marker.Location = new Coordinates(t, y);
        Plot.Refresh();
    }

    private void OnOk(object? sender, RoutedEventArgs e)
    {
        if (_vm is null)
            return;
        if (_vm.TryBuild(out var error) is { } settings)
            Close(settings);
        else
            ErrorText.Text = error;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
