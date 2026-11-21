using System.Drawing;
using System.Drawing.Drawing2D;
using Microsoft.Win32;
using static TrayTra.Platform.NativeMethods;

namespace TrayTra.Tray;

/// <summary>What the tray icon shows (SPEC §6).</summary>
internal enum TrayVisual { Idle, Mic, Device, Both, Transcribing }

/// <summary>
/// Draws the tray icons at the exact small-icon size for the current DPI (crisp, no scaling blur):
/// a filled circle with three rounded "sound bars", in the state colour. Idle uses a dark grey on
/// light taskbars and a light grey on dark taskbars. Icons are cached for the app's lifetime.
/// </summary>
internal static class TrayIconRenderer
{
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
        (Color fill, Color bars) = visual switch
        {
            TrayVisual.Mic => (Color.FromArgb(0xE5, 0x39, 0x35), Color.White),          // red
            TrayVisual.Device => (Color.FromArgb(0x1E, 0x88, 0xE5), Color.White),       // blue
            TrayVisual.Both => (Color.FromArgb(0x8E, 0x24, 0xAA), Color.White),         // purple
            TrayVisual.Transcribing => (Color.FromArgb(0xFB, 0x8C, 0x00), Color.White), // orange
            _ => dark
                ? (Color.FromArgb(0xC8, 0xC8, 0xC8), Color.FromArgb(0x20, 0x20, 0x20))   // grey on dark taskbar
                : (Color.FromArgb(0x5F, 0x63, 0x68), Color.White),                       // grey on light taskbar
        };

        using var bmp = new Bitmap(s, s, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            float inset = Math.Max(0.5f, s * 0.04f);
            using (var brush = new SolidBrush(fill))
                g.FillEllipse(brush, inset, inset, s - 2 * inset, s - 2 * inset);

            float w = Math.Max(1.5f, s * 0.12f), gap = s * 0.08f, c = s / 2f;
            using var pen = new Pen(bars, w) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            foreach (var (dx, height) in new[] { (-(w + gap), 0.30f), (0f, 0.52f), (w + gap, 0.30f) })
            {
                float h = (s * height - w) / 2;
                g.DrawLine(pen, c + dx, c - h, c + dx, c + h);
            }
        }

        // The HICON lives as long as the app (icons are cached), so it is never destroyed.
        return Icon.FromHandle(bmp.GetHicon());
    }
}
