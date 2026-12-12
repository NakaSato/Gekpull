using System;
using Avalonia.Controls;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public partial class TrafficView : UserControl
{
    private TrafficViewModel? _vm;

    public TrafficView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
            _vm.LinesAppended -= OnLinesAppended;
        _vm = DataContext as TrafficViewModel;
        if (_vm is not null)
            _vm.LinesAppended += OnLinesAppended;
    }

    private void OnLinesAppended(object? sender, EventArgs e)
    {
        if (_vm is { AutoScroll: true, Lines.Count: > 0 })
            List.ScrollIntoView(_vm.Lines.Count - 1);
    }
}
