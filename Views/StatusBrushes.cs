using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Gekpull.Views;

public static class StatusBrushes
{
    private static readonly IBrush On = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IBrush Off = new SolidColorBrush(Color.Parse("#9CA3AF"));

    public static readonly IValueConverter OnOff = new FuncValueConverter<bool, IBrush>(b => b ? On : Off);
}
