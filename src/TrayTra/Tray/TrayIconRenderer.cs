using System.Drawing;
using System.Drawing.Drawing2D;
using Microsoft.Win32;
using static TrayTra.Platform.NativeMethods;

namespace TrayTra.Tray;

/// <summary>What the tray icon shows (SPEC §6).</summary>
internal enum TrayVisual { Idle, Mic, Device, Both, Transcribing }

/// <summary>
/// Draws the tray icons at the exact small-icon size for the current DPI. Every state shows the
/// TrayTra logo with the same rules as tools\make-icons.ps1 (keep the two in sync): letter edges lie
/// exactly on the pixel grid so the icon is sharp; 16-40 px show two filled Ts stepped diagonally,
/// 41-63 px filled interlocked Ts, 64 px and up interlocked Ts outlined with two lines.
/// Idle is the normal logo (blue on white; on light taskbars the tile gets a faint blue edge); the
/// other states colour the tile and draw the letters white. Icons are cached for the app's lifetime.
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
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;

            float inset = s <= 24 ? 0 : (float)Math.Round(s * 0.03);
            float radius = Math.Max(2.5f, s * 0.2f);
            using (var tilePath = RoundSquare(inset, s - 2 * inset, radius))
            using (var brush = new SolidBrush(tile))
                g.FillPath(brush, tilePath);
            if (visual == TrayVisual.Idle && !dark)
            {
                using var edgePath = RoundSquare(inset + 0.5f, s - 2 * inset - 1, Math.Max(2f, radius - 0.5f));
                using var edge = new Pen(IdleEdge, 1f);
                g.DrawPath(edge, edgePath);
            }

            g.SmoothingMode = SmoothingMode.None; // letters: exact pixels
            DrawLetters(g, s, letters, tile);
        }

        // The HICON lives as long as the app (icons are cached), so it is never destroyed.
        return Icon.FromHandle(bmp.GetHicon());
    }

    private static void DrawLetters(Graphics g, int s, Color letters, Color tile)
    {
        if (s >= 64)
        {
            int lw = Math.Max(1, R(s * 0.014)), gp = Math.Max(1, R(s * 0.016));
            var (back, front, gap) = Interlocked(s, 2 * (2 * lw + gp) + 2);
            FillRing(g, back, 0, lw, letters);
            FillRing(g, back, lw + gp, 2 * lw + gp, letters);
            FillT(g, front, -gap, tile);   // gap around the front T hides the back T there
            FillRing(g, front, 0, lw, letters);
            FillRing(g, front, lw + gp, 2 * lw + gp, letters);
            return;
        }

        var (b, f, gp2) = s > 40 ? Interlocked(s, 2) : Stepped(s);
        FillT(g, b, 0, letters);
        FillT(g, f, -gp2, tile);
        FillT(g, f, 0, letters);
    }

    /// <summary>One T in whole pixels: bar at (X, Y), width Bw, thickness St; centred stem; height Bh.</summary>
    private readonly record struct TShape(int X, int Y, int Bw, int Bh, int St);

    private static int R(double v) => (int)Math.Round(v);

    // 16-40 px: front T just right of the back stem and just below the back bar.
    private static (TShape Back, TShape Front, int Gap) Stepped(int s)
    {
        int st = Math.Max(2, R(s * 0.14));
        int bw = R(s * 0.44);
        if ((bw - st) % 2 != 0) bw++;
        int bh = R(s * 0.54);
        int gap = Math.Max(1, R(s * 0.05));
        int dx = (bw + st) / 2 + gap, dy = st + gap;
        int x0 = (s - (dx + bw)) / 2, y0 = (s - (dy + bh)) / 2;
        return (new TShape(x0, y0, bw, bh, st), new TShape(x0 + dx, y0 + dy, bw, bh, st), gap);
    }

    // The front bar starts left of the back stem and the front stem starts right of it, each by at
    // least the gap; the back T is taller so its stem continues below the front bar.
    private static (TShape Back, TShape Front, int Gap) Interlocked(int s, int minSt)
    {
        int st = Math.Max(minSt, R(s * 0.13));
        int gap = Math.Max(2, R(s * 0.035));
        int bw = Math.Max(R(s * 0.58), 3 * st + 4 * gap + 2);
        if ((bw - st) % 2 != 0) bw++;
        int half = (bw - st) / 2;
        int dx = R((st + gap + (half - gap)) / 2.0);
        int dy = st + R(s * 0.11);
        int bhFront = R(s * 0.50), bhBack = R(s * 0.66);
        int x0 = (s - (dx + bw)) / 2, y0 = (s - Math.Max(bhBack, dy + bhFront)) / 2;
        return (new TShape(x0, y0, bw, bhBack, st), new TShape(x0 + dx, y0 + dy, bw, bhFront, st), gap);
    }

    /// <summary>The T's outline, shrunk by d pixels on every side (negative d grows it).</summary>
    private static Point[] Outline(TShape t, int d)
    {
        int x = t.X + d, y = t.Y + d, bw = t.Bw - 2 * d, bh = t.Bh - 2 * d, st = t.St - 2 * d;
        int sx = t.X + (t.Bw - t.St) / 2 + d;
        return
        [
            new(x, y), new(x + bw, y), new(x + bw, y + st), new(sx + st, y + st),
            new(sx + st, y + bh), new(sx, y + bh), new(sx, y + st), new(x, y + st),
        ];
    }

    private static void FillT(Graphics g, TShape t, int d, Color color)
    {
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, Outline(t, d));
    }

    private static void FillRing(Graphics g, TShape t, int d0, int d1, Color color)
    {
        using var path = new GraphicsPath(FillMode.Alternate);
        path.AddPolygon(Outline(t, d0));
        path.AddPolygon(Outline(t, d1));
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    private static GraphicsPath RoundSquare(float x, float size, float radius)
    {
        float d = 2 * radius;
        var p = new GraphicsPath();
        p.AddArc(x, x, d, d, 180, 90);
        p.AddArc(x + size - d, x, d, d, 270, 90);
        p.AddArc(x + size - d, x + size - d, d, d, 0, 90);
        p.AddArc(x, x + size - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
