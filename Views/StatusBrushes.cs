using Avalonia.Data.Converters;
using Avalonia.Media;
using Gekpull.Models;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public static class StatusBrushes
{
    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IBrush Amber = new SolidColorBrush(Color.Parse("#D97706"));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#E5484D"));
    private static readonly IBrush Grey = new SolidColorBrush(Color.Parse("#9CA3AF"));

    public static readonly IValueConverter OnOff = new FuncValueConverter<bool, IBrush>(b => b ? Green : Grey);

    public static readonly IValueConverter HealthBrush = new FuncValueConverter<Health, IBrush>(h => h switch
    {
        Health.Ok => Green,
        Health.Warning => Amber,
        Health.Error => Red,
        _ => Grey,
    });

    public static readonly IValueConverter OutcomeBrush = new FuncValueConverter<ProbeOutcome, IBrush>(o => o switch
    {
        ProbeOutcome.Response => Green,
        ProbeOutcome.Exception => Amber,
        ProbeOutcome.Garbled => Red,
        _ => Grey,
    });
}
