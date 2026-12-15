using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Windows.Media.Imaging;
using GameTracker.Agent.Presentation;

namespace GameTracker.Agent.Window;

/// <summary>
/// The tray and window icons, drawn here rather than shipped as files: the brand mark (a
/// violet tile with a G) and, for the tray, a badge in the state's colour AND shape (a dot,
/// a triangle, a crossed square: StatusText.Badge), so the state reads without colour vision.
/// The tray icon holds 16, 20, 24 and 32 px images, each drawn at its own size (100% to 200%
/// scaling), and Windows picks the one it needs. PNGs in an .ico container, so no GDI icon
/// handle has to be freed by hand.
/// </summary>
internal static class TrayIcons
{
    private static readonly Color Violet = Color.FromArgb(0x8B, 0x5C, 0xF6);
    private static readonly Color Ring = Color.FromArgb(0x08, 0x08, 0x0D);

    public static Color ColorOf(StatusLevel level) => level switch
    {
        StatusLevel.Good => Color.FromArgb(0x34, 0xD3, 0x99),
        StatusLevel.Attention => Color.FromArgb(0xFB, 0xBF, 0x24),
        _ => Color.FromArgb(0xF4, 0x3F, 0x5E),
    };

    public static readonly int[] TraySizes = [16, 20, 24, 32];

    /// <summary>One icon per level, built once, at the size the notification area uses.</summary>
    public static Dictionary<StatusLevel, Icon> TrayIconsByLevel()
    {
        var icons = new Dictionary<StatusLevel, Icon>();
        foreach (var level in Enum.GetValues<StatusLevel>())
        {
            var images = new List<(byte[] Png, int Size)>();
            foreach (var size in TraySizes) images.Add((Png(size, level), size));
            icons[level] = new Icon(new MemoryStream(Ico(images)), System.Windows.Forms.SystemInformation.SmallIconSize);
        }
        return icons;
    }

    public static BitmapImage WindowImage()
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = new MemoryStream(Png(64, null));
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static byte[] Png(int size, StatusLevel? badge)
    {
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            var s = size / 32f;
            using (var tile = RoundedRect(new RectangleF(1 * s, 1 * s, 30 * s, 30 * s), 8 * s))
            using (var violet = new SolidBrush(Violet))
            {
                g.FillPath(violet, tile);
            }
            using (var font = new Font("Segoe UI", 17 * s, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel))
            using (var white = new SolidBrush(Color.White))
            using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString("G", font, white, new RectangleF(0, 0, size, size - 1 * s), format);
            }
            if (badge is { } level) DrawBadge(g, s, level);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    /// <summary>The badge in the bottom-right quarter: a dark outline, then the shape.</summary>
    private static void DrawBadge(Graphics g, float s, StatusLevel level)
    {
        using var ring = new SolidBrush(Ring);
        using var fill = new SolidBrush(ColorOf(level));
        switch (StatusText.Badge(level))
        {
            case BadgeShape.Dot:
                g.FillEllipse(ring, 16 * s, 16 * s, 16 * s, 16 * s);
                g.FillEllipse(fill, 18.5f * s, 18.5f * s, 11 * s, 11 * s);
                break;
            case BadgeShape.Triangle:
            {
                PointF[] outer = [new(24 * s, 14 * s), new(32 * s, 31.5f * s), new(16 * s, 31.5f * s)];
                PointF[] inner = [new(24 * s, 18 * s), new(29.2f * s, 29.5f * s), new(18.8f * s, 29.5f * s)];
                g.FillPolygon(ring, outer);
                g.FillPolygon(fill, inner);
                break;
            }
            default:
            {
                g.FillRectangle(ring, 15 * s, 15 * s, 17 * s, 17 * s);
                g.FillRectangle(fill, 17 * s, 17 * s, 13 * s, 13 * s);
                using var cross = new Pen(Ring, Math.Max(1.5f, 2.4f * s));
                g.DrawLine(cross, 20 * s, 20 * s, 27 * s, 27 * s);
                g.DrawLine(cross, 27 * s, 20 * s, 20 * s, 27 * s);
                break;
            }
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>An .ico holding PNG images (Windows Vista and later read these).</summary>
    private static byte[] Ico(List<(byte[] Png, int Size)> images)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((short)0);                  // reserved
        w.Write((short)1);                  // type: icon
        w.Write((short)images.Count);
        var offset = 6 + 16 * images.Count; // the images follow the header and the entries
        foreach (var (png, size) in images)
        {
            w.Write((byte)size);
            w.Write((byte)size);
            w.Write((byte)0);               // no palette
            w.Write((byte)0);               // reserved
            w.Write((short)1);              // planes
            w.Write((short)32);             // bits per pixel
            w.Write(png.Length);
            w.Write(offset);
            offset += png.Length;
        }
        foreach (var (png, _) in images) w.Write(png);
        w.Flush();
        return ms.ToArray();
    }
}
