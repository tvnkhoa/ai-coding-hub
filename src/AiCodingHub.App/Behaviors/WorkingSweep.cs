using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace AiCodingHub.App.Behaviors;

/// <summary>
/// The "this project is working" mark on a group card: a faint line along the card's top edge, and
/// a short neon light that sweeps over it, then rests.
/// <para>
/// Usage: laid over the card, visible only while the project works. All visible sweeps share one
/// timer and run in step, so one render pass draws them all. What costs CPU is the number of render
/// passes, so the timer ticks at <see cref="FramesPerSecond"/> only during a sweep and sleeps
/// through the rest; with no sweep visible it is stopped.
/// </para>
/// </summary>
public sealed class WorkingSweep : FrameworkElement
{
    private const double FramesPerSecond = 30;
    private const double SweepSeconds = 0.8;
    private const double RestSeconds = 3;
    private const double CycleSeconds = SweepSeconds + RestSeconds;

    private const double LineY = 0.75;          // the middle of the card's border line
    private const double LineThickness = 1.5;
    private const double LineOpacity = 0.35;    // the resting line
    private const double LightLength = 120;
    private const double LightPeak = 0.85;      // where along its length the light is brightest
    private const double CoreThickness = 2;
    private const double GlowThickness = 6;     // the neon halo: a wide faint stroke under the core
    private const double GlowOpacity = 0.3;

    /// <summary>Corner radius of the card (px): the line spans the straight part of the top edge.</summary>
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius), typeof(double), typeof(WorkingSweep), new PropertyMetadata(0.0, OnLookChanged));

    /// <summary>Colour of the line and the light; a theme switch repaints at once.</summary>
    public static readonly DependencyProperty BrushProperty = DependencyProperty.Register(
        nameof(Brush), typeof(SolidColorBrush), typeof(WorkingSweep), new PropertyMetadata(null, OnLookChanged));

    private static readonly HashSet<WorkingSweep> Active = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static DispatcherTimer? _timer;     // made on first use: it belongs to the creating (UI) thread
    private static double _firstSweep;          // s on Clock: when the running cycles began

    private readonly DrawingVisual _visual = new(); // redrawing it causes no layout
    private Pen? _linePen;

    public WorkingSweep()
    {
        IsHitTestVisible = false;
        AddVisualChild(_visual);
        SizeChanged += (_, _) => Draw();
        IsVisibleChanged += (_, _) => Update();
        Loaded += (_, _) => Update();
        Unloaded += (_, _) => Remove();
    }

    public double Radius
    {
        get => (double)GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    public SolidColorBrush? Brush
    {
        get => (SolidColorBrush?)GetValue(BrushProperty);
        set => SetValue(BrushProperty, value);
    }

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => _visual;

    private static void OnLookChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var sweep = (WorkingSweep)d;
        sweep._linePen = null;
        sweep.Draw();
    }

    private void Update()
    {
        if (!IsVisible || !IsLoaded)
        {
            Remove();
            return;
        }

        Active.Add(this);
        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render);
            _timer.Tick += OnFrame;
        }
        if (!_timer.IsEnabled)
        {
            _firstSweep = Clock.Elapsed.TotalSeconds;
            _timer.Interval = TimeSpan.Zero;
            _timer.Start();
        }
        Draw();
    }

    private void Remove()
    {
        Active.Remove(this);
        if (Active.Count == 0)
        {
            _timer?.Stop();
        }
    }

    private static void OnFrame(object? sender, EventArgs e)
    {
        var elapsed = Clock.Elapsed.TotalSeconds - _firstSweep;
        var inCycle = elapsed % CycleSeconds;
        foreach (var sweep in Active)
        {
            sweep.Draw(inCycle);
        }

        // Aim at the next due frame, not a fixed interval: Windows timers fire on a ~15.6 ms grid,
        // so a fixed 33 ms gives only ~21 fps. The first tick after a sweep has drawn the bare
        // line, so nothing needs drawing until the next cycle.
        var due = inCycle < SweepSeconds
            ? (Math.Floor(elapsed * FramesPerSecond) + 1) / FramesPerSecond
            : elapsed - inCycle + CycleSeconds;
        _timer!.Interval = TimeSpan.FromSeconds(due - elapsed);
    }

    private void Draw() => Draw((Clock.Elapsed.TotalSeconds - _firstSweep) % CycleSeconds);

    /// <summary>Draws the line, and the light over it during the first part of the cycle.</summary>
    private void Draw(double inCycle)
    {
        using var dc = _visual.RenderOpen();
        double left = Radius, right = ActualWidth - Radius;
        if (Brush is not { } brush || right <= left)
        {
            return;
        }

        _linePen ??= MakeLinePen(brush.Color);
        dc.DrawLine(_linePen, new Point(left, LineY), new Point(right, LineY));
        if (inCycle >= SweepSeconds)
        {
            return;
        }

        // The light enters at the left end and leaves at the right one, cut off at both.
        var u = inCycle / SweepSeconds;
        var head = left + (right - left + LightLength) * u * u * (3 - 2 * u);
        var from = Math.Max(left, head - LightLength);
        var to = Math.Min(right, head);
        if (to <= from)
        {
            return;
        }

        DrawLight(dc, brush.Color, head, from, to, GlowThickness, GlowOpacity);
        DrawLight(dc, brush.Color, head, from, to, CoreThickness, 1);
    }

    private static void DrawLight(DrawingContext dc, Color color, double head, double from, double to, double thickness, double opacity)
    {
        var clear = Color.FromArgb(0, color.R, color.G, color.B);
        var fill = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(head - LightLength, 0),
            EndPoint = new Point(head, 0),
            Opacity = opacity,
            GradientStops = { new GradientStop(clear, 0), new GradientStop(color, LightPeak), new GradientStop(clear, 1) },
        };
        fill.Freeze();
        dc.DrawRoundedRectangle(fill, null, new Rect(from, LineY - thickness / 2, to - from, thickness), thickness / 2, thickness / 2);
    }

    private static Pen MakeLinePen(Color color)
    {
        var brush = new SolidColorBrush(color) { Opacity = LineOpacity };
        brush.Freeze();
        var pen = new Pen(brush, LineThickness);
        pen.Freeze();
        return pen;
    }
}
