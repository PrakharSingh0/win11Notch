using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Win11Notch.Core.Motion;
using Win11Notch.ViewModels;

namespace Win11Notch.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _vm;
    private int _windowAnimGen;
    private int _lastCategoryIndex;

    public SettingsWindow(SettingsViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        _lastCategoryIndex = vm.SelectedCategoryIndex;

        Loaded            += OnLoaded;
        IsVisibleChanged  += OnIsVisibleChanged;
        PreviewKeyDown    += OnPreviewKeyDown;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm.RefreshDiagnostics();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            _lastCategoryIndex = SettingsTabControl.SelectedIndex;
            PlayOpenAnimation();
        }
    }

    public void PlayOpenAnimation()
    {
        int gen = ++_windowAnimGen;
        var timings = MotionCurves.Resolve(_vm.AnimationPreset);

        SettingsShell.BeginAnimation(OpacityProperty, null);
        SettingsShellScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SettingsShellScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        if (timings.IsReduced)
        {
            SettingsShell.Opacity = 1.0;
            SettingsShellScale.ScaleX = SettingsShellScale.ScaleY = 1.0;
            return;
        }

        SettingsShell.Opacity = 0.0;
        SettingsShellScale.ScaleX = 0.94;
        SettingsShellScale.ScaleY = 0.94;

        var animOp = MotionCurves.Anim(0.0, 1.0, timings.ModalMs, MotionCurves.SmoothFade);
        animOp.Completed += (_, _) =>
        {
            if (gen != _windowAnimGen) return;
            SettingsShell.BeginAnimation(OpacityProperty, null);
            SettingsShellScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SettingsShellScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            SettingsShell.Opacity = 1.0;
            SettingsShellScale.ScaleX = SettingsShellScale.ScaleY = 1.0;
        };

        SettingsShell.BeginAnimation(OpacityProperty, animOp, HandoffBehavior.SnapshotAndReplace);
        SettingsShellScale.BeginAnimation(ScaleTransform.ScaleXProperty, MotionCurves.Anim(0.94, 1.0, timings.ModalMs, MotionCurves.LiquidSettle), HandoffBehavior.SnapshotAndReplace);
        SettingsShellScale.BeginAnimation(ScaleTransform.ScaleYProperty, MotionCurves.Anim(0.94, 1.0, timings.ModalMs, MotionCurves.LiquidSettle), HandoffBehavior.SnapshotAndReplace);
    }

    private void HideWithAnimation()
    {
        int gen = ++_windowAnimGen;
        var timings = MotionCurves.Resolve(_vm.AnimationPreset);

        if (timings.IsReduced || !IsVisible)
        {
            Hide();
            return;
        }

        int closeMs = Math.Max(80, (int)Math.Round(timings.ModalMs * 0.72));
        var animOp = MotionCurves.Anim(SettingsShell.Opacity, 0.0, closeMs, MotionCurves.QuickCollapse);
        animOp.Completed += (_, _) =>
        {
            if (gen != _windowAnimGen) return;
            SettingsShell.BeginAnimation(OpacityProperty, null);
            SettingsShellScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SettingsShellScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            SettingsShell.Opacity = 1.0;
            SettingsShellScale.ScaleX = SettingsShellScale.ScaleY = 1.0;
            Hide();
        };

        SettingsShell.BeginAnimation(OpacityProperty, animOp, HandoffBehavior.SnapshotAndReplace);
        SettingsShellScale.BeginAnimation(ScaleTransform.ScaleXProperty, MotionCurves.Anim(SettingsShellScale.ScaleX, 0.95, closeMs, MotionCurves.QuickCollapse), HandoffBehavior.SnapshotAndReplace);
        SettingsShellScale.BeginAnimation(ScaleTransform.ScaleYProperty, MotionCurves.Anim(SettingsShellScale.ScaleY, 0.95, closeMs, MotionCurves.QuickCollapse), HandoffBehavior.SnapshotAndReplace);
    }

    private void OnCategorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, SettingsTabControl)) return;
        int newIdx = SettingsTabControl.SelectedIndex;
        if (newIdx < 0 || newIdx == _lastCategoryIndex) return;

        int dir = newIdx > _lastCategoryIndex ? 1 : -1;
        _lastCategoryIndex = newIdx;

        if (!IsLoaded) return;
        var timings = MotionCurves.Resolve(_vm.AnimationPreset);
        if (timings.IsReduced) return;

        var animSlide = MotionCurves.Anim(dir * 12.0, 0.0, timings.TabMs, MotionCurves.LiquidSettle);
        animSlide.Completed += (_, _) =>
        {
            CategorySlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            CategorySlideTransform.Y = 0.0;
        };
        CategorySlideTransform.BeginAnimation(TranslateTransform.YProperty, animSlide, HandoffBehavior.SnapshotAndReplace);

        var animOp = MotionCurves.Anim(0.35, 1.0, Math.Max(80, (int)Math.Round(timings.TabMs * 0.85)), MotionCurves.SmoothFade);
        animOp.Completed += (_, _) =>
        {
            SettingsTabControl.BeginAnimation(OpacityProperty, null);
            SettingsTabControl.Opacity = 1.0;
        };
        SettingsTabControl.BeginAnimation(OpacityProperty, animOp, HandoffBehavior.SnapshotAndReplace);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideWithAnimation();
            e.Handled = true;
        }
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        HideWithAnimation();
    }
}
