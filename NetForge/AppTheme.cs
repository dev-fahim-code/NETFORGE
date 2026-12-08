using System.Windows;
using System.Windows.Media;

namespace NETFORGE;

/// <summary>
/// Dark and light colour palettes. Every colour in the app is a named brush (Bg, Panel, Accent...).
/// Apply() swaps the brushes, and because the XAML uses {DynamicResource ...} the whole window repaints at once.
/// </summary>
public static class AppTheme
{
    public static bool IsDark { get; private set; } = true;

    //                      key            dark       light
    private static readonly (string Key, string Dark, string Light)[] Palette =
    {
        ("Bg",          "#0B0E14", "#F1F3F9"),   // window background
        ("Sidebar",     "#10141D", "#FFFFFF"),
        ("Panel",       "#151A26", "#FFFFFF"),   // cards
        ("Panel2",      "#1C2232", "#F4F6FC"),
        ("Border",      "#252C3F", "#E2E6F0"),
        ("Input",       "#0F131C", "#F6F7FC"),   // text boxes, graph and map background
        ("Hover",       "#1A2130", "#EEF0FA"),
        ("Selected",    "#1F2750", "#E5E8FF"),   // selected sidebar item
        ("Accent",      "#7B8CFF", "#4F5CF0"),
        ("TextMain",    "#EDF0F7", "#151A2B"),
        ("TextMuted",   "#98A2B8", "#5E6880"),
        ("TextFaint",   "#667089", "#8A93A8"),
        ("Good",        "#3DD68C", "#14A06A"),
        ("Warn",        "#F5B94A", "#C98400"),
        ("Bad",         "#F0616D", "#D6404B"),
        ("GoodSoft",    "#153227", "#DDF5EA"),
        ("BadSoft",     "#3A1A20", "#FBE3E5"),
        ("WarnSoft",    "#3A2D12", "#FFF1D6"),
        ("BtnNeutral",  "#232B3F", "#E4E8F3"),
        ("BtnPrimary",  "#5B6CFF", "#4F5CF0"),
        ("BtnGreen",    "#1F9D6B", "#1B9A68"),
        ("BtnOrange",   "#C77B2B", "#C9741F"),
        ("BtnDanger",   "#C2414B", "#CC3A44"),
        ("ScrollThumb", "#323B52", "#C5CCDC"),
    };

    public static void Apply(bool dark)
    {
        IsDark = dark;
        var res = Application.Current.Resources;
        foreach (var p in Palette)
            res[p.Key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? p.Dark : p.Light));
    }

    /// <summary>The current brush for a palette key (used by code that draws things itself).</summary>
    public static SolidColorBrush Brush(string key) =>
        Application.Current?.TryFindResource(key) as SolidColorBrush ?? new SolidColorBrush(Colors.Gray);
}
