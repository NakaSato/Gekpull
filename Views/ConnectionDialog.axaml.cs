using Avalonia.Controls;
using Avalonia.Interactivity;
using Gekpull.ViewModels;

namespace Gekpull.Views;

/// <summary>Edits a connection's settings in place (fields are bound directly; locked while connected).</summary>
public partial class ConnectionDialog : Window
{
    public ConnectionDialog() => InitializeComponent();

    private void OnConnect(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ConnectionViewModel conn)
            conn.ConnectCommand.Execute(null);
        Close();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
