using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Win11Notch.Core.Motion;

/// <summary>
/// High-frequency animation host panel for MorphShell content layers.
/// Updates its rounded clip geometry and centers fixed-size content layers synchronously inside
/// ArrangeOverride — eliminating the 1-frame clip/layout lag caused by SizeChanged handlers.
/// </summary>
public sealed class MorphClipPanel : Panel
{
    public static readonly DependencyProperty ClipRadiusProperty =
        DependencyProperty.Register(
            nameof(ClipRadius),
            typeof(double),
            typeof(MorphClipPanel),
            new FrameworkPropertyMetadata(4.0, FrameworkPropertyMetadataOptions.AffectsArrange));

    private readonly RectangleGeometry _clipGeometry = new(new Rect(0, 0, 72, 8), 3, 3);

    public double ClipRadius
    {
        get => (double)GetValue(ClipRadiusProperty);
        set => SetValue(ClipRadiusProperty, value);
    }

    public MorphClipPanel()
    {
        Clip = _clipGeometry;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);
        foreach (UIElement child in InternalChildren)
        {
            if (child != null && child.Visibility != Visibility.Collapsed)
            {
                child.Measure(unconstrained);
            }
        }

        double w = double.IsInfinity(availableSize.Width)  ? 0 : availableSize.Width;
        double h = double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height;
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double innerRadius = Math.Max(0.0, ClipRadius - 0.5);
        _clipGeometry.Rect    = new Rect(0, 0, Math.Max(0, finalSize.Width), Math.Max(0, finalSize.Height));
        _clipGeometry.RadiusX = innerRadius;
        _clipGeometry.RadiusY = innerRadius;

        foreach (UIElement child in InternalChildren)
        {
            if (child == null || child.Visibility == Visibility.Collapsed) continue;

            double cw = child.DesiredSize.Width;
            double ch = child.DesiredSize.Height;
            if (child is FrameworkElement fe)
            {
                if (!double.IsNaN(fe.Width)  && fe.Width  > 0) cw = fe.Width;
                if (!double.IsNaN(fe.Height) && fe.Height > 0) ch = fe.Height;
            }

            double x = (finalSize.Width  - cw) * 0.5;
            double y = (finalSize.Height - ch) * 0.5;
            child.Arrange(new Rect(x, y, cw, ch));
        }

        return finalSize;
    }
}
