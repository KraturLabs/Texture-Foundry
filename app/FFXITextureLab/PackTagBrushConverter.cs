using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace FFXITextureLab;

/// <summary>One fixed, restrained tint per Detail / Color chip so the same chip reads the same in
/// Your Packs, Create Pack and Generated Texture Sets. Parameter "text" returns the ink; otherwise
/// the chip background. Unknown tags fall back to the neutral chip.</summary>
public sealed class PackTagBrushConverter : IValueConverter
{
    // Detail: soft blue, lavender, peach, rose. Color: neutral gray, pale gold. Nothing teal or
    // green, so chips never read as selection or active state.
    private static readonly Dictionary<string, (Brush Fill, Brush Ink)> Tags = new(StringComparer.Ordinal)
    {
        ["2×"] = (Frozen("#DFE9F6"), Frozen("#2C4C6E")),
        ["3×"] = (Frozen("#E9E3F5"), Frozen("#4C3A72")),
        ["4×"] = (Frozen("#F9E3D3"), Frozen("#7A4A22")),
        ["4×D"] = (Frozen("#F5DCE4"), Frozen("#7A3550")),
        ["Std"] = (Frozen("#E9EAE8"), Frozen("#4F5552")),
        ["Enh"] = (Frozen("#F3E6C9"), Frozen("#775A25")),
    };
    private static readonly (Brush Fill, Brush Ink) Neutral = (Frozen("#E9EAE8"), Frozen("#4F5552"));

    private static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var tag = Tags.TryGetValue(value as string ?? string.Empty, out var found) ? found : Neutral;
        return parameter as string == "text" ? tag.Ink : tag.Fill;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
