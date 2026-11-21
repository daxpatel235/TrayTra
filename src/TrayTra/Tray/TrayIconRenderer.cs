using System.Drawing;
using System.Drawing.Drawing2D;
using Microsoft.Win32;
using static TrayTra.Platform.NativeMethods;

namespace TrayTra.Tray;

/// <summary>What the tray icon shows (SPEC §6).</summary>
internal enum TrayVisual { Idle, Mic, Device, Both, Transcribing }

/// <summary>
/// Draws the tray icons at the exact small-icon size for the current DPI (crisp, no scaling blur).
/// Every state shows the TrayTra logo, two interlocked "T"s on a rounded tile (same geometry as
/// tools\make-icons.ps1): idle is the normal logo (blue letters on white; on light taskbars the tile
/// gets a faint blue edge), and the other states colour the tile with white letters. Icons are cached
/// for the app's lifetime.
/// </summary>
internal static class TrayIconRenderer
{
    private static readonly Color Brand = Color.FromArgb(0x2F, 0x6F, 0xE4);      // TrayTra mid blue
    private static readonly Color IdleEdge = Color.FromArgb(0xB8, 0xCB, 0xF0);   // tile edge on light taskbars

    private static readonly Dictionary<(TrayVisual, bool, int), Icon> Cache = new();

    public static Icon Get(TrayVisual visual, bool darkTaskbar)
    {
        int size = GetSystemMetricsForDpi(SM_CXSMICON, GetDpiForSystem());
        if (size <= 0)
            size = 16;
        var key = (visual, darkTaskbar, size);
        if (!Cache.TryGetValue(key, out var icon))
            Cache[key] = icon = Render(visual, darkTaskbar, size);
        return icon;
    }

    /// <summary>True when Windows uses a dark taskbar ("Choose your default Windows mode" = Dark).</summary>
    public static bool IsTaskbarDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int v ? v == 0 : true; // Windows default is dark
    }

    private static Icon Render(TrayVisual visual, bool dark, int s)
    {
        (Color tile, Color letters) = visual switch
        {
            TrayVisual.Mic => (Color.FromArgb(0xE5, 0x39, 0x35), Color.White),          // red
            TrayVisual.Device => (Brand, Color.White),                                   // blue
            TrayVisual.Both => (Color.FromArgb(0x8E, 0x24, 0xAA), Color.White),         // purple
            TrayVisual.Transcribing => (Color.FromArgb(0xFB, 0x8C, 0x00), Color.White), // orange
            _ => (Color.White, Brand),                                                   // idle: the logo
        };

        using var bmp = new Bitmap(s, s, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            float inset = Math.Max(0.5f, s * 0.03f);
            using (var tilePath = RoundedRect(inset, inset, s - 2 * inset, s * 0.22f))
            {
                using (var brush = new SolidBrush(tile))
                    g.FillPath(brush, tilePath);
                if (visual == TrayVisual.Idle && !dark)
                {
                    using var edge = new Pen(IdleEdge, Math.Max(1f, s * 0.06f));
                    g.DrawPath(edge, tilePath);
                }
            }
            DrawLetters(g, s, letters, tile);
        }

        // The HICON lives as long as the app (icons are cached), so it is never destroyed.
        return Icon.FromHandle(bmp.GetHicon());
    }

    private static void DrawLetters(Graphics g, int s, Color letters, Color tile)
    {
        if (s > 32)
        {
            // High-DPI trays: the full logo, both Ts outlined with two parallel lines.
            using var both = new GraphicsPath();
            using (var t1 = TShape(0.16f * s, 0.20f * s, 0.46f * s, 0.50f * s, 0.12f * s))
                both.AddPath(t1, false);
            using (var t2 = TShape(0.38f * s, 0.32f * s, 0.46f * s, 0.50f * s, 0.12f * s))
                both.AddPath(t2, false);
            using var pen = new Pen(letters, Math.Max(s * 0.05f, 3.8f))
            {
                CompoundArray = [0f, 0.32f, 0.68f, 1f],
                LineJoin = LineJoin.Miter,
            };
            g.DrawPath(pen, both);
            return;
        }

        // 16-32 px: filled Ts; a thin tile-coloured gap around the front T keeps both letters readable.
        using var back = TShape(0.08f * s, 0.12f * s, 0.54f * s, 0.60f * s, 0.18f * s);
        using var front = TShape(0.38f * s, 0.28f * s, 0.54f * s, 0.60f * s, 0.18f * s);
        using var fill = new SolidBrush(letters);
        g.FillPath(fill, back);
        using (var gap = new Pen(tile, Math.Max(1.6f, s * 0.10f)) { LineJoin = LineJoin.Miter })
            g.DrawPath(gap, front);
        g.FillPath(fill, front);
    }

    /// <summary>One "T": top bar (width bw, thickness st) and a centred stem, total height bh.</summary>
    private static GraphicsPath TShape(float x, float y, float bw, float bh, float st)
    {
        float cx = x + bw / 2, hs = st / 2;
        var p = new GraphicsPath();
        p.AddPolygon(new PointF[]
        {
            new(x, y), new(x + bw, y), new(x + bw, y + st), new(cx + hs, y + st),
            new(cx + hs, y + bh), new(cx - hs, y + bh), new(cx - hs, y + st), new(x, y + st),
        });
        return p;
    }

    private static GraphicsPath RoundedRect(float x, float y, float size, float radius)
    {
        float d = 2 * radius;
        var p = new GraphicsPath();
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + size - d, y, d, d, 270, 90);
        p.AddArc(x + size - d, y + size - d, d, d, 0, 90);
        p.AddArc(x, y + size - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
