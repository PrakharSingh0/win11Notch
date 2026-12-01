using System.Windows;
using System.Windows.Media.Animation;

namespace Win11Notch.Core.Motion;

public readonly record struct MotionTimings(
    bool IsReduced,
    int HoverMs,
    int ExpandMs,
    int RetractMs,
    int FadeMs,
    int TabMs,
    int ModalMs);

/// <summary>
/// Hardware-composited cubic-bezier easing function (Apple / Fluent 2 spring curves).
/// Frozen static instances guarantee zero per-frame allocations.
/// </summary>
public sealed class CubicBezierEase : EasingFunctionBase
{
    public static readonly DependencyProperty X1Property =
        DependencyProperty.Register(nameof(X1), typeof(double), typeof(CubicBezierEase), new PropertyMetadata(0.2));
    public static readonly DependencyProperty Y1Property =
        DependencyProperty.Register(nameof(Y1), typeof(double), typeof(CubicBezierEase), new PropertyMetadata(0.0));
    public static readonly DependencyProperty X2Property =
        DependencyProperty.Register(nameof(X2), typeof(double), typeof(CubicBezierEase), new PropertyMetadata(0.2));
    public static readonly DependencyProperty Y2Property =
        DependencyProperty.Register(nameof(Y2), typeof(double), typeof(CubicBezierEase), new PropertyMetadata(1.0));

    public double X1 { get => (double)GetValue(X1Property); set => SetValue(X1Property, value); }
    public double Y1 { get => (double)GetValue(Y1Property); set => SetValue(Y1Property, value); }
    public double X2 { get => (double)GetValue(X2Property); set => SetValue(X2Property, value); }
    public double Y2 { get => (double)GetValue(Y2Property); set => SetValue(Y2Property, value); }

    public CubicBezierEase() { }

    public CubicBezierEase(double x1, double y1, double x2, double y2)
    {
        X1 = x1;
        Y1 = y1;
        X2 = x2;
        Y2 = y2;
    }

    protected override Freezable CreateInstanceCore() => new CubicBezierEase(X1, Y1, X2, Y2);

    protected override double EaseInCore(double normalizedTime)
    {
        if (normalizedTime <= 0.0) return 0.0;
        if (normalizedTime >= 1.0) return 1.0;

        // Ensure EasingMode.EaseIn (direct 0->1 evaluation without WPF mirroring) runs exact CSS-style cubic-bezier
        double t = SolveCurveT(normalizedTime, X1, X2);
        return SampleCubic(t, Y1, Y2);
    }

    private static double SampleCubic(double t, double p1, double p2)
    {
        double u = 1.0 - t;
        return 3.0 * u * u * t * p1 + 3.0 * u * t * t * p2 + t * t * t;
    }

    private static double SampleCubicDerivative(double t, double p1, double p2)
    {
        double u = 1.0 - t;
        return 3.0 * u * u * p1 + 6.0 * u * t * (p2 - p1) + 3.0 * t * t * (1.0 - p2);
    }

    private static double SolveCurveT(double x, double x1, double x2)
    {
        double t = x;
        for (int i = 0; i < 6; i++)
        {
            double err = SampleCubic(t, x1, x2) - x;
            if (Math.Abs(err) < 1e-5) break;
            double deriv = SampleCubicDerivative(t, x1, x2);
            if (Math.Abs(deriv) < 1e-6) break;
            t = Math.Clamp(t - err / deriv, 0.0, 1.0);
        }
        return t;
    }
}

public static class MotionCurves
{
    public static readonly IEasingFunction LiquidBloom   = CreateFrozen(0.22, 1.08, 0.32, 1.00);
    public static readonly IEasingFunction LiquidSettle  = CreateFrozen(0.18, 1.00, 0.28, 1.00);
    public static readonly IEasingFunction QuickCollapse = CreateFrozen(0.28, 0.00, 0.22, 1.00);
    public static readonly IEasingFunction SmoothFade    = CreateFrozen(0.25, 0.10, 0.25, 1.00);

    private static IEasingFunction CreateFrozen(double x1, double y1, double x2, double y2)
    {
        var ease = new CubicBezierEase(x1, y1, x2, y2) { EasingMode = EasingMode.EaseIn };
        ease.Freeze();
        return ease;
    }

    public static MotionTimings Resolve(string? preset)
    {
        string normalized = preset?.Trim() ?? "Fluid";
        bool osReduced = !SystemParameters.ClientAreaAnimation;
        if (osReduced || string.Equals(normalized, "Reduced", StringComparison.OrdinalIgnoreCase))
        {
            return new MotionTimings(IsReduced: true, HoverMs: 75, ExpandMs: 80, RetractMs: 75, FadeMs: 70, TabMs: 65, ModalMs: 75);
        }

        if (string.Equals(normalized, "Snappy", StringComparison.OrdinalIgnoreCase))
        {
            return new MotionTimings(IsReduced: false, HoverMs: 165, ExpandMs: 215, RetractMs: 175, FadeMs: 110, TabMs: 120, ModalMs: 145);
        }

        // Default: "Fluid" Dynamic Island spring physics
        return new MotionTimings(IsReduced: false, HoverMs: 240, ExpandMs: 320, RetractMs: 255, FadeMs: 155, TabMs: 175, ModalMs: 210);
    }

    public static DoubleAnimation Anim(double from, double to, int durationMs, IEasingFunction? ease = null, bool stopAtEnd = false, int beginTimeMs = 0)
    {
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(Math.Max(1, durationMs)))
        {
            EasingFunction = ease ?? LiquidSettle,
            FillBehavior   = stopAtEnd ? FillBehavior.Stop : FillBehavior.HoldEnd
        };
        if (beginTimeMs > 0)
        {
            anim.BeginTime = TimeSpan.FromMilliseconds(beginTimeMs);
        }
        return anim;
    }
}
