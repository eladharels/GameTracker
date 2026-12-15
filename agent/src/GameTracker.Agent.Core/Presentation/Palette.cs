using System.Globalization;

namespace GameTracker.Agent.Presentation;

/// <summary>An sRGB colour, with the WCAG contrast arithmetic the palette is checked with.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Parse(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        var h = hex.TrimStart('#');
        if (h.Length != 6) throw new FormatException($"Not a #rrggbb colour: {hex}");
        return new Rgb(
            byte.Parse(h.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(h.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(h.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    public static readonly Rgb White = new(255, 255, 255);
    public static readonly Rgb Black = new(0, 0, 0);

    public string Hex => string.Create(CultureInfo.InvariantCulture, $"#{R:X2}{G:X2}{B:X2}");

    /// <summary>WCAG 2 relative luminance.</summary>
    public double Luminance => 0.2126 * Lin(R) + 0.7152 * Lin(G) + 0.0722 * Lin(B);

    /// <summary>WCAG 2 contrast ratio, 1 to 21.</summary>
    public static double Contrast(Rgb a, Rgb b)
    {
        var (x, y) = (a.Luminance, b.Luminance);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>This colour moved <paramref name="amount"/> (0..1) of the way to <paramref name="other"/>.</summary>
    public Rgb Mix(Rgb other, double amount) => new(
        Lerp(R, other.R, amount), Lerp(G, other.G, amount), Lerp(B, other.B, amount));

    private static byte Lerp(byte a, byte b, double t) => (byte)Math.Round(a + (b - a) * Math.Clamp(t, 0, 1));

    private static double Lin(byte c)
    {
        var s = c / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }
}

/// <summary>
/// One of the web app's six accent presets (frontend/src/App.jsx ACCENT_PRESETS), and every
/// shade the window derives from it. Derived, not hand-picked, so each preset meets the same
/// contrast rules (tested): white text on a button fill at least 4.5:1, and the focus ring at
/// least 3:1 against every surface it is drawn on.
/// </summary>
public sealed record AccentPreset(string Name, Rgb Base)
{
    /// <summary>The web app's --accent-soft (13%): a selected row's tint.</summary>
    public const byte SoftAlpha = 0x21;

    /// <summary>A button fill behind white text: the accent, darkened just until white on it
    /// reaches 4.7:1 (AA's 4.5, with rounding room). Hover and press darken further.</summary>
    public Rgb Fill => DarkenUntil(Base, 4.7);
    public Rgb FillHover => Fill.Mix(Rgb.Black, 0.12);
    public Rgb FillPress => Fill.Mix(Rgb.Black, 0.24);

    /// <summary>The web app's --color-accent-hover (20% toward white).</summary>
    public Rgb Hover => Base.Mix(Rgb.White, 0.2);

    /// <summary>The keyboard focus ring: a light tint of the accent, never the accent itself,
    /// so it stays visible on an accent-tinted selected row.</summary>
    public Rgb FocusRing => Base.Mix(Rgb.White, 0.6);

    private static Rgb DarkenUntil(Rgb c, double ratio)
    {
        for (var i = 0; i < 100 && Rgb.Contrast(c, Rgb.White) < ratio; i++) c = c.Mix(Rgb.Black, 0.03);
        return c;
    }
}

public static class Accents
{
    public static readonly AccentPreset Violet = new("Violet", Rgb.Parse("#8b5cf6"));

    /// <summary>In the web app's order; Violet is the default there too.</summary>
    public static readonly IReadOnlyList<AccentPreset> All =
    [
        Violet,
        new("Blue", Rgb.Parse("#3b82f6")),
        new("Emerald", Rgb.Parse("#10b981")),
        new("Amber", Rgb.Parse("#f59e0b")),
        new("Rose", Rgb.Parse("#f43f5e")),
        new("Cyan", Rgb.Parse("#06b6d4")),
    ];

    /// <summary>The preset by name (any case); the default for null or an unknown name.</summary>
    public static AccentPreset Find(string? name) =>
        All.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)) ?? Violet;
}

/// <summary>The dark theme's colours that carry a contrast rule (the rest are in
/// Colors.Dark.xaml). The window applies these; the tests hold them to WCAG 2.1's 3:1 for
/// the boundaries of controls (1.4.11) on every surface.</summary>
public static class Palette
{
    public static readonly Rgb Surface1 = Rgb.Parse("#0d0d14");
    public static readonly Rgb Surface2 = Rgb.Parse("#14141d");
    public static readonly Rgb Surface3 = Rgb.Parse("#1c1c27");
    public static readonly Rgb Surface4 = Rgb.Parse("#25252f");

    /// <summary>The surfaces a control is drawn on: the window, cards, and a hovered row.</summary>
    public static readonly IReadOnlyList<Rgb> Surfaces = [Rgb.Parse("#08080d"), Surface1, Surface2, Surface3];

    /// <summary>Text-input, check-box and scroll-bar borders and thumbs. The web app's
    /// rgba(255,255,255,.16) gave about 1.6:1; this is over 3:1 on every surface.</summary>
    public static readonly Rgb ControlBorder = Rgb.Parse("#71718a");

    /// <summary>The selected row's border: grey, so it cannot be mistaken for the focus ring.</summary>
    public static readonly Rgb SelectedBorder = Rgb.Parse("#a4a4b8");
}
