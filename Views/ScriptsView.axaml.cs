using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Threading;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public partial class ScriptsView : UserControl
{
    private ScriptsViewModel? _vm;

    public ScriptsView() => InitializeComponent();

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
            _vm.Output.CollectionChanged -= OnOutputChanged;
        _vm = DataContext as ScriptsViewModel;
        if (_vm is not null)
            _vm.Output.CollectionChanged += OnOutputChanged;
    }

    /// <summary>Keep the newest output line in view.</summary>
    private void OnOutputChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _vm is { Output.Count: > 0 } vm)
            Dispatcher.UIThread.Post(() => OutputList.ScrollIntoView(vm.Output.Count - 1), DispatcherPriority.Background);
    }
}
