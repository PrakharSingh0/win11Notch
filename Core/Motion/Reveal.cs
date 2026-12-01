using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Win11Notch.Core.Motion;

/// <summary>
/// Attached reveal transition (`motion:Reveal.IsOpen`) providing smooth GPU-composited
/// fade + scale + slide open/close animations for flyouts, drawers, modals, and toast layers.
/// </summary>
public static class Reveal
{
    public static readonly DependencyProperty IsOpenProperty =
        DependencyProperty.RegisterAttached(
            "IsOpen",
            typeof(bool),
            typeof(Reveal),
            new PropertyMetadata(false, OnIsOpenChanged));

    public static readonly DependencyProperty SlideYProperty =
        DependencyProperty.RegisterAttached(
            "SlideY",
            typeof(double),
            typeof(Reveal),
            new PropertyMetadata(-6.0));

    public static readonly DependencyProperty SlideXProperty =
        DependencyProperty.RegisterAttached(
            "SlideX",
            typeof(double),
            typeof(Reveal),
            new PropertyMetadata(0.0));

    public static readonly DependencyProperty StartScaleProperty =
        DependencyProperty.RegisterAttached(
            "StartScale",
            typeof(double),
            typeof(Reveal),
            new PropertyMetadata(0.95));

    public static readonly DependencyProperty DurationMsProperty =
        DependencyProperty.RegisterAttached(
            "DurationMs",
            typeof(int),
            typeof(Reveal),
            new PropertyMetadata(160));

    private static readonly DependencyProperty GenerationProperty =
        DependencyProperty.RegisterAttached(
            "Generation",
            typeof(int),
            typeof(Reveal),
            new PropertyMetadata(0));

    private static readonly DependencyProperty InitializedProperty =
        DependencyProperty.RegisterAttached(
            "Initialized",
            typeof(bool),
            typeof(Reveal),
            new PropertyMetadata(false));

    public static bool GetIsOpen(DependencyObject obj) => (bool)obj.GetValue(IsOpenProperty);
    public static void SetIsOpen(DependencyObject obj, bool value) => obj.SetValue(IsOpenProperty, value);

    public static double GetSlideY(DependencyObject obj) => (double)obj.GetValue(SlideYProperty);
    public static void SetSlideY(DependencyObject obj, double value) => obj.SetValue(SlideYProperty, value);

    public static double GetSlideX(DependencyObject obj) => (double)obj.GetValue(SlideXProperty);
    public static void SetSlideX(DependencyObject obj, double value) => obj.SetValue(SlideXProperty, value);

    public static double GetStartScale(DependencyObject obj) => (double)obj.GetValue(StartScaleProperty);
    public static void SetStartScale(DependencyObject obj, double value) => obj.SetValue(StartScaleProperty, value);

    public static int GetDurationMs(DependencyObject obj) => (int)obj.GetValue(DurationMsProperty);
    public static void SetDurationMs(DependencyObject obj, int value) => obj.SetValue(DurationMsProperty, value);

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;
        bool opening = (bool)e.NewValue;

        bool wasInitialized = (bool)fe.GetValue(InitializedProperty);
        if (!wasInitialized)
        {
            fe.SetValue(InitializedProperty, true);
            if (!opening && !fe.IsLoaded)
            {
                fe.Visibility = Visibility.Collapsed;
                fe.Opacity = 0.0;
                return;
            }
        }

        int gen = (int)fe.GetValue(GenerationProperty) + 1;
        fe.SetValue(GenerationProperty, gen);

        var (scale, trans) = EnsureTransformGroup(fe);
        double slideX     = GetSlideX(fe);
        double slideY     = GetSlideY(fe);
        double startScale = Math.Clamp(GetStartScale(fe), 0.70, 1.0);
        int durMs         = Math.Max(1, GetDurationMs(fe));

        if (!SystemParameters.ClientAreaAnimation)
        {
            durMs = 1;
        }

        if (opening)
        {
            bool wasCollapsed = fe.Visibility != Visibility.Visible;
            fe.Visibility = Visibility.Visible;
            double curOp = wasCollapsed || double.IsNaN(fe.Opacity) || fe.Opacity > 0.99 ? 0.0 : fe.Opacity;
            double curSx = wasCollapsed || curOp <= 0.01 ? startScale : scale.ScaleX;
            double curSy = wasCollapsed || curOp <= 0.01 ? startScale : scale.ScaleY;
            double curTx = wasCollapsed || curOp <= 0.01 ? slideX : trans.X;
            double curTy = wasCollapsed || curOp <= 0.01 ? slideY : trans.Y;

            var ease = MotionCurves.LiquidSettle;
            var animOp = MotionCurves.Anim(curOp, 1.0, durMs, MotionCurves.SmoothFade);
            animOp.Completed += (_, _) =>
            {
                if ((int)fe.GetValue(GenerationProperty) != gen) return;
                fe.BeginAnimation(UIElement.OpacityProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                trans.BeginAnimation(TranslateTransform.XProperty, null);
                trans.BeginAnimation(TranslateTransform.YProperty, null);
                fe.Opacity = 1.0;
                scale.ScaleX = 1.0;
                scale.ScaleY = 1.0;
                trans.X = 0.0;
                trans.Y = 0.0;
            };
            fe.BeginAnimation(UIElement.OpacityProperty, animOp, HandoffBehavior.SnapshotAndReplace);

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, MotionCurves.Anim(curSx, 1.0, durMs, ease), HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, MotionCurves.Anim(curSy, 1.0, durMs, ease), HandoffBehavior.SnapshotAndReplace);
            trans.BeginAnimation(TranslateTransform.XProperty, MotionCurves.Anim(curTx, 0.0, durMs, ease), HandoffBehavior.SnapshotAndReplace);
            trans.BeginAnimation(TranslateTransform.YProperty, MotionCurves.Anim(curTy, 0.0, durMs, ease), HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            if (fe.Visibility != Visibility.Visible)
            {
                fe.Opacity = 0.0;
                return;
            }

            int closeMs = Math.Max(1, (int)Math.Round(durMs * 0.78));
            double curOp = double.IsNaN(fe.Opacity) ? 1.0 : fe.Opacity;
            var ease = MotionCurves.QuickCollapse;

            var animOp = MotionCurves.Anim(curOp, 0.0, closeMs, ease);
            animOp.Completed += (_, _) =>
            {
                if ((int)fe.GetValue(GenerationProperty) != gen) return;
                fe.BeginAnimation(UIElement.OpacityProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                trans.BeginAnimation(TranslateTransform.XProperty, null);
                trans.BeginAnimation(TranslateTransform.YProperty, null);
                scale.ScaleX = 1.0;
                scale.ScaleY = 1.0;
                trans.X = 0.0;
                trans.Y = 0.0;
                fe.Opacity = 0.0;
                fe.Visibility = Visibility.Collapsed;
            };
            fe.BeginAnimation(UIElement.OpacityProperty, animOp, HandoffBehavior.SnapshotAndReplace);

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, MotionCurves.Anim(scale.ScaleX, startScale, closeMs, ease), HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, MotionCurves.Anim(scale.ScaleY, startScale, closeMs, ease), HandoffBehavior.SnapshotAndReplace);
            trans.BeginAnimation(TranslateTransform.XProperty, MotionCurves.Anim(trans.X, slideX * 0.6, closeMs, ease), HandoffBehavior.SnapshotAndReplace);
            trans.BeginAnimation(TranslateTransform.YProperty, MotionCurves.Anim(trans.Y, slideY * 0.6, closeMs, ease), HandoffBehavior.SnapshotAndReplace);
        }
    }

    private static (ScaleTransform Scale, TranslateTransform Translate) EnsureTransformGroup(FrameworkElement fe)
    {
        if (fe.RenderTransformOrigin == new Point(0, 0))
        {
            fe.RenderTransformOrigin = new Point(0.5, 0.5);
        }

        if (fe.RenderTransform is TransformGroup group &&
            group.Children.Count >= 2 &&
            group.Children[0] is ScaleTransform existingScale &&
            group.Children[1] is TranslateTransform existingTrans)
        {
            return (existingScale, existingTrans);
        }

        var scale = new ScaleTransform(1.0, 1.0);
        var trans = new TranslateTransform(0.0, 0.0);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(trans);
        fe.RenderTransform = tg;
        return (scale, trans);
    }
}
