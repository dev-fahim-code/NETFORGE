using System.Windows;
using System.Windows.Media;

namespace NETFORGE;

/// <summary>
/// The fonts embedded in the exe (Fonts\*.ttf, see Fonts\README.txt). If a font is missing,
/// NETFORGE quietly falls back to fonts that ship with Windows, so the build and the app never break.
///   Ui   = Inter           -> else Segoe UI Variable / Segoe UI
///   Mono = JetBrains Mono  -> else Cascadia Mono / Consolas
/// </summary>
public static class AppFonts
{
    public static FontFamily Ui { get; } = Load("Inter", "Segoe UI Variable Text, Segoe UI");
    public static FontFamily Mono { get; } = Load("JetBrains Mono", "Cascadia Mono, Consolas");

    private static FontFamily Load(string name, string fallback)
    {
        try
        {
            var family = new FontFamily(new Uri("pack://application:,,,/"), "./Fonts/#" + name);
            foreach (var face in family.GetTypefaces())
            {
                if (face.TryGetGlyphTypeface(out var glyphs) &&
                    glyphs.FamilyNames.Values.Any(n => n.Contains(name, StringComparison.OrdinalIgnoreCase)))
                    return family;
            }
        }
        catch (Exception ex) { AppLog.Error("Embedded font '" + name + "' not loaded: " + ex.Message); }
        AppLog.Info("Embedded font '" + name + "' not found, using " + fallback);
        return new FontFamily(fallback);
    }
}
