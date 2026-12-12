using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Gekpull.Views;

/// <summary>A heading and a list of lines (for example import problems), with OK.</summary>
public partial class MessageDialog : Window
{
    public MessageDialog() => InitializeComponent();

    public static Task ShowAsync(Window owner, string title, string heading, IEnumerable<string> lines)
    {
        var d = new MessageDialog { Title = title };
        d.Heading.Text = heading;
        d.Body.Text = string.Join("\n", lines);
        d.Body.IsVisible = d.Body.Text.Length > 0;
        return d.ShowDialog(owner);
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Close();
}
