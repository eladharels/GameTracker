using System;
using System.Windows;
using System.Windows.Media;
using GameTracker.Agent.Presentation;

namespace GameTracker.Agent.Window;

/// <summary>
/// The application's three resource dictionaries, always in this order: the colours (dark, or
/// the system's high-contrast ones), the accent (dark only; the surfaces, the accent's shades and
/// the contrast-checked border colours come from Core's <see cref="Accents"/> and <see cref="Palette"/>), then the
/// control templates. Colours are DynamicResources everywhere, so replacing the first two
/// re-colours the open window: when the owner picks an accent, and when Windows turns high
/// contrast on or off or changes its colours.
/// </summary>
internal static class Theme
{
    private const int ColorsIndex = 0, AccentIndex = 1;

    public static void Load(Application app, string? accent)
    {
        var d = app.Resources.MergedDictionaries;
        d.Clear();
        d.Add(Colors());
        d.Add(Accent(accent));
        d.Add(new ResourceDictionary { Source = new Uri("Themes/Controls.xaml", UriKind.Relative) });
    }

    /// <summary>Re-reads the system's high-contrast state and colours. The high-contrast
    /// dictionary takes SNAPSHOTS of the system colours when it loads, so it is loaded again.</summary>
    public static void Reload(Application app, string? accent)
    {
        var d = app.Resources.MergedDictionaries;
        if (d.Count < 3)
        {
            Load(app, accent);
            return;
        }
        d[ColorsIndex] = Colors();
        d[AccentIndex] = Accent(accent);
    }

    public static void ApplyAccent(Application app, string? accent)
    {
        var d = app.Resources.MergedDictionaries;
        if (d.Count < 3) Load(app, accent);
        else d[AccentIndex] = Accent(accent);
    }

    private static ResourceDictionary Colors() => new()
    {
        Source = new Uri(SystemParameters.HighContrast ? "Themes/Colors.HighContrast.xaml" : "Themes/Colors.Dark.xaml", UriKind.Relative),
    };

    private static ResourceDictionary Accent(string? name)
    {
        var r = new ResourceDictionary();
        // High contrast: every one of these keys comes from the system's colours instead.
        if (SystemParameters.HighContrast) return r;
        var a = Accents.Find(name);
        r["Surface0"] = Brush(Palette.Surface0);
        r["Surface1"] = Brush(Palette.Surface1);
        r["Surface2"] = Brush(Palette.Surface2);
        r["Surface3"] = Brush(Palette.Surface3);
        r["Surface4"] = Brush(Palette.Surface4);
        r["Accent"] = Brush(a.Base);
        r["AccentSoft"] = Brush(a.Base, AccentPreset.SoftAlpha);
        r["AccentText"] = Brush(a.Text);
        r["AccentContrast"] = Brush(Palette.AccentInk);
        r["AccentFill"] = Brush(a.Fill);
        r["AccentFillHover"] = Brush(a.FillHover);
        r["AccentFillPress"] = Brush(a.FillPress);
        r["FocusRing"] = Brush(a.FocusRing);
        r["ControlBorder"] = Brush(Palette.ControlBorder);
        r["SelectedBorder"] = Brush(Palette.SelectedBorder);
        r["DisabledAccentForeground"] = Brush(Palette.AccentInk);
        // Dark theme: a disabled primary button keeps its fill and fades (DisabledOpacity).
        r["DisabledAccentFill"] = Brush(a.Fill);
        r["DisabledAccentBorder"] = Brush(a.Fill);
        return r;
    }

    public static SolidColorBrush Brush(Rgb c, byte alpha = 255)
    {
        var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        b.Freeze();
        return b;
    }
}
