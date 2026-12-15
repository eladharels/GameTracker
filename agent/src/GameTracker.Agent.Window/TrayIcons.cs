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
/// violet tile with a G) and, for the tray, a dot in the state's colour. Each icon is built
/// from a PNG in an .ico container, so no GDI icon handle has to be freed by hand.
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

    /// <summary>One icon per level, built once.</summary>
    public static Dictionary<StatusLevel, Icon> TrayIconsByLevel()
    {
        var icons = new Dictionary<StatusLevel, Icon>();
        foreach (var level in Enum.GetValues<StatusLevel>())
        {
            icons[level] = new Icon(new MemoryStream(Ico(Png(32, ColorOf(level)), 32)));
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

    private static byte[] Png(int size, Color? dot)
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
            if (dot is { } c)
            {
                using var ring = new SolidBrush(Ring);
                using var fill = new SolidBrush(c);
                g.FillEllipse(ring, 16 * s, 16 * s, 16 * s, 16 * s);
                g.FillEllipse(fill, 18.5f * s, 18.5f * s, 11 * s, 11 * s);
            }
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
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

    /// <summary>A one-image .ico holding a PNG (Windows Vista and later read these).</summary>
    private static byte[] Ico(byte[] png, int size)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((short)0);          // reserved
        w.Write((short)1);          // type: icon
        w.Write((short)1);          // one image
        w.Write((byte)size);
        w.Write((byte)size);
        w.Write((byte)0);           // no palette
        w.Write((byte)0);           // reserved
        w.Write((short)1);          // planes
        w.Write((short)32);         // bits per pixel
        w.Write(png.Length);
        w.Write(6 + 16);            // the image follows the header and the one entry
        w.Write(png);
        w.Flush();
        return ms.ToArray();
    }
}
