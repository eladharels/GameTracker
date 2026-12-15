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
/// shade the window derives from it. The button shades are the web app's own (.btn-primary:
/// the accent itself, 20% toward white on hover) with the web app's dark ink on them, so the
/// two look like one product. Each preset meets the same contrast rules (tested): the ink at
/// least 4.5:1 on every button state, the focus ring at least 3:1 on every surface and on a
/// selected row, and accent-coloured text at least 4.5:1.
/// </summary>
public sealed record AccentPreset(string Name, Rgb Base)
{
    /// <summary>The web app's --accent-soft (13%): a selected row's tint.</summary>
    public const byte SoftAlpha = 0x21;

    /// <summary>A primary button: the accent itself, as on the web.</summary>
    public Rgb Fill => Base;

    /// <summary>The web app's --color-accent-hover (20% toward white).</summary>
    public Rgb FillHover => Base.Mix(Rgb.White, 0.2);

    /// <summary>Pressed: half way to the hover shade, so press reads as a change from both.</summary>
    public Rgb FillPress => Base.Mix(Rgb.White, 0.1);

    /// <summary>The keyboard focus ring: a light tint of the accent, never the accent itself,
    /// so it stays visible on an accent-tinted selected row.</summary>
    public Rgb FocusRing => Base.Mix(Rgb.White, 0.6);

    /// <summary>Accent-coloured TEXT on a dark surface (a "Never backed up" pill). The same
    /// tint as the ring today, but a separate token: one is a boundary (3:1), the other is
    /// words (4.5:1), and they may have to part.</summary>
    public Rgb Text => Base.Mix(Rgb.White, 0.6);

    /// <summary>The selected row's tint, flattened onto <paramref name="surface"/>.</summary>
    public Rgb SelectedRowOn(Rgb surface) => surface.Mix(Base, SoftAlpha / 255.0);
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

/// <summary>The dark theme's surfaces and the colours that carry a contrast rule (the rest
/// are in Colors.Dark.xaml). Theme.cs emits ALL of these, so the tested values are the drawn ones. The window applies these; the tests hold them to WCAG 2.1's 3:1 for
/// the boundaries of controls (1.4.11) on every surface.</summary>
public static class Palette
{
    public static readonly Rgb Surface0 = Rgb.Parse("#08080d");
    public static readonly Rgb Surface1 = Rgb.Parse("#0d0d14");
    public static readonly Rgb Surface2 = Rgb.Parse("#14141d");
    public static readonly Rgb Surface3 = Rgb.Parse("#1c1c27");
    public static readonly Rgb Surface4 = Rgb.Parse("#25252f");

    /// <summary>The surfaces a control is drawn on: the window, cards, and a hovered row.</summary>
    public static readonly IReadOnlyList<Rgb> Surfaces = [Surface0, Surface1, Surface2, Surface3];

    /// <summary>Text-input, check-box and scroll-bar borders and thumbs. The web app's
    /// rgba(255,255,255,.16) gave about 1.6:1; this is over 3:1 on every surface.</summary>
    public static readonly Rgb ControlBorder = Rgb.Parse("#71718a");

    /// <summary>The selected row's border: grey, so it cannot be mistaken for the focus ring.</summary>
    public static readonly Rgb SelectedBorder = Rgb.Parse("#a4a4b8");

    /// <summary>The ink on an accent fill (a primary button, a ticked box): the web app's
    /// .btn-primary colour. Dark, because white on the lighter presets (Amber, Cyan,
    /// Emerald) is under 3:1.</summary>
    public static readonly Rgb AccentInk = Rgb.Parse("#0b0b12");
}
