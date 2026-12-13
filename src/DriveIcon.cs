using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace DiD;

/// <summary>
/// Draws the tray icon: the drive in use (e.g. "Q:\") in white on a blue rounded square.
/// Same design as tools\make-icon.ps1, which draws the fixed P:\ icon for the exe and the installer.
/// Keep the two in step.
/// While programs read the drive, the busy frames fill the whole square with neon "v" chevrons that move downward,
/// phone to PC, with the letters in near-black. Filling the whole square keeps the busy icon easy to notice on a dark
/// taskbar, where a dark square with coloured letters is not.
/// </summary>
internal static class DriveIcon
{
    private static readonly Color Background = Color.FromArgb(255, 0, 95, 184);
    private static readonly Color BusyLetters = Color.FromArgb(255, 12, 12, 14);
    private const float MaxTextHeight = 0.6f;

    /// <summary>
    /// Neon chevrons, top to bottom, alternating light and dark so every edge between two of them is a strong brightness
    /// step and each "v" stays sharp at 16 px (in rainbow order yellow, green and cyan sit next to each other at almost the
    /// same brightness, and their edges blur). Each is bright enough for the near-black letters to read on it: the lowest
    /// contrast is violet's, about 4.4 to 1. A deep blue would fall below 3 to 1, so there is none.
    /// </summary>
    private static readonly Color[] Stripes =
    {
        Color.FromArgb(255, 242, 0),   // yellow
        Color.FromArgb(255, 43, 214),  // hot pink
        Color.FromArgb(57, 255, 20),   // green
        Color.FromArgb(176, 38, 255),  // violet
        Color.FromArgb(0, 240, 255),   // cyan
        Color.FromArgb(255, 122, 0),   // orange
    };

    /// <summary>
    /// Busy frames per full cycle of the six chevrons. One frame moves them 1/32 of the icon's height (0.5 px at 16 px).
    /// Frame 0 follows the last one seamlessly.
    /// </summary>
    public const int BusyFrames = 64;

    public static Icon Create(string drive, int size) => ToIcon(Render(drive + "\\", size, null));

    /// <summary>One frame of the busy animation, <paramref name="frame"/> from 0 to <see cref="BusyFrames"/> - 1.</summary>
    public static Icon CreateBusy(string drive, int size, int frame) =>
        ToIcon(Render(drive + "\\", size, (float)(frame % BusyFrames) / BusyFrames));

    private static Icon ToIcon(Bitmap bitmap)
    {
        using (bitmap)
        {
            // Round-trip through an in-memory .ico: Bitmap.GetHicon does not keep soft alpha edges reliably.
            using var stream = new MemoryStream(ToIco(bitmap));
            return new Icon(stream);
        }
    }

    /// <param name="phase">Null for the normal icon; 0 to 1 for a busy frame, the stripes' position in their cycle.</param>
    private static Bitmap Render(string text, int size, float? phase)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        using (GraphicsPath square = RoundedSquare(size, Math.Max(2f, size * 0.2f)))
        {
            if (phase is float at)
            {
                using Bitmap stripes = NeonChevrons(size, at);
                using var plate = new TextureBrush(stripes, WrapMode.Tile);
                g.FillPath(plate, square);
            }
            else
            {
                using var back = new SolidBrush(Background);
                g.FillPath(back, square);
            }
        }

        // Scale the text to fit inside a small margin, keeping its proportions, and centre it.
        // The height cap stops narrow letters (I:\) from growing taller than P:\, which is about 0.58.
        using GraphicsPath glyphs = TextPath(text);
        RectangleF b = glyphs.GetBounds();
        float pad = Math.Max(1f, size * 0.07f);
        float box = size - 2 * pad;
        float scale = Math.Min(box / b.Width, box * MaxTextHeight / b.Height);
        using var fit = new Matrix();
        fit.Translate((size - b.Width * scale) / 2, (size - b.Height * scale) / 2);
        fit.Scale(scale, scale);
        fit.Translate(-b.X, -b.Y);
        glyphs.Transform(fit);
        if (phase == null)
        {
            g.FillPath(Brushes.White, glyphs);
        }
        else
        {
            using var letters = new SolidBrush(BusyLetters);
            g.FillPath(letters, glyphs);
        }
        return bitmap;
    }

    /// <summary>
    /// "v" chevrons with 45-degree arms, each a third of the icon tall (5.3 px at 16 px), shifted down by
    /// <paramref name="at"/> of their six-chevron period. A point (x, y) lies in the chevron that holds
    /// d = y + |x - centre|; lines of equal d are "v" shapes, pointing down. Shifting by a whole period gives the same
    /// picture, so the animation loops without a jump.
    /// </summary>
    private static Bitmap NeonChevrons(int size, float at)
    {
        float band = size / 3f;
        float period = band * Stripes.Length;
        float shift = at * period;
        float centre = size / 2f;
        var chevrons = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using Graphics s = Graphics.FromImage(chevrons);
        s.SmoothingMode = SmoothingMode.AntiAlias;
        s.PixelOffsetMode = PixelOffsetMode.HighQuality;
        // d runs from 0 (top centre) to 1.5 x size (bottom corners). Chevron k covers d from k * band + shift - 2 * period,
        // so at every phase at least a whole cycle lies above the top and the topmost edge blends the same way each time.
        // Each is drawn 0.75 px deeper than its band and the next one is drawn over that overlap, so no background shows
        // through the anti-aliased seams.
        int count = (int)Math.Ceiling((1.5f * size + 2 * period) / band) + 1;
        for (int k = 0; k < count; k++)
        {
            float top = k * band + shift - 2 * period;
            float bottom = top + band + 0.75f;
            PointF[] shape =
            {
                new(0, top - centre), new(centre, top), new(size, top - centre),
                new(size, bottom - centre), new(centre, bottom), new(0, bottom - centre),
            };
            using var brush = new SolidBrush(Stripes[k % Stripes.Length]);
            s.FillPolygon(brush, shape);
        }
        return chevrons;
    }

    /// <summary>Glyphs placed one by one with a tight gap, so the text fills as much of a 16 px icon as possible.</summary>
    private static GraphicsPath TextPath(string text)
    {
        const float em = 100f;
        var path = new GraphicsPath();
        using var family = new FontFamily("Segoe UI");
        using StringFormat format = StringFormat.GenericTypographic;
        float x = 0;
        foreach (char ch in text)
        {
            using var glyph = new GraphicsPath();
            glyph.AddString(ch.ToString(), family, (int)FontStyle.Bold, em, PointF.Empty, format);
            RectangleF b = glyph.GetBounds();
            using var move = new Matrix();
            move.Translate(x - b.X, 0);
            glyph.Transform(move);
            path.AddPath(glyph, false);
            x += b.Width + em * 0.06f;
        }
        return path;
    }

    private static GraphicsPath RoundedSquare(float size, float radius)
    {
        float d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(0, 0, d, d, 180, 90);
        p.AddArc(size - d, 0, d, d, 270, 90);
        p.AddArc(size - d, size - d, d, d, 0, 90);
        p.AddArc(0, size - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>A one-frame .ico: 32-bit BGRA DIB plus AND mask, the format every icon reader accepts.</summary>
    private static byte[] ToIco(Bitmap bitmap)
    {
        int w = bitmap.Width, h = bitmap.Height;
        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        int stride = data.Stride;
        byte[] pixels = new byte[stride * h];
        Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
        bitmap.UnlockBits(data);

        int maskStride = (w + 31) / 32 * 4;
        int dibSize = 40 + w * 4 * h + maskStride * h;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // ICONDIR and its single ICONDIRENTRY.
        bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)1);
        bw.Write((byte)(w >= 256 ? 0 : w)); bw.Write((byte)(h >= 256 ? 0 : h)); bw.Write((byte)0); bw.Write((byte)0);
        bw.Write((ushort)1); bw.Write((ushort)32);
        bw.Write(dibSize); bw.Write(6 + 16);

        // BITMAPINFOHEADER. The height is doubled because the AND mask follows the colour rows.
        bw.Write(40); bw.Write(w); bw.Write(h * 2); bw.Write((ushort)1); bw.Write((ushort)32);
        bw.Write(0); bw.Write(dibSize - 40); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);

        // Colour rows bottom-up, BGRA with straight alpha.
        for (int y = h - 1; y >= 0; y--) bw.Write(pixels, y * stride, w * 4);

        // AND mask rows bottom-up: 1 = transparent, for readers that ignore alpha.
        var mask = new byte[maskStride];
        for (int y = h - 1; y >= 0; y--)
        {
            Array.Clear(mask);
            for (int x = 0; x < w; x++)
                if (pixels[y * stride + x * 4 + 3] == 0) mask[x >> 3] |= (byte)(0x80 >> (x & 7));
            bw.Write(mask);
        }

        bw.Flush();
        return ms.ToArray();
    }
}
