using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace CodexAutoResume;

internal static class DashboardPalette
{
    // Resolve all dynamic brushes at the window, including those in virtualized list items.
    private static readonly (string Key, string Night, string Day)[] Colors =
    [
        ("Page", "0C121F", "F3F7FC"), ("Surface", "141E30", "FFFFFF"),
        ("Inset", "101929", "EFF4F9"), ("Hairline", "253247", "DFE7F0"),
        ("Divider", "222E40", "E6ECF4"), ("Text", "EFF5FF", "192A45"),
        ("Secondary", "B6C6DC", "425977"), ("Muted", "93A7C2", "586F89"),
        ("Accent", "52E0C1", "007864"), ("AccentSoft", "1A3D40", "DDF6EE"),
        ("Blue", "9CAFFF", "5153C6"), ("BlueSoft", "273452", "EEEDFF"),
        ("Warning", "FFC37D", "A75812"), ("WarningSoft", "3C3028", "FFF0D9"),
        ("MutedSoft", "223044", "ECF1F7"), ("Danger", "FF998E", "BC423A"),
        ("Over", "202F46", "EAF1FA"), ("Chosen", "172D3C", "E8F8F4"),
        ("Track", "2C3A50", "E2EAF2"), ("Switch", "40506A", "ABBACB"),
        ("Pill", "63E1C2", "007865"), ("PillText", "052F28", "FFFFFF"),
        ("HeroText", "F5FAFF", "112B47"), ("HeroNote", "BED0E5", "3C536B"),
        ("WindowButton", "E4F0FF", "18304D"), ("WindowHover", "20FFFFFF", "180B243E"),
        ("Shadow", "50030B1A", "25132337"), ("Shade", "96030A16", "66213856"),
        ("Dialog", "182338", "FFFFFF")
    ];

    private static Color Hex(string value) => (Color)System.Windows.Media.ColorConverter.ConvertFromString("#" + value)!;
    private static T Frozen<T>(T obj) where T : Freezable
    {
        obj.Freeze();
        return obj;
    }

    internal static void Apply(ResourceDictionary target, bool day)
    {
        foreach (var (key, night, morning) in Colors)
            target[key] = Frozen(new SolidColorBrush(Hex(day ? morning : night)));
        target["FiveFill"] = Frozen(new LinearGradientBrush(Hex(day ? "007D73" : "28BAAE"),
            Hex(day ? "23BC9B" : "73F4C8"), 0));
        target["WeekFill"] = Frozen(new LinearGradientBrush(Hex(day ? "5C6BDD" : "688CFF"),
            Hex(day ? "9774E7" : "BE9AFF"), 0));
        target["SurfaceFive"] = Frozen(new LinearGradientBrush(Hex(day ? "FAFFFE" : "142737"),
            Hex(day ? "FFFFFF" : "151E2E"), 8));
        target["SurfaceWeek"] = Frozen(new LinearGradientBrush(Hex(day ? "FCFBFF" : "1B243C"),
            Hex(day ? "FFFFFF" : "151E2E"), 8));
    }
}

/// <summary>One drawing per meter. The last illuminated segment is clipped at the exact percentage.</summary>
internal sealed class CapacityMeter : FrameworkElement
{
    private Brush? _track, _fill;
    private double? _remaining;
    internal void Update(double? remaining, Brush track, Brush fill)
    {
        if (_remaining == remaining && _track == track && _fill == fill) return;
        _remaining = remaining;
        _track = track;
        _fill = fill;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_fill == null || _track == null || ActualWidth < 2 || ActualHeight < 1) return;
        int segments = Math.Clamp((int)(ActualWidth / 9), 12, 85);
        double stride = ActualWidth / segments;
        var geometry = new GeometryGroup();
        const double gap = 2.8;
        for (int i = 0; i < segments; i++)
        {
            var bar = new Rect(stride * i, 0, Math.Max(1, stride - gap), ActualHeight);
            geometry.Children.Add(new RectangleGeometry(bar, 1.7, 1.7));
        }
        geometry.Freeze();
        dc.DrawGeometry(_track, null, geometry);
        if (_remaining is not > 0) return;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth * _remaining.Value / 100, ActualHeight)));
        dc.DrawGeometry(_fill, null, geometry);
        dc.Pop();
    }
}
