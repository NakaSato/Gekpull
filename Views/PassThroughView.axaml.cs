using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Gekpull.Services;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public partial class PassThroughView : UserControl
{
    private PassThroughViewModel? _vm;

    public PassThroughView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
            _vm.LinesAdded -= OnLinesAdded;
        _vm = DataContext as PassThroughViewModel;
        if (_vm is not null)
            _vm.LinesAdded += OnLinesAdded;
    }

    private void OnLinesAdded(object? sender, EventArgs e)
    {
        if (_vm is { AutoScroll: true, Lines.Count: > 0 })
            List.ScrollIntoView(_vm.Lines.Count - 1);
    }
}
