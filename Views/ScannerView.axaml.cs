using Avalonia.Controls;
using Avalonia.Input;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public partial class ScannerView : UserControl
{
    public ScannerView() => InitializeComponent();

    /// <summary>Double-click a found device: add a poll for it.</summary>
    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is ScannerViewModel vm && vm.AddPollCommand.CanExecute(null))
            vm.AddPollCommand.Execute(null);
    }
}
