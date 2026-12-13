using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Gekpull.ViewModels;

namespace Gekpull.Views;

/// <summary>
/// Builds the view for a document tab and keeps it, so switching tabs doesn't recreate it
/// (the chart's history, scroll positions and selections survive). One view per document view model.
/// </summary>
public sealed class DocumentViewCache : IDataTemplate
{
    private readonly ConditionalWeakTable<object, Control> _views = new();

    public bool Match(object? data) => data is IDocument;

    public Control? Build(object? param)
    {
        if (param is null)
            return null;
        if (_views.TryGetValue(param, out var cached))
            return cached;

        Control view = param switch
        {
            ModbusPollViewModel => new ModbusPollView(),
            ChartViewModel => new ChartView(),
            TrafficViewModel => new TrafficView(),
            SimulatorViewModel => new SimulatorView(),
            ScannerViewModel => new ScannerView(),
            ScriptsViewModel => new ScriptsView(),
            ConverterViewModel => new ConverterView(),
            DeviceFunctionsViewModel => new DeviceFunctionsView(),
            BusMonitorViewModel => new BusMonitorView(),
            PassThroughViewModel => new PassThroughView(),
            SerialPassThroughViewModel => new SerialPassThroughView(),
            _ => new TextBlock { Text = param.GetType().Name },
        };
        view.DataContext = param;
        _views.Add(param, view);
        return view;
    }
}
