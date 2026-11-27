using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TrayTra.Platform;

/// <summary>
/// Pointer "lift": the element under the mouse rises a little, grows slightly and leans toward the
/// pointer, and (with <see cref="SpotlightProperty"/>) a soft light follows the pointer across it.
/// Every frame eases the current look toward its target (exponential smoothing on the real frame
/// time), so slow and fast pointer moves, and sweeping across many items, all stay smooth: the item
/// being left settles back while the next one rises. Nothing runs while no element is moving.
/// </summary>
internal static class HoverLift
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(HoverLift), new PropertyMetadata(false, OnIsEnabledChanged));

    /// <summary>Scale at full hover (1.02 = 2 % bigger).</summary>
    public static readonly DependencyProperty ScaleProperty = DependencyProperty.RegisterAttached(
        "Scale", typeof(double), typeof(HoverLift), new PropertyMetadata(1.02));

    /// <summary>How far (device-independent pixels) the element rises, and leans toward the pointer.</summary>
    public static readonly DependencyProperty LiftProperty = DependencyProperty.RegisterAttached(
        "Lift", typeof(double), typeof(HoverLift), new PropertyMetadata(1.5));

    /// <summary>A Border: paint a soft light under the pointer on top of its background.</summary>
    public static readonly DependencyProperty SpotlightProperty = DependencyProperty.RegisterAttached(
        "Spotlight", typeof(bool), typeof(HoverLift), new PropertyMetadata(false));

    public static bool GetIsEnabled(DependencyObject o) => (bool)o.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject o, bool v) => o.SetValue(IsEnabledProperty, v);
    public static double GetScale(DependencyObject o) => (double)o.GetValue(ScaleProperty);
    public static void SetScale(DependencyObject o, double v) => o.SetValue(ScaleProperty, v);
    public static double GetLift(DependencyObject o) => (double)o.GetValue(LiftProperty);
    public static void SetLift(DependencyObject o, double v) => o.SetValue(LiftProperty, v);
    public static bool GetSpotlight(DependencyObject o) => (bool)o.GetValue(SpotlightProperty);
    public static void SetSpotlight(DependencyObject o, bool v) => o.SetValue(SpotlightProperty, v);

    /// <summary>Lift for every item of a menu and its submenus (items are rebuilt, so call on each open).</summary>
    public static void ApplyToMenuItems(ItemsControl menu)
    {
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (!GetIsEnabled(item))
            {
                SetScale(item, 1.03);
                SetLift(item, 1.0);
                SetIsEnabled(item, true);
            }
            if (item.HasItems)
                ApplyToMenuItems(item);
        }
    }

    // ───────────────────────────── State ─────────────────────────────

    private sealed class State
    {
        public required FrameworkElement Element;
        public required ScaleTransform Scale;
        public required TranslateTransform Move;
        public double Hover, HoverTarget;     // 0 = resting, 1 = fully lifted
        public double Px = 0.5, Py = 0.5;      // pointer, 0..1 across the element (smoothed)
        public double PxTarget = 0.5, PyTarget = 0.5;
        public RadialGradientBrush? Light;
        public DrawingBrush? Paint;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, State> States = new();
    private static readonly HashSet<State> Moving = [];
    private static TimeSpan _lastFrame;
    private static bool _ticking;

    /// <summary>Smoothing speed (1/s): about 60 ms to cover most of the way, at any frame rate.</summary>
    private const double Speed = 16.0;

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe)
            return;
        if ((bool)e.NewValue)
        {
            fe.MouseEnter += OnEnter;
            fe.MouseMove += OnMove;
            fe.MouseLeave += OnLeave;
        }
        else
        {
            fe.MouseEnter -= OnEnter;
            fe.MouseMove -= OnMove;
            fe.MouseLeave -= OnLeave;
        }
    }

    private static State StateOf(FrameworkElement fe) => States.GetValue(fe, el =>
    {
        var scale = new ScaleTransform();
        var move = new TranslateTransform();
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        el.RenderTransform = new TransformGroup { Children = { scale, move } };
        return new State { Element = el, Scale = scale, Move = move };
    });

    private static void OnEnter(object sender, MouseEventArgs e)
    {
        var s = StateOf((FrameworkElement)sender);
        Track(s, e);
        if (s.Hover < 0.01) // entering from rest: start the light where the pointer came in
        {
            s.Px = s.PxTarget;
            s.Py = s.PyTarget;
        }
        s.HoverTarget = 1;
        Start(s);
    }

    private static void OnMove(object sender, MouseEventArgs e)
    {
        var s = StateOf((FrameworkElement)sender);
        Track(s, e);
        s.HoverTarget = 1;
        Start(s);
    }

    private static void OnLeave(object sender, MouseEventArgs e)
    {
        var s = StateOf((FrameworkElement)sender);
        s.HoverTarget = 0;
        Start(s);
    }

    private static void Track(State s, MouseEventArgs e)
    {
        var el = s.Element;
        if (el.ActualWidth <= 0 || el.ActualHeight <= 0)
            return;
        var p = e.GetPosition(el);
        s.PxTarget = Math.Clamp(p.X / el.ActualWidth, 0, 1);
        s.PyTarget = Math.Clamp(p.Y / el.ActualHeight, 0, 1);
    }

    private static void Start(State s)
    {
        Moving.Add(s);
        if (_ticking)
            return;
        _ticking = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    // ───────────────────────────── Per frame ─────────────────────────────

    private static void OnFrame(object? sender, EventArgs e)
    {
        var now = e is RenderingEventArgs r ? r.RenderingTime : TimeSpan.Zero;
        double dt = _lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((now - _lastFrame).TotalSeconds, 0, 0.1);
        if (dt == 0)
            return; // Rendering can fire twice for one frame
        _lastFrame = now;
        double k = 1 - Math.Exp(-Speed * dt);

        foreach (var s in Moving.ToList())
        {
            s.Hover += (s.HoverTarget - s.Hover) * k;
            s.Px += (s.PxTarget - s.Px) * k;
            s.Py += (s.PyTarget - s.Py) * k;
            bool settled = Math.Abs(s.HoverTarget - s.Hover) < 0.002 &&
                           Math.Abs(s.PxTarget - s.Px) < 0.002 && Math.Abs(s.PyTarget - s.Py) < 0.002;
            if (settled)
                s.Hover = s.HoverTarget;
            Apply(s);
            if (settled)
                Moving.Remove(s);
        }

        if (Moving.Count == 0)
        {
            CompositionTarget.Rendering -= OnFrame;
            _ticking = false;
        }
    }

    private static void Apply(State s)
    {
        var el = s.Element;
        double scale = 1 + (GetScale(el) - 1) * s.Hover;
        double lift = GetLift(el);
        s.Scale.ScaleX = s.Scale.ScaleY = scale;
        // Rise, then lean a little toward the pointer (parallax).
        s.Move.X = (s.Px - 0.5) * 2 * lift * 0.8 * s.Hover;
        s.Move.Y = (-lift + (s.Py - 0.5) * lift * 0.6) * s.Hover;

        if (GetSpotlight(el) && el is Border border)
            ApplySpotlight(s, border);
    }

    /// <summary>
    /// Paints the border's own background plus a soft light centred on the pointer. The light is a
    /// circle of about 180 px whatever the card's size; with no hover, the original brush is restored.
    /// </summary>
    private static void ApplySpotlight(State s, Border border)
    {
        if (s.Hover <= 0.002)
        {
            if (s.Paint is not null && ReferenceEquals(border.Background, s.Paint))
                border.ClearValue(Border.BackgroundProperty); // back to the style's brush
            s.Paint = null;
            return;
        }

        if (s.Paint is null || !ReferenceEquals(border.Background, s.Paint))
        {
            var baseBrush = border.Background ?? Brushes.Transparent;
            s.Light = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x2E, 255, 255, 255), 0),
                    new GradientStop(Color.FromArgb(0x10, 255, 255, 255), 0.5),
                    new GradientStop(Color.FromArgb(0x00, 255, 255, 255), 1),
                },
            };
            var size = new Rect(0, 0, Math.Max(1, border.ActualWidth), Math.Max(1, border.ActualHeight));
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(baseBrush, null, new RectangleGeometry(size)));
            group.Children.Add(new GeometryDrawing(s.Light, null, new RectangleGeometry(size)));
            s.Paint = new DrawingBrush(group) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
            border.Background = s.Paint;
        }

        double w = border.ActualWidth, h = border.ActualHeight;
        var light = s.Light!;
        light.Center = light.GradientOrigin = new Point(s.Px * w, s.Py * h);
        light.RadiusX = light.RadiusY = 180;
        light.Opacity = s.Hover;
    }
}
