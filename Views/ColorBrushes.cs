using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Gekpull.Views;

/// <summary>Colours stored as text ("#RRGGBB" / "#AARRGGBB") to brushes. Null or invalid text leaves the property unset (theme default).</summary>
public static class ColorBrushes
{
    public static readonly IValueConverter FromHex = new FuncValueConverter<string?, object?>(s =>
        !string.IsNullOrWhiteSpace(s) && Color.TryParse(s.Trim(), out var c) ? new SolidColorBrush(c) : AvaloniaProperty.UnsetValue);

    /// <summary>Swatch fill for the colour pickers: the colour, or transparent for "none".</summary>
    public static readonly IValueConverter Swatch = new FuncValueConverter<string?, IBrush>(s =>
        !string.IsNullOrWhiteSpace(s) && Color.TryParse(s.Trim(), out var c) ? new SolidColorBrush(c) : Brushes.Transparent);
}
