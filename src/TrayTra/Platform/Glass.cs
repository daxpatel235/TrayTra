using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Serilog;
using TrayTra.Core.Settings;

namespace TrayTra.Platform;

/// <summary>
/// The "Glass effect" setting on Windows: a Windows 11 acrylic backdrop (DWM blurs whatever is behind
/// the window) with a tint taken from the desktop wallpaper, for the Settings window and the tray menu.
/// Also keeps submenu text crisp with or without glass (see <see cref="PrepareSubmenu"/>).
/// </summary>
internal static partial class Glass
{
    /// <summary>System backdrops (DWMWA_SYSTEMBACKDROP_TYPE) need Windows 11 22H2, build 22621.</summary>
    public static bool IsSupported { get; } = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    /// <summary>Whether the app is drawn dark: the Theme setting, or Windows' app theme when following it.</summary>
    public static bool IsDark(ThemePreference theme) => theme switch
    {
        ThemePreference.Dark => true,
        ThemePreference.Light => false,
        _ => AppsUseDarkTheme(),
    };

    private static bool AppsUseDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch
        {
            return false;
        }
    }

    // ───────────────────────────── Wallpaper tint ─────────────────────────────

    private static Color? _wallpaperColor;

    /// <summary>Forget the cached colour (the wallpaper changed).</summary>
    public static void InvalidateWallpaper() => _wallpaperColor = null;

    /// <summary>
    /// The wallpaper's main colour: an average where vivid pixels count far more than grey ones, so a
    /// blue sky over grey sand reads as blue, not mud. Falls back to the solid desktop colour, then a
    /// neutral blue-grey.
    /// </summary>
    public static Color WallpaperColor() => _wallpaperColor ??= ReadWallpaperColor();

    private static Color ReadWallpaperColor()
    {
        try
        {
            if (WallpaperPath() is { } path)
                return AverageVividColor(path);
            using var colors = Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
            if (colors?.GetValue("Background") is string rgb && rgb.Split(' ') is [var r, var g, var b])
                return Color.FromRgb(byte.Parse(r), byte.Parse(g), byte.Parse(b));
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not read the wallpaper colour");
        }
        return Color.FromRgb(0x4A, 0x5A, 0x70);
    }

    private static string? WallpaperPath()
    {
        using (var desktop = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
            if (desktop?.GetValue("WallPaper") is string p && p.Length > 0 && File.Exists(p))
                return p;
        // Slideshows and some apps leave WallPaper empty; Windows keeps the current image here.
        string transcoded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Themes\TranscodedWallpaper");
        return File.Exists(transcoded) ? transcoded : null;
    }

    private static Color AverageVividColor(string path)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(path);
        image.DecodePixelWidth = 64; // a thumbnail is plenty for a colour
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        image.EndInit();
        var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var px = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(px, bgra.PixelWidth * 4, 0);

        double r = 0, g = 0, b = 0, total = 0;
        for (int i = 0; i < px.Length; i += 4)
        {
            double pb = px[i], pg = px[i + 1], pr = px[i + 2];
            double max = Math.Max(pr, Math.Max(pg, pb)), min = Math.Min(pr, Math.Min(pg, pb));
            double saturation = max == 0 ? 0 : (max - min) / max;
            double weight = 0.05 + saturation * saturation * (max / 255.0);
            r += pr * weight; g += pg * weight; b += pb * weight; total += weight;
        }
        return Color.FromRgb((byte)(r / total), (byte)(g / total), (byte)(b / total));
    }

    /// <summary>The wallpaper colour at the given opacity, frozen (shared across threads).</summary>
    public static SolidColorBrush Tint(byte alpha)
    {
        var c = WallpaperColor();
        var brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        brush.Freeze();
        return brush;
    }

    // ───────────────────────────── Windows ─────────────────────────────

    // ───────────────────────────── The glass itself ─────────────────────────────
    //
    // Windows' own acrylic backdrop (DWMSBT_TRANSIENTWINDOW) has a fixed, fairly opaque grey tint, so
    // it reads as frosted plastic rather than glass. TrayTra uses DWM's blur-behind accent instead
    // (SetWindowCompositionAttribute, ACCENT_ENABLE_ACRYLICBLURBEHIND): the same strong blur, but the
    // tint strength is ours, so colours behind the window glow through like macOS vibrancy. The tint
    // is a neutral light/dark base with a little of the wallpaper's colour mixed in.

    /// <summary>How strongly the glass is tinted: menus are lighter, the Settings window a bit denser for long reading.</summary>
    public enum Density { Menu, Window }

    /// <summary>The glass tint as AABBGGRR (what the accent policy expects).</summary>
    private static uint AccentTint(bool dark, Density density)
    {
        var wall = WallpaperColor();
        Color baseColor = dark ? Color.FromRgb(0x1C, 0x1C, 0x20) : Color.FromRgb(0xF6, 0xF6, 0xF8);
        double mix = dark ? 0.22 : 0.12;
        byte r = (byte)(baseColor.R + (wall.R - baseColor.R) * mix);
        byte g = (byte)(baseColor.G + (wall.G - baseColor.G) * mix);
        byte b = (byte)(baseColor.B + (wall.B - baseColor.B) * mix);
        byte a = (dark, density) switch
        {
            (true, Density.Menu) => 0x78,
            (true, Density.Window) => 0x88,
            (false, Density.Menu) => 0x9C,
            _ => 0xAC,
        };
        return (uint)a << 24 | (uint)b << 16 | (uint)g << 8 | r;
    }

    /// <summary>The bright hairline around glass, like the edge light on macOS windows and menus.</summary>
    public static Brush Rim(bool dark)
    {
        var brush = new LinearGradientBrush(
            Color.FromArgb(dark ? (byte)0x5A : (byte)0xE6, 255, 255, 255),
            Color.FromArgb(dark ? (byte)0x1A : (byte)0x73, 255, 255, 255), 90);
        brush.Freeze();
        return brush;
    }

    private static void SetAccent(IntPtr hwnd, int state, uint tint)
    {
        var policy = new AccentPolicy { AccentState = state, GradientColor = tint };
        int size = Marshal.SizeOf<AccentPolicy>();
        IntPtr data = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, data, false);
            var attribute = new WindowCompositionAttribData { Attribute = WCA_ACCENT_POLICY, Data = data, SizeOfData = size };
            SetWindowCompositionAttribute(hwnd, ref attribute);
        }
        finally
        {
            Marshal.FreeHGlobal(data);
        }
    }

    /// <summary>Strong blur behind <paramref name="hwnd"/>, rounded corners, light or dark frame.</summary>
    private static void ApplyGlass(IntPtr hwnd, HwndSource? source, bool dark, Density density)
    {
        if (source is not null)
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
        int value = DWMSBT_NONE; // our accent replaces the system backdrop
        DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref value, sizeof(int));
        value = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
        value = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref value, sizeof(int));
        SetAccent(hwnd, ACCENT_ENABLE_ACRYLICBLURBEHIND, AccentTint(dark, density));
    }

    /// <summary>
    /// Glass behind a whole window when <paramref name="glass"/> is on, otherwise Mica, which WPF's
    /// Fluent theme uses by default. Call after the window has a handle (again when the theme or
    /// wallpaper changes).
    /// </summary>
    public static void SetWindowBackdrop(Window window, bool glass, bool dark)
    {
        if (!IsSupported)
            return;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || HwndSource.FromHwnd(hwnd) is not { } source)
            return;

        if (glass)
        {
            // A window with a title bar gets Windows' own acrylic: DWM doesn't draw the blur-behind
            // accent under such windows (it does for menus and the recording bar).
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
            int value = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
            SetAccent(hwnd, ACCENT_DISABLED, 0);
            value = DWMSBT_TRANSIENTWINDOW;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref value, sizeof(int));
        }
        else
        {
            SetAccent(hwnd, ACCENT_DISABLED, 0);
            int type = DWMSBT_MAINWINDOW;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int));
        }
    }

    // ───────────────────────────── Tray menu ─────────────────────────────

    /// <summary>
    /// Keeps <paramref name="menu"/> in step with the setting each time it opens. Attach after any
    /// other Opened handler that rebuilds the items.
    /// </summary>
    public static void AttachToMenu(ContextMenu menu, Func<(bool Glass, bool Dark)> state)
    {
        menu.Opened += (_, _) =>
        {
            try
            {
                OnMenuOpened(menu, state());
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not style the tray menu");
            }
        };
    }

    private static void OnMenuOpened(ContextMenu menu, (bool Glass, bool Dark) state)
    {
        bool glass = state.Glass && IsSupported;
        foreach (var item in menu.Items.OfType<MenuItem>())
            if (item.HasItems)
                PrepareSubmenu(item, glass, state.Dark);

        if (glass)
        {
            // The glass (blur + tint) is the window itself; WPF only adds the bright rim on top.
            menu.Background = Brushes.Transparent;
            menu.Resources["FlyoutBackground"] = Brushes.Transparent; // submenus
            menu.Resources["FlyoutBorderBrush"] = Rim(state.Dark);
            menu.BorderBrush = Rim(state.Dark);
            menu.BorderThickness = new Thickness(1);
        }
        else
        {
            menu.ClearValue(Control.BackgroundProperty);
            menu.Resources.Remove("FlyoutBackground");
            menu.Resources.Remove("FlyoutBorderBrush");
            menu.ClearValue(Control.BorderBrushProperty);
            menu.ClearValue(Control.BorderThicknessProperty);
        }

        // The menu's own popup window is created on first open as a layered (per-pixel transparent)
        // window, which DWM can't put a backdrop behind. Switch the window type and reopen once.
        if (menu.Parent is Popup root && root.AllowsTransparency == glass)
        {
            root.AllowsTransparency = !glass;
            menu.Dispatcher.BeginInvoke(() =>
            {
                if (!menu.IsOpen)
                    return;
                menu.IsOpen = false;
                menu.IsOpen = true;
            });
            return;
        }
        if (glass)
            MakeGlass(menu, state.Dark);
    }

    private sealed class SubmenuState
    {
        public Border? ShadowBacking;
        public Thickness Margin;
        public bool Glass, Dark;
    }

    private static readonly ConditionalWeakTable<Border, SubmenuState> Submenus = new();

    /// <summary>
    /// The Fluent submenu template puts a DropShadowEffect on the menu box itself, so WPF renders the
    /// whole box, text included, as a soft bitmap: that is why submenu text looked dimmer than the main
    /// menu. The shadow moves to a copy of the box behind it, which leaves the text crisp. With glass,
    /// the submenu becomes a normal window with a DWM backdrop, rounded corners and shadow instead.
    /// </summary>
    private static void PrepareSubmenu(MenuItem item, bool glass, bool dark)
    {
        item.ApplyTemplate();
        if (item.Template?.FindName("PART_Popup", item) is not Popup popup ||
            item.Template.FindName("SubmenuBorder", item) is not Border border)
            return; // a different template (a future .NET): leave it as it is

        var s = Submenus.GetValue(border, b =>
        {
            var st = new SubmenuState { Margin = b.Margin };
            if (b.Effect is DropShadowEffect shadow && b.Parent is Panel panel)
            {
                st.ShadowBacking = new Border
                {
                    CornerRadius = b.CornerRadius, Margin = b.Margin, Effect = shadow, IsHitTestVisible = false,
                };
                st.ShadowBacking.SetResourceReference(Border.BackgroundProperty, "FlyoutBackground");
                b.Effect = null;
                panel.Children.Insert(0, st.ShadowBacking);
            }
            popup.Opened += (_, _) =>
            {
                if (st.Glass && popup.Child is not null)
                    MakeGlass(popup.Child, st.Dark);
            };
            return st;
        });

        s.Glass = glass;
        s.Dark = dark;
        if (!popup.IsOpen)
            popup.AllowsTransparency = !glass;
        border.Margin = glass ? new Thickness(0) : s.Margin;
        if (s.ShadowBacking is not null)
            s.ShadowBacking.Visibility = glass ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Glass behind a small borderless window (the recording bar), with rounded corners and shadow.</summary>
    public static void MakeWindowGlass(Window window, bool dark)
    {
        if (!IsSupported)
            return;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
            ApplyGlass(hwnd, HwndSource.FromHwnd(hwnd), dark, Density.Menu);
    }

    /// <summary>Glass behind a menu or submenu window, with DWM's rounded corners and shadow.</summary>
    private static void MakeGlass(Visual visual, bool dark)
    {
        if (PresentationSource.FromVisual(visual) is HwndSource source)
            ApplyGlass(source.Handle, source, dark, Density.Menu);
    }

    // ───────────────────────────── DWM ─────────────────────────────

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_NONE = 1;
    private const int DWMSBT_MAINWINDOW = 2;      // Mica
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic

    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_DISABLED = 0;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor; // AABBGGRR
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttribData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [LibraryImport("user32.dll")]
    private static partial int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttribData data);

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left, Right, Top, Bottom;
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);
}
