using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using TrayTra.Core.Settings;
using TrayTra.Platform;
using static TrayTra.Platform.NativeMethods;

namespace TrayTra.Tray;

/// <summary>
/// The floating recording bar ("pill"): a small rounded bar on the main screen while recording, with
/// the mode, the time, a live voice level and Pause / Stop / Cancel buttons. After Stop it shows
/// "Transcribing…", then "Saved" (click to open) for a moment and fades away.
/// <list type="bullet">
/// <item>It never takes the keyboard focus (WS_EX_NOACTIVATE): you keep typing in your app, and
/// "paste into the active window" still finds that app in front.</item>
/// <item>Not in the taskbar or Alt+Tab (WS_EX_TOOLWINDOW).</item>
/// <item>Colours match the tray icon: red mic, blue device, purple both, orange transcribing.</item>
/// </list>
/// The tray (<see cref="TrayController"/>) decides what it shows; this class only draws it.
/// </summary>
internal sealed class RecordingPill : Window
{
    public static readonly Color MicColor = Color.FromRgb(0xE5, 0x39, 0x35);
    public static readonly Color DeviceColor = Color.FromRgb(0x2F, 0x6F, 0xE4);
    public static readonly Color BothColor = Color.FromRgb(0x8E, 0x24, 0xAA);
    public static readonly Color BusyColor = Color.FromRgb(0xFB, 0x8C, 0x00);
    public static readonly Color DoneColor = Color.FromRgb(0x2E, 0xA0, 0x43);
    private static readonly Color PausedColor = Color.FromRgb(0x9A, 0x9A, 0x9A);

    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private const double ShadowRoom = 18; // transparent margin around the bar for its shadow
    private const double ScreenGap = 14;  // distance from the screen (work area) edge
    private const int Bars = 5;

    public enum Look { Hidden, Recording, Busy, Done }

    private readonly Border _shadow, _body;
    private readonly Ellipse _dot;
    private readonly TextBlock _glyph, _title, _detail;
    private readonly Rectangle[] _bars = new Rectangle[Bars];
    private readonly StackPanel _meter, _buttons;
    private readonly Button _pause, _stop, _cancel;
    private readonly TextBlock _pauseGlyph;
    private readonly DispatcherTimer _meterTimer, _hideTimer;
    private readonly TranslateTransform _slide = new();
    private readonly Random _jitter = new();
    private readonly double[] _shown = new double[Bars];
    private double _smoothed;
    private bool _pulsing;
    private Brush _hover = Brushes.Transparent;
    private PillPosition _position = PillPosition.BottomCenter;
    private bool _hiding;

    /// <summary>How loud the recording is now, 0–1 (polled while recording).</summary>
    public Func<double> LevelSource { get; set; } = () => 0;

    public event Action? PauseClicked, StopClicked, CancelClicked;
    /// <summary>The bar was clicked while it says "Saved".</summary>
    public event Action? OpenClicked;

    public Look Showing { get; private set; } = Look.Hidden;

    /// <summary>
    /// True: real glass (a strong blur of what is behind, like macOS). That needs a normal window, not
    /// a per-pixel transparent one, so the bar is then a rounded glass panel with Windows' own shadow
    /// and shows/hides without a fade. False: the see-through rounded bar with a drawn shadow.
    /// Fixed for the window's lifetime; the tray makes a new bar when the setting changes.
    /// </summary>
    public bool IsGlass { get; }

    private bool _dark = true;

    public RecordingPill(bool glass)
    {
        IsGlass = glass && Glass.IsSupported;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = !IsGlass;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Focusable = false;
        UseLayoutRounding = true;
        Title = "TrayTra recording";
        // Transparent windows can't use ClearType; Display mode keeps small text crisp (as in the menu).
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;

        _dot = new Ellipse { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        _glyph = new TextBlock { FontFamily = IconFont, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed };
        var mark = new Grid { Width = 18, Margin = new Thickness(2, 0, 8, 0) };
        mark.Children.Add(_dot);
        mark.Children.Add(_glyph);

        _title = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _detail = new TextBlock { Margin = new Thickness(8, 0, 0, 0), Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Documents.Typography.SetNumeralAlignment(_detail, FontNumeralAlignment.Tabular); // the time doesn't wobble

        _meter = new StackPanel { Orientation = Orientation.Horizontal, Height = 20, Margin = new Thickness(12, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < Bars; i++)
        {
            _bars[i] = new Rectangle { Width = 3, Height = 3, RadiusX = 1.5, RadiusY = 1.5, Margin = new Thickness(1, 0, 1, 0), VerticalAlignment = VerticalAlignment.Center };
            _meter.Children.Add(_bars[i]);
        }

        _pauseGlyph = new TextBlock();
        _pause = RoundButton(_pauseGlyph, "", () => PauseClicked?.Invoke());
        _stop = RoundButton(new TextBlock(), "", () => StopClicked?.Invoke());
        _cancel = RoundButton(new TextBlock(), "", () => CancelClicked?.Invoke());
        _buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0) };
        _buttons.Children.Add(_pause);
        _buttons.Children.Add(_stop);
        _buttons.Children.Add(_cancel);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(mark);
        row.Children.Add(_title);
        row.Children.Add(_detail);
        row.Children.Add(_meter);
        row.Children.Add(_buttons);

        // The shadow sits on its own copy of the bar: an Effect on the bar itself would turn its text
        // into a soft bitmap (the same fix as the tray submenus, Glass.PrepareSubmenu).
        _shadow = new Border
        {
            CornerRadius = new CornerRadius(20),
            Background = Brushes.Black,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Direction = 270, Opacity = 0.32 },
        };
        _body = new Border
        {
            CornerRadius = new CornerRadius(20),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 6, 6, 6),
            MinHeight = 40,
            MinWidth = 150,
            Child = row,
            Cursor = Cursors.Arrow,
        };
        _body.MouseLeftButtonUp += (_, e) =>
        {
            if (Showing == Look.Done && e.OriginalSource is not Button)
                OpenClicked?.Invoke();
        };

        var root = new Grid { Margin = new Thickness(IsGlass ? 0 : ShadowRoom), RenderTransform = _slide };
        if (IsGlass)
            _body.CornerRadius = new CornerRadius(8); // matches DWM's rounded window corners
        else
            root.Children.Add(_shadow);
        root.Children.Add(_body);
        Content = root;

        _meterTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(45), DispatcherPriority.Render, (_, _) => UpdateMeter(), Dispatcher);
        _meterTimer.Stop();
        _hideTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); FadeOut(); };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST));
            if (IsGlass)
                Glass.MakeWindowGlass(this, _dark);
        };
        SizeChanged += (_, _) => PlaceOnScreen();
        ApplyLook(dark: true, glass: false, PillPosition.BottomCenter);
    }

    // ───────────────────────────── what it shows ─────────────────────────────

    /// <summary>Recording (or paused, or still opening the devices).</summary>
    public void ShowRecording(RecordingMode mode, TimeSpan elapsed, bool paused, bool opening,
        string pauseTip, string stopTip, string cancelTip)
    {
        _hideTimer.Stop();
        Color color = paused ? PausedColor : mode switch
        {
            RecordingMode.Device => DeviceColor,
            RecordingMode.Both => BothColor,
            _ => MicColor,
        };
        SetMark(color, glyph: null, pulse: !paused && !opening);
        _title.Text = opening ? "Starting…" : paused ? "Paused" : mode switch
        {
            RecordingMode.Device => "PC sound",
            RecordingMode.Both => "Mic + PC",
            _ => "Mic",
        };
        _detail.Text = Format(elapsed);
        _detail.Visibility = Visibility.Visible;
        _meter.Visibility = Visibility.Visible;
        _buttons.Visibility = Visibility.Visible;
        _pause.IsEnabled = _stop.IsEnabled = !opening;
        _pauseGlyph.Text = paused ? "" : ""; // play / pause
        _pause.ToolTip = (paused ? "Resume" : "Pause") + pauseTip;
        _stop.ToolTip = "Stop and transcribe" + stopTip;
        _cancel.ToolTip = "Cancel and discard" + cancelTip;
        _body.ToolTip = null;
        _body.Cursor = Cursors.Arrow;
        Showing = Look.Recording;
        if (!_meterTimer.IsEnabled)
            _meterTimer.Start();
        FadeIn();
    }

    /// <summary>The recording stopped and is being transcribed. <paramref name="fraction"/> null = "finishing".</summary>
    public void ShowBusy(string title, double? fraction)
    {
        _hideTimer.Stop();
        _meterTimer.Stop();
        SetMark(BusyColor, glyph: null, pulse: true);
        _title.Text = title;
        _detail.Text = fraction is { } f ? $"{f:P0}" : "";
        _detail.Visibility = fraction is null ? Visibility.Collapsed : Visibility.Visible;
        _meter.Visibility = Visibility.Collapsed;
        _buttons.Visibility = Visibility.Collapsed;
        _body.ToolTip = null;
        _body.Cursor = Cursors.Arrow;
        Showing = Look.Busy;
        FadeIn();
    }

    /// <summary>A short final message (e.g. "Saved"), then the bar fades away.</summary>
    public void ShowDone(string title, string detail, bool success, TimeSpan showFor, string? tip = null)
    {
        _meterTimer.Stop();
        SetMark(success ? DoneColor : PausedColor, glyph: success ? "" : "", pulse: false); // check / info
        _title.Text = title;
        _detail.Text = detail;
        _detail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _meter.Visibility = Visibility.Collapsed;
        _buttons.Visibility = Visibility.Collapsed;
        _body.ToolTip = tip;
        _body.Cursor = tip is null ? Cursors.Arrow : Cursors.Hand;
        Showing = Look.Done;
        FadeIn();
        _hideTimer.Interval = showFor;
        _hideTimer.Start();
    }

    /// <summary>Fades out now (no-op when hidden).</summary>
    public void HidePill()
    {
        _hideTimer.Stop();
        FadeOut();
    }

    // ───────────────────────────── look ─────────────────────────────

    /// <summary>Light or dark, glass (wallpaper-tinted, more see-through) or solid, and where it sits.</summary>
    public void ApplyLook(bool dark, bool glass, PillPosition position)
    {
        _position = position;
        _dark = dark;
        Color baseColor = dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xFB, 0xFB, 0xFB);
        if (IsGlass)
        {
            // The window itself is the glass (blur + tint); WPF draws only the bright rim.
            _body.Background = Brushes.Transparent;
            _body.BorderBrush = Glass.Rim(dark);
            if (new WindowInteropHelper(this).Handle != IntPtr.Zero)
                Glass.MakeWindowGlass(this, dark);
        }
        else if (glass)
        {
            // Mix the wallpaper colour in, like the glass menus; a little more see-through.
            var tint = Glass.WallpaperColor();
            baseColor = Mix(baseColor, tint, dark ? 0.22 : 0.16);
            _body.Background = new SolidColorBrush(Color.FromArgb(dark ? (byte)0xD9 : (byte)0xE0, baseColor.R, baseColor.G, baseColor.B));
            _body.BorderBrush = new LinearGradientBrush(Color.FromArgb(dark ? (byte)0x66 : (byte)0xFF, 255, 255, 255),
                Color.FromArgb(dark ? (byte)0x14 : (byte)0x55, 255, 255, 255), 90);
        }
        else
        {
            _body.Background = new SolidColorBrush(Color.FromArgb(0xF5, baseColor.R, baseColor.G, baseColor.B));
            _body.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(0x26, 255, 255, 255) : Color.FromArgb(0x1F, 0, 0, 0));
        }
        _shadow.Background = _body.Background;
        var text = dark ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x1B, 0x1B, 0x1B));
        Foreground = text;
        _hover = new SolidColorBrush(dark ? Color.FromArgb(0x26, 255, 255, 255) : Color.FromArgb(0x14, 0, 0, 0));
        foreach (var r in _bars)
            r.Fill = text;
        PlaceOnScreen();
    }

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    private void PlaceOnScreen()
    {
        if (ActualWidth <= 0)
            return;
        var area = SystemParameters.WorkArea; // the main screen, above the taskbar
        double gap = ScreenGap - (IsGlass ? 0 : ShadowRoom); // the drawn shadow's margin is part of the window
        bool center = _position is PillPosition.BottomCenter or PillPosition.TopCenter;
        bool bottom = _position is PillPosition.BottomCenter or PillPosition.BottomRight;
        Left = center ? area.Left + (area.Width - ActualWidth) / 2 : area.Right - ActualWidth - gap;
        Top = bottom ? area.Bottom - ActualHeight - gap : area.Top + gap;
    }

    private void SetMark(Color color, string? glyph, bool pulse)
    {
        var brush = new SolidColorBrush(color);
        _dot.Fill = brush;
        _glyph.Foreground = brush;
        _dot.Visibility = glyph is null ? Visibility.Visible : Visibility.Collapsed;
        _glyph.Visibility = glyph is null ? Visibility.Collapsed : Visibility.Visible;
        _glyph.Text = glyph ?? "";
        if (pulse == _pulsing)
            return;
        _pulsing = pulse;
        _dot.BeginAnimation(OpacityProperty, pulse
            ? new DoubleAnimation(1, 0.3, TimeSpan.FromSeconds(0.85))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            }
            : null);
    }

    private void UpdateMeter()
    {
        if (Showing != Look.Recording)
            return;
        double level = Math.Clamp(LevelSource(), 0, 1);
        // Fast rise, slow fall, like a VU meter; speech below about -50 dBFS barely moves it.
        _smoothed = level > _smoothed ? level : _smoothed * 0.82 + level * 0.18;
        double v = Math.Clamp((_smoothed - 0.15) / 0.75, 0, 1);
        for (int i = 0; i < Bars; i++)
        {
            double shape = 1 - Math.Abs(i - (Bars - 1) / 2.0) / Bars * 1.1; // taller in the middle
            double target = v * shape * (0.75 + 0.5 * _jitter.NextDouble());
            _shown[i] += (target - _shown[i]) * 0.55;
            _bars[i].Height = 3 + 15 * Math.Clamp(_shown[i], 0, 1);
            _bars[i].Opacity = 0.55 + 0.45 * Math.Clamp(_shown[i] * 1.5, 0, 1);
        }
    }

    private Button RoundButton(TextBlock glyph, string text, Action onClick)
    {
        glyph.Text = text;
        glyph.FontFamily = IconFont;
        glyph.FontSize = 12;
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;

        var face = new Border { CornerRadius = new CornerRadius(14), Background = Brushes.Transparent, Child = glyph };
        var template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        var button = new Button
        {
            Width = 28, Height = 28, Margin = new Thickness(2, 0, 0, 0), Focusable = false, Cursor = Cursors.Hand,
            Template = template, Content = face,
        };
        button.MouseEnter += (_, _) => face.Background = _hover;
        button.MouseLeave += (_, _) => face.Background = Brushes.Transparent;
        button.IsEnabledChanged += (_, _) => face.Opacity = button.IsEnabled ? 1 : 0.4;
        button.Click += (_, _) => onClick();
        return button;
    }

    private static string Format(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");

    // ───────────────────────────── fade ─────────────────────────────

    private void FadeIn()
    {
        if (IsVisible && !_hiding)
            return;
        _hiding = false;
        if (IsGlass)
        {
            // A glass window can't fade (window opacity needs a per-pixel transparent window); it just appears.
            Show();
            PlaceOnScreen();
            return;
        }
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
            PlaceOnScreen();
        }
        bool bottom = _position is PillPosition.BottomCenter or PillPosition.BottomRight;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        _slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(bottom ? 10 : -10, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    private void FadeOut()
    {
        if (!IsVisible || _hiding)
            return;
        _meterTimer.Stop();
        if (IsGlass)
        {
            Hide();
            Showing = Look.Hidden;
            SetMark(PausedColor, null, pulse: false);
            return;
        }
        _hiding = true;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) =>
        {
            if (!_hiding)
                return; // shown again meanwhile
            _hiding = false;
            Hide();
            Showing = Look.Hidden;
            SetMark(PausedColor, null, pulse: false); // stop the pulse animation while hidden
        };
        BeginAnimation(OpacityProperty, fade);
    }
}
