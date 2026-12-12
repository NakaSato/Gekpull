using System;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Gekpull.Views;

/// <summary>Confirmation dialog for writing one register or coil (see WriteValueViewModel). Nothing is sent until "Write to device".</summary>
public partial class WriteValueDialog : Window
{
    public WriteValueDialog() => InitializeComponent();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ValueBox.Focus();
        ValueBox.SelectAll();
    }

    protected override void OnClosed(EventArgs e)
    {
        (DataContext as Gekpull.ViewModels.WriteValueViewModel)?.Detach();
        base.OnClosed(e);
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
