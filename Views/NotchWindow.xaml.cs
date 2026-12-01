using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Win11Notch.Core.Motion;
using Win11Notch.Core.Settings;
using Win11Notch.Core.State;
using Win11Notch.Core.Win32;
using Win11Notch.Services;
using Win11Notch.ViewModels;

namespace Win11Notch.Views;

public partial class NotchWindow : Window
{
    public static readonly DependencyProperty PillCornerRadiusProperty =
        DependencyProperty.Register(
            nameof(PillCornerRadius),
            typeof(double),
            typeof(NotchWindow),
            new PropertyMetadata(4.0, OnPillCornerRadiusChanged));

    public double PillCornerRadius
    {
        get => (double)GetValue(PillCornerRadiusProperty);
        set => SetValue(PillCornerRadiusProperty, value);
    }

    private static void OnPillCornerRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((NotchWindow)d).ApplyShellCornerRadius((double)e.NewValue);

    private readonly NotchViewModel           _vm;
    private readonly NotchStateMachine        _sm;
    private readonly MonitorService           _monitor;
    private readonly SettingsService          _settings;
    private readonly HotkeyService            _hotkeyService;
    private readonly FullscreenDetectorService _fullscreenDetector;
    private readonly ShelfService             _shelfService;
    private readonly SettingsViewModel        _settingsVm;
    private readonly ClipboardService        _clipboardService;
    private readonly QuickShareService       _quickShareService;
    private readonly NotificationSoundService? _soundService;

    private SettingsWindow? _settingsWindow;
    private IntPtr          _hwnd;
    private Point           _dragStartPoint;

    // Unified compositor shell & persistent stage bounds (zero HWND resize churn or 1-frame clip lag)
    private readonly SolidColorBrush _shellBgBrush = new(Color.FromArgb(0xE6, 0x1A, 0x1C, 0x20));
    private Rect       _stageHostRect;
    private Rect       _currentVisualRect = new(0, 0, 72, 8);
    private Rect       _currentHostRect   = new(0, 0, 72, 8);
    private Rect       _targetVisualRect;
    private NotchState _activeLayerState  = NotchState.Idle;
    private NotchState _targetAnimState   = NotchState.Idle;
    private double     _targetAnimRadius  = 4.0;
    private Color      _targetAnimColor   = Color.FromArgb(0xE6, 0x1A, 0x1C, 0x20);
    private bool       _hasInitialLayout;
    private int        _animGeneration;
    private int        _lastTabIndex;

    public NotchWindow(
        NotchViewModel           vm,
        NotchStateMachine        sm,
        MonitorService           monitor,
        SettingsService          settings,
        HotkeyService            hotkeyService,
        FullscreenDetectorService fullscreenDetector,
        ShelfService             shelfService,
        SettingsViewModel        settingsVm,
        ClipboardService         clipboardService,
        QuickShareService        quickShareService,
        NotificationSoundService? soundService = null)
    {
        _vm                 = vm;
        _sm                 = sm;
        _monitor            = monitor;
        _settings           = settings;
        _hotkeyService      = hotkeyService;
        _fullscreenDetector = fullscreenDetector;
        _shelfService       = shelfService;
        _settingsVm         = settingsVm;
        _clipboardService   = clipboardService;
        _quickShareService  = quickShareService;
        _soundService       = soundService;

        DataContext = vm;
        InitializeComponent();

        MorphShell.Background = _shellBgBrush;
        _lastTabIndex = vm.SelectedTabIndex;

        SourceInitialized += OnSourceInitialized;
        Loaded            += OnLoaded;
        Deactivated       += OnDeactivated;
        PreviewKeyDown    += OnPreviewKeyDown;
        Closed            += OnClosed;

        _sm.StateChanged += OnStateChanged;

        _vm.OpenSettingsRequested   += () => ShowSettingsWindow(0);
        _vm.GreetingPeriodRolledOver += OnGreetingPeriodRolledOver;
        _settingsVm.SettingsChanged += OnSettingsUpdated;

        _vm.MediaToastActiveChanged      += OnMediaToastActiveChanged;
        _vm.VolumeToastActiveChanged     += OnVolumeToastActiveChanged;
        _vm.PowerToastActiveChanged      += OnPowerToastActiveChanged;
        _vm.BrightnessToastActiveChanged += OnBrightnessToastActiveChanged;
        _vm.ReminderAlertActiveChanged   += OnReminderAlertActiveChanged;

        _vm.PrepareForScreenPickAsync = async () =>
        {
            _sm.Collapse();
            Opacity = 0;
            await Task.Delay(180);
        };
        _vm.RestoreAfterScreenPick = () =>
        {
            Opacity = OpacityFor(_sm.State);
        };

        _vm.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName is nameof(_vm.IsMediaPlaying) or nameof(_vm.IsStopwatchRunning)
                or nameof(_vm.HasStagedFiles) or nameof(_vm.HasBluetoothBattery)
                or nameof(_vm.IsOnDesktop) or nameof(_vm.ShowFullLiveActivity)
                or nameof(_vm.ShowDesktopAmbientPill) or nameof(_vm.IsReminderAlertActive)
                or nameof(_vm.HasUpcomingReminder))
            {
                if (_appearanceRefreshQueued) return;
                _appearanceRefreshQueued = true;
                Dispatcher.InvokeAsync(() =>
                {
                    _appearanceRefreshQueued = false;
                    if (_sm.State == NotchState.Stealth) return;
                    UpdateHandleAppearance();
                    AnimateToCurrentState();
                }, DispatcherPriority.DataBind);
            }
        };
    }

    private bool _appearanceRefreshQueued;
    private bool _isInternalShelfDrag;
    private Color _idleBgColor = Color.FromArgb(0xE6, 0x1A, 0x1C, 0x20);

    private void ApplyShellCornerRadius(double r)
    {
        double clamped = Math.Max(0.0, r);
        var cr = new CornerRadius(clamped);
        MorphShell.CornerRadius        = cr;
        MorphBorderRim.CornerRadius    = cr;
        MorphBorderGlow.CornerRadius   = cr;
        ReminderAccentRim.CornerRadius = cr;
        ContentStage.ClipRadius        = clamped;
    }

    private static bool RectsAlmostEqual(Rect a, Rect b) =>
        Math.Abs(a.Left - b.Left)     < 0.5 &&
        Math.Abs(a.Top - b.Top)       < 0.5 &&
        Math.Abs(a.Width - b.Width)   < 0.5 &&
        Math.Abs(a.Height - b.Height) < 0.5;

    private bool SyncWindowToActiveStage()
    {
        Rect stage = _monitor.ComputeActiveStageRect(_settings.Current.DockEdge, _settings.Current.TargetMonitorIndex, 18.0);
        if (_hasInitialLayout && RectsAlmostEqual(_stageHostRect, stage))
        {
            return false;
        }

        _stageHostRect = stage;
        Left   = stage.Left;
        Top    = stage.Top;
        Width  = stage.Width;
        Height = stage.Height;
        return true;
    }

    private (double Width, double Height) GetStateDimensions(NotchState state) =>
        _monitor.GetDimensions(
            _settings.Current.DockEdge,
            state,
            _vm.IsMediaToastActive,
            _vm.IsVolumeToastActive,
            _vm.IsPowerToastActive,
            _vm.IsMediaPlaying,
            _vm.IsStopwatchRunning,
            _settings.Current.HandleWidth,
            _settings.Current.HandleThickness,
            _settings.Current.DynamicContentSizing,
            _settings.Current.DualActivityEnabled,
            _vm.HasBluetoothBattery,
            _vm.IsBrightnessToastActive,
            _vm.HasUpcomingReminder,
            _vm.ShowFullLiveActivity,
            _vm.ShowDesktopAmbientPill,
            _vm.IsReminderAlertActive);

    private Rect ComputeVisualRectFor(NotchState state)
    {
        var (tw, th) = GetStateDimensions(state);
        return _monitor.ComputeVisualRect(
            _settings.Current.DockEdge,
            state,
            tw,
            th,
            _settings.Current.TargetMonitorIndex);
    }

    private double CornerRadiusFor(NotchState state) => state switch
    {
        NotchState.CollapsedHover => 21.0,
        NotchState.PeekExpanded   => 22.0,
        _ => (_vm.ShowFullLiveActivity || _vm.ShowDesktopAmbientPill)
            ? 12.0
            : Math.Max(2.0, _settings.Current.HandleThickness / 2.0)
    };

    private Color BackgroundColorFor(NotchState state)
    {
        if (state == NotchState.Idle) return _idleBgColor;
        double offset = state == NotchState.PeekExpanded ? 0.22 : 0.18;
        double minA   = state == NotchState.PeekExpanded ? 0.70 : 0.65;
        double maxA   = state == NotchState.PeekExpanded ? 0.97 : 0.96;
        byte alpha = (byte)Math.Round(Math.Clamp(_settings.Current.AcrylicTintOpacity + offset, minA, maxA) * 255);
        return Color.FromArgb(alpha, 0x1A, 0x1C, 0x20);
    }

    private Rect CaptureLiveVisualRect()
    {
        if (!_hasInitialLayout)
        {
            return ComputeVisualRectFor(_sm.State);
        }

        double shellL = Canvas.GetLeft(MorphShell);
        double shellT = Canvas.GetTop(MorphShell);
        if (double.IsNaN(shellL)) shellL = 0;
        if (double.IsNaN(shellT)) shellT = 0;

        double w = MorphShell.ActualWidth  > 0 ? MorphShell.ActualWidth  : (!double.IsNaN(MorphShell.Width)  ? MorphShell.Width  : _currentVisualRect.Width);
        double h = MorphShell.ActualHeight > 0 ? MorphShell.ActualHeight : (!double.IsNaN(MorphShell.Height) ? MorphShell.Height : _currentVisualRect.Height);
        return new Rect(_stageHostRect.Left + shellL, _stageHostRect.Top + shellT, Math.Max(1, w), Math.Max(1, h));
    }

    private void ClearShellGeometryAnimations()
    {
        MorphShell.BeginAnimation(Canvas.LeftProperty, null);
        MorphShell.BeginAnimation(Canvas.TopProperty,  null);
        MorphShell.BeginAnimation(WidthProperty,       null);
        MorphShell.BeginAnimation(HeightProperty,      null);
        BeginAnimation(PillCornerRadiusProperty,       null);
        _shellBgBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
    }

    private void UpdateHoverBridge(NotchState state, Rect stageRect, Rect settledHostRect, Rect hoverVisualRect)
    {
        if (state != NotchState.CollapsedHover)
        {
            HoverBridge.Visibility = Visibility.Collapsed;
            return;
        }

        string edge = _settings.Current.DockEdge;
        double bx, by, bw, bh;
        switch (edge)
        {
            case "Left":
                bw = Math.Max(0, hoverVisualRect.Left - settledHostRect.Left);
                bh = hoverVisualRect.Height;
                bx = settledHostRect.Left - stageRect.Left;
                by = hoverVisualRect.Top  - stageRect.Top;
                break;
            case "Right":
                bw = Math.Max(0, settledHostRect.Right - hoverVisualRect.Right);
                bh = hoverVisualRect.Height;
                bx = hoverVisualRect.Right - stageRect.Left;
                by = hoverVisualRect.Top   - stageRect.Top;
                break;
            default: // Top
                bw = hoverVisualRect.Width;
                bh = Math.Max(0, hoverVisualRect.Top - settledHostRect.Top);
                bx = hoverVisualRect.Left - stageRect.Left;
                by = settledHostRect.Top  - stageRect.Top;
                break;
        }

        if (bw <= 0 || bh <= 0)
        {
            HoverBridge.Visibility = Visibility.Collapsed;
            return;
        }

        Canvas.SetLeft(HoverBridge, bx);
        Canvas.SetTop(HoverBridge,  by);
        HoverBridge.Width      = bw;
        HoverBridge.Height     = bh;
        HoverBridge.Visibility = Visibility.Visible;
    }

    private void AnimateToCurrentState(NotchState? previousState = null)
    {
        NotchState targetState = _sm.State;
        MotionTimings timings  = MotionCurves.Resolve(_settings.Current.AnimationPreset);

        if (targetState == NotchState.Stealth)
        {
            if (_hasInitialLayout && _targetAnimState == NotchState.Stealth) return;

            int stealthGen = ++_animGeneration;
            _targetAnimState = NotchState.Stealth;
            HoverBridge.Visibility = Visibility.Collapsed;

            if (timings.IsReduced || !_hasInitialLayout)
            {
                SnapToState(NotchState.Stealth);
                return;
            }

            Rect curRect = CaptureLiveVisualRect();
            ClearShellGeometryAnimations();

            Rect shrinkRect = curRect;
            if (shrinkRect.Width > 20 && shrinkRect.Height > 12)
            {
                shrinkRect.Inflate(-Math.Min(16, shrinkRect.Width * 0.10), -Math.Min(10, shrinkRect.Height * 0.10));
            }

            Canvas.SetLeft(MorphShell, curRect.Left - _stageHostRect.Left);
            Canvas.SetTop(MorphShell,  curRect.Top  - _stageHostRect.Top);
            MorphShell.Width  = curRect.Width;
            MorphShell.Height = curRect.Height;

            PrepareVisualLayersForState(NotchState.Stealth, previousState, timings, shrinkRect);

            var opAnim = MotionCurves.Anim(Opacity, 0.0, timings.FadeMs, MotionCurves.QuickCollapse);
            opAnim.Completed += (_, _) =>
            {
                if (stealthGen != _animGeneration) return;
                BeginAnimation(OpacityProperty, null);
                ClearShellGeometryAnimations();
                Opacity = 0.0;
                MorphShell.Visibility = Visibility.Collapsed;
                FinalizeVisualLayers(NotchState.Stealth);
                ApplyBorderAnimationPreset(NotchState.Stealth);
            };
            BeginAnimation(OpacityProperty, opAnim, HandoffBehavior.SnapshotAndReplace);

            MorphShell.BeginAnimation(Canvas.LeftProperty, MotionCurves.Anim(curRect.Left - _stageHostRect.Left, shrinkRect.Left - _stageHostRect.Left, timings.RetractMs, MotionCurves.QuickCollapse), HandoffBehavior.SnapshotAndReplace);
            MorphShell.BeginAnimation(Canvas.TopProperty,  MotionCurves.Anim(curRect.Top  - _stageHostRect.Top,  shrinkRect.Top  - _stageHostRect.Top,  timings.RetractMs, MotionCurves.QuickCollapse), HandoffBehavior.SnapshotAndReplace);
            MorphShell.BeginAnimation(WidthProperty,       MotionCurves.Anim(curRect.Width,  shrinkRect.Width,  timings.RetractMs, MotionCurves.QuickCollapse), HandoffBehavior.SnapshotAndReplace);
            MorphShell.BeginAnimation(HeightProperty,      MotionCurves.Anim(curRect.Height, shrinkRect.Height, timings.RetractMs, MotionCurves.QuickCollapse), HandoffBehavior.SnapshotAndReplace);
            return;
        }

        Rect   targetRect   = ComputeVisualRectFor(targetState);
        double targetRadius = CornerRadiusFor(targetState);
        Color  targetColor  = BackgroundColorFor(targetState);
        double targetOp     = OpacityFor(targetState);

        // Skip redundant re-triggers when target geometry, state, and chrome already match
        if (_hasInitialLayout &&
            previousState == null &&
            MorphShell.Visibility == Visibility.Visible &&
            _targetAnimState == targetState &&
            RectsAlmostEqual(_targetVisualRect, targetRect) &&
            Math.Abs(_targetAnimRadius - targetRadius) < 0.25 &&
            _targetAnimColor == targetColor &&
            Math.Abs(Opacity - targetOp) < 0.02)
        {
            return;
        }

        if (timings.IsReduced || !_hasInitialLayout)
        {
            SnapToState(targetState);
            return;
        }

        Rect   startRect   = CaptureLiveVisualRect();
        double startRadius = PillCornerRadius;
        Color  startColor  = _shellBgBrush.Color;
        double startWinOp  = Opacity;

        int gen = ++_animGeneration;
        ClearShellGeometryAnimations();

        // Ensure persistent static HWND bounds without teleporting mid-flight
        SyncWindowToActiveStage();
        MorphShell.Visibility = Visibility.Visible;

        // Emerging from Stealth or cold start -> bloom cleanly from target center
        if (previousState == NotchState.Stealth || startWinOp < 0.05)
        {
            startRect = targetRect;
            if (startRect.Width > 28 && startRect.Height > 14)
            {
                startRect.Inflate(-Math.Min(18, startRect.Width * 0.12), -Math.Min(12, startRect.Height * 0.12));
            }
            startRadius = Math.Max(4.0, targetRadius * 0.72);
            startWinOp  = 0.0;
        }

        Rect settledHost = _monitor.ComputeSettledHostRect(_settings.Current.DockEdge, targetState, targetRect, _settings.Current.TargetMonitorIndex);

        double sL = startRect.Left  - _stageHostRect.Left;
        double sT = startRect.Top   - _stageHostRect.Top;
        double tL = targetRect.Left - _stageHostRect.Left;
        double tT = targetRect.Top  - _stageHostRect.Top;

        Canvas.SetLeft(MorphShell, sL);
        Canvas.SetTop(MorphShell,  sT);
        MorphShell.Width    = startRect.Width;
        MorphShell.Height   = startRect.Height;
        PillCornerRadius    = startRadius;
        _shellBgBrush.Color = startColor;

        _targetAnimState    = targetState;
        _targetVisualRect   = targetRect;
        _targetAnimRadius   = targetRadius;
        _targetAnimColor    = targetColor;
        _currentVisualRect  = targetRect;
        _currentHostRect    = settledHost;

        PrepareVisualLayersForState(targetState, previousState, timings, targetRect);
        UpdateHoverBridge(targetState, _stageHostRect, settledHost, targetRect);

        // Background tint transition
        var colorAnim = new ColorAnimation(startColor, targetColor, TimeSpan.FromMilliseconds(Math.Max(1, timings.FadeMs)))
        {
            EasingFunction = MotionCurves.SmoothFade,
            FillBehavior   = FillBehavior.HoldEnd
        };
        _shellBgBrush.BeginAnimation(SolidColorBrush.ColorProperty, colorAnim, HandoffBehavior.SnapshotAndReplace);

        // Window opacity transition
        if (Math.Abs(startWinOp - targetOp) > 0.015)
        {
            Opacity = startWinOp;
            IEasingFunction opEase = targetState == NotchState.Idle ? MotionCurves.QuickCollapse : MotionCurves.SmoothFade;
            var animOp = MotionCurves.Anim(startWinOp, targetOp, timings.FadeMs, opEase);
            animOp.Completed += (_, _) =>
            {
                if (gen != _animGeneration) return;
                BeginAnimation(OpacityProperty, null);
                Opacity = OpacityFor(_sm.State);
            };
            BeginAnimation(OpacityProperty, animOp, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = targetOp;
        }

        bool isExpanding = targetRect.Width * targetRect.Height >= startRect.Width * startRect.Height;
        int durMs = targetState switch
        {
            NotchState.PeekExpanded   => timings.ExpandMs,
            NotchState.CollapsedHover => isExpanding ? timings.HoverMs : timings.RetractMs,
            _                         => timings.RetractMs
        };

        // Keep toast width adjustments free of spring overshoot; reserve LiquidBloom for opening states
        bool useBloom = previousState != null &&
                        (targetState == NotchState.PeekExpanded || (targetState == NotchState.CollapsedHover && previousState == NotchState.Idle));
        IEasingFunction ease = useBloom
            ? MotionCurves.LiquidBloom
            : (isExpanding ? MotionCurves.LiquidSettle : MotionCurves.QuickCollapse);

        void OnMorphCompleted()
        {
            if (gen != _animGeneration) return;

            ClearShellGeometryAnimations();
            ApplyShellCornerRadius(targetRadius);
            _shellBgBrush.Color = targetColor;
            MorphShell.Width    = targetRect.Width;
            MorphShell.Height   = targetRect.Height;
            Canvas.SetLeft(MorphShell, tL);
            Canvas.SetTop(MorphShell,  tT);

            _currentVisualRect = targetRect;
            _currentHostRect   = settledHost;
            UpdateHoverBridge(targetState, _stageHostRect, settledHost, targetRect);
            FinalizeVisualLayers(targetState);
            UpdateHandleAppearance();

            if (targetState != NotchState.Stealth && _hwnd != IntPtr.Zero)
            {
                WindowStyleHelper.EnsureTopmost(_hwnd);
            }
            if (previousState is NotchState.PeekExpanded or NotchState.CollapsedHover && targetState == NotchState.Idle)
            {
                WindowStyleHelper.TrimProcessWorkingSet();
            }
        }

        MorphShell.BeginAnimation(Canvas.LeftProperty, MotionCurves.Anim(sL, tL, durMs, ease), HandoffBehavior.SnapshotAndReplace);
        MorphShell.BeginAnimation(Canvas.TopProperty,  MotionCurves.Anim(sT, tT, durMs, ease), HandoffBehavior.SnapshotAndReplace);
        MorphShell.BeginAnimation(WidthProperty,       MotionCurves.Anim(startRect.Width,  targetRect.Width,  durMs, ease), HandoffBehavior.SnapshotAndReplace);
        var hAnim = MotionCurves.Anim(startRect.Height, targetRect.Height, durMs, ease);
        hAnim.Completed += (_, _) => OnMorphCompleted();
        MorphShell.BeginAnimation(HeightProperty, hAnim, HandoffBehavior.SnapshotAndReplace);
        BeginAnimation(PillCornerRadiusProperty, MotionCurves.Anim(startRadius, targetRadius, durMs, ease), HandoffBehavior.SnapshotAndReplace);
    }

    private void OnPowerToastActiveChanged(bool isPowerToastActive)
    {
        if (_sm.State == NotchState.CollapsedHover) AnimateToCurrentState();
    }

    private void OnBrightnessToastActiveChanged(bool isBrightnessToastActive)
    {
        if (_sm.State == NotchState.CollapsedHover) AnimateToCurrentState();
    }

    private void OnVolumeToastActiveChanged(bool isVolumeToastActive)
    {
        if (_sm.State == NotchState.CollapsedHover) AnimateToCurrentState();
    }

    private void OnMediaToastActiveChanged(bool isToastActive)
    {
        if (_sm.State == NotchState.CollapsedHover) AnimateToCurrentState();
    }

    private void OnReminderAlertActiveChanged(bool isReminderAlertActive)
    {
        if (_sm.State == NotchState.CollapsedHover)
        {
            UpdateReminderAccentRim(_sm.State);
            AnimateToCurrentState();
        }
    }

    // ── Win32 setup ──────────────────────────────────────────────────────────

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;

        // Hide from Alt+Tab; prevent focus steal on hover/click; enforce HWND_TOPMOST
        WindowStyleHelper.ApplyOverlayStyles(_hwnd);

        // Intercept WM_MOUSEACTIVATE to suppress activation on click
        HwndSource.FromHwnd(_hwnd)!.AddHook(WndProc);

        // Global hotkey registration using saved preset
        _hotkeyService.Register(_hwnd, _settings.Current.HotkeyPreset);
        _hotkeyService.HotkeyPressed += () => _sm.Toggle();

        // Event-driven fullscreen & desktop context detection + topmost Z-order re-assertion (ZERO idle polling timers)
        _fullscreenDetector.ForegroundWindowChanged += OnForegroundWindowChanged;
        _fullscreenDetector.DesktopContextChanged += OnDesktopContextChanged;
        _fullscreenDetector.Start(_hwnd);
        SyncDesktopContext(_fullscreenDetector.IsOnDesktop);

        // Event-driven clipboard listener (zero idle polling)
        _clipboardService.Start(_hwnd);

        // Bind HWND for Windows Share Sheet fallback
        _quickShareService.AttachWindow(_hwnd);
    }

    private void OnForegroundWindowChanged()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_sm.State != NotchState.Stealth && _hwnd != IntPtr.Zero)
            {
                WindowStyleHelper.EnsureTopmost(_hwnd);
            }
        });
    }

    private void OnDesktopContextChanged(bool isOnDesktop)
    {
        Dispatcher.InvokeAsync(() => SyncDesktopContext(isOnDesktop));
    }

    private void SyncDesktopContext(bool isOnDesktop)
    {
        _vm.IsOnDesktop = isOnDesktop;
        bool hideOverApps = _settings.Current.HandleVisibilityMode == "DesktopOnly" && !isOnDesktop;
        _sm.SetContextHidden(hideOverApps);
        UpdateHandleAppearance();
        AnimateToCurrentState();
    }

    public void ApplyContextModeFromTray()
    {
        Dispatcher.InvokeAsync(() =>
        {
            _fullscreenDetector.EvaluateCurrentContext();
            SyncDesktopContext(_fullscreenDetector.IsOnDesktop);
            _sm.SyncRestingState();
            _vm.NotifyIdlePresentationChanged();
        });
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Single-instance wakeup message from secondary launch
        if (SingleInstanceGuard.ActivationMessage != 0 && (uint)msg == SingleInstanceGuard.ActivationMessage)
        {
            if (_sm.State != NotchState.PeekExpanded)
            {
                _sm.Toggle();
            }
            WindowStyleHelper.SetNoActivate(_hwnd, false);
            Activate();
            WindowStyleHelper.EnsureTopmost(_hwnd);
            handled = true;
            return IntPtr.Zero;
        }

        if (WindowStyleHelper.IsMouseActivate(msg))
        {
            // In PeekExpanded, allow normal mouse activation so hub controls receive clicks & focus
            if (_sm.State == NotchState.PeekExpanded)
            {
                return IntPtr.Zero;
            }

            handled = true;
            return WindowStyleHelper.MaNoActivate;
        }

        // Power status change event (AC plug/unplug, low battery)
        if (msg == 0x0218 /* WM_POWERBROADCAST */)
        {
            CheckPowerStatus();
        }
        return IntPtr.Zero;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    private int _lastAcStatus = -1;
    private int _lastBatteryPercent = -1;
    private DispatcherTimer? _powerToastTimer;

    private void CheckPowerStatus()
    {
        if (GetSystemPowerStatus(out var status))
        {
            int ac = status.ACLineStatus; // 0 = Offline, 1 = Online, 255 = Unknown
            int battery = status.BatteryLifePercent; // 0-100 or 255 if unknown

            if (_lastAcStatus != -1 && ac != 255)
            {
                if (ac == 1 && _lastAcStatus == 0)
                {
                    _soundService?.Play(NotificationSoundType.PowerConnected);
                    ShowPowerToast("\uE945", "Charger Connected", battery <= 100 ? $"{battery}%" : "Charging", 2200, "#69F0AE");
                }
                else if (ac == 0 && _lastAcStatus == 1)
                {
                    _soundService?.Play(NotificationSoundType.PowerBattery);
                    ShowPowerToast("\uEBA0", "On Battery Power", battery <= 100 ? $"{battery}% Remaining" : "Discharging", 2200, "#FFD54F");
                }
            }

            if (battery <= 20 && _lastBatteryPercent > 20 && ac == 0)
            {
                _soundService?.Play(NotificationSoundType.BatteryLow);
                ShowPowerToast("\uEBB5", "Battery Low", $"{battery}% Remaining", 2600, "#FF5E36");
            }

            _lastAcStatus = ac;
            _lastBatteryPercent = battery;
        }
    }

    private void ShowPowerToast(string icon, string title, string detail, int durationMs = 2200, string accentHex = "#FF5E36")
    {
        if (_sm.State == NotchState.PeekExpanded || _sm.State == NotchState.Stealth) return;

        _vm.PowerToastIconBrush = NotchViewModel.CreateFrozenBrush(accentHex);
        _vm.PowerToastIcon = icon;
        _vm.PowerToastTitle = title;
        _vm.PowerToastDetail = detail;
        _vm.IsPowerToastActive = true;

        if (_sm.State == NotchState.Idle)
        {
            _sm.ShowToastBanner();
        }

        _powerToastTimer ??= CreatePowerToastTimer();
        _powerToastTimer.Stop();
        _powerToastTimer.Interval = TimeSpan.FromMilliseconds(durationMs);
        _powerToastTimer.Start();
    }

    private DispatcherTimer CreatePowerToastTimer()
    {
        var t = new DispatcherTimer();
        t.Tick += (_, _) =>
        {
            _powerToastTimer?.Stop();
            _vm.IsPowerToastActive = false;
            if (!_vm.IsMediaToastActive
                && !_vm.IsVolumeToastActive
                && !_vm.IsBrightnessToastActive
                && !_vm.IsReminderAlertActive)
            {
                _sm.DismissToastBanner();
            }
        };
        return t;
    }

    // ── Startup & Time-Based Greeting ────────────────────────────────────────

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        UpdateHandleAppearance();
        _sm.SyncRestingState();
        SnapToState(_sm.State);
        ApplyBorderAnimationPreset(_sm.State);

        var timings = MotionCurves.Resolve(_settings.Current.AnimationPreset);
        if (!timings.IsReduced && _sm.State != NotchState.Stealth)
        {
            double targetOp = OpacityFor(_sm.State);
            Opacity = 0.0;

            var animOp = MotionCurves.Anim(0.0, targetOp, timings.FadeMs, MotionCurves.SmoothFade);
            animOp.Completed += (_, _) =>
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = OpacityFor(_sm.State);
            };
            BeginAnimation(OpacityProperty, animOp, HandoffBehavior.SnapshotAndReplace);
        }

        if (_settings.Current.ShowStartupGreeting)
        {
            _ = TriggerStartupGreetingAsync();
        }

        // Trim initial startup allocations once the idle handle settles
        WindowStyleHelper.TrimProcessWorkingSet();
    }

    private async Task TriggerStartupGreetingAsync()
    {
        await Task.Delay(500);
        if (!_settings.Current.ShowStartupGreeting) return;
        TriggerGreetingBanner(durationMs: 3600, ignoreActiveCheck: false);
    }

    private void OnGreetingPeriodRolledOver(TimeGreetingInfo info)
    {
        if (!_settings.Current.ShowStartupGreeting) return;
        TriggerGreetingBanner(durationMs: 3000, ignoreActiveCheck: false);
    }

    public void TriggerGreetingBanner(int durationMs = 3600, bool ignoreActiveCheck = true)
    {
        if (!ignoreActiveCheck)
        {
            if (_sm.State is not (NotchState.Idle or NotchState.CollapsedHover)) return;
            if (_vm.IsMediaToastActive || _vm.IsVolumeToastActive || _vm.IsBrightnessToastActive || _vm.IsPowerToastActive) return;
        }
        else if (_sm.State == NotchState.PeekExpanded)
        {
            _sm.Collapse();
        }
        else if (_sm.State == NotchState.Stealth)
        {
            return;
        }

        var now = DateTime.Now;
        var info = GreetingHelper.GetGreeting(now);
        string detail = $"{info.Tagline} • {now:h:mm tt}";
        _soundService?.Play(NotificationSoundType.Greeting);
        ShowPowerToast(info.IconGlyph, info.DisplayTitle, detail, durationMs, info.AccentHex);
    }

    // ── Settings update listener ──────────────────────────────────────────────

    private void OnSettingsUpdated()
    {
        _hotkeyService.ChangePreset(_settings.Current.HotkeyPreset);
        _vm.Timer.ApplySettings(_settings.Current);
        _fullscreenDetector.EvaluateCurrentContext();
        _vm.IsOnDesktop = _fullscreenDetector.IsOnDesktop;
        _sm.SetContextHidden(_settings.Current.HandleVisibilityMode == "DesktopOnly" && !_fullscreenDetector.IsOnDesktop);
        _sm.SyncRestingState();
        _vm.RefreshSettingsBindings();
        UpdateHandleAppearance();
        ApplyBorderAnimationPreset();
        SnapToState(_sm.State);
    }

    public void ShowSettingsWindow(int categoryIndex = 0)
    {
        try
        {
            if (_settingsWindow == null || !_settingsWindow.IsLoaded)
            {
                _settingsWindow = new SettingsWindow(_settingsVm);
            }

            _settingsVm.LoadFromSettings();
            _settingsVm.SelectedCategoryIndex = Math.Clamp(categoryIndex, 0, SettingsViewModel.CategoryAbout);
            _settingsVm.RefreshDiagnostics();
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }
            _settingsWindow.Show();
            _settingsWindow.Activate();
        }
        catch (Exception ex)
        {
            App.Log($"[NotchWindow] ShowSettingsWindow failed: {ex}");
        }
    }

    // ── State machine handler ─────────────────────────────────────────────────

    private DateTime _lastExpandedTime = DateTime.MinValue;
    private NotchState _prevState = NotchState.Idle;

    private void OnStateChanged(object? sender, NotchState newState)
    {
        App.Log($"[NotchWindow] OnStateChanged: {_prevState} -> {newState}");
        NotchState previousState = _prevState;
        _prevState = newState;

        // ── Focus management ──────────────────────────────────────────────
        if (newState == NotchState.PeekExpanded)
        {
            _lastExpandedTime = DateTime.UtcNow;
            WindowStyleHelper.SetNoActivate(_hwnd, false);
            Activate();
        }
        else
        {
            WindowStyleHelper.SetNoActivate(_hwnd, true);
        }

        // ── Click-through immediately on entering Stealth; restore immediately on leaving ─
        WindowStyleHelper.SetClickThrough(_hwnd, newState == NotchState.Stealth);

        // ── Apply border glow preset for new state (paused in Idle / Stealth) ─
        ApplyBorderAnimationPreset(newState);

        // ── Omnidirectional liquid morph via MorphStage compositor ────────
        AnimateToCurrentState(previousState);

        if (newState != NotchState.Stealth && _hwnd != IntPtr.Zero)
        {
            WindowStyleHelper.EnsureTopmost(_hwnd);
        }
    }

    private void UpdateReminderAccentRim(NotchState state, int fadeMs = 150)
    {
        bool show = state == NotchState.CollapsedHover && _vm.IsReminderAlertActive;
        if (show)
        {
            ReminderAccentRim.Visibility = Visibility.Visible;
            var anim = MotionCurves.Anim(ReminderAccentRim.Opacity, 0.72, fadeMs, MotionCurves.SmoothFade);
            ReminderAccentRim.BeginAnimation(OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
        }
        else if (ReminderAccentRim.Visibility == Visibility.Visible)
        {
            var anim = MotionCurves.Anim(ReminderAccentRim.Opacity, 0.0, Math.Max(60, fadeMs / 2), MotionCurves.QuickCollapse);
            anim.Completed += (_, _) =>
            {
                if (_sm.State != NotchState.CollapsedHover || !_vm.IsReminderAlertActive)
                {
                    ReminderAccentRim.BeginAnimation(OpacityProperty, null);
                    ReminderAccentRim.Opacity = 0.0;
                    ReminderAccentRim.Visibility = Visibility.Collapsed;
                }
            };
            ReminderAccentRim.BeginAnimation(OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void PrepareVisualLayersForState(NotchState state, NotchState? previousState, MotionTimings timings, Rect targetRect)
    {
        if (state == NotchState.Idle)
        {
            IdleContentLayer.Width  = targetRect.Width;
            IdleContentLayer.Height = targetRect.Height;
        }
        else if (state == NotchState.CollapsedHover)
        {
            HoverContentLayer.Width  = targetRect.Width;
            HoverContentLayer.Height = targetRect.Height;
        }
        else if (state == NotchState.PeekExpanded)
        {
            ExpandedHubContent.Width  = targetRect.Width;
            ExpandedHubContent.Height = targetRect.Height;
        }

        // If resizing within the exact same state (e.g., volume/media toast), keep active content visible without re-fading
        if (state == _activeLayerState && previousState == null)
        {
            UpdateReminderAccentRim(state, timings.FadeMs);
            return;
        }
        _activeLayerState = state;

        static void LayerIn(Grid layer, ScaleTransform scale, double startScale, int durMs, int beginDelayMs, IEasingFunction ease)
        {
            layer.IsHitTestVisible = true;
            layer.Visibility = Visibility.Visible;
            double curOp = double.IsNaN(layer.Opacity) ? 0.0 : layer.Opacity;
            double curS  = curOp <= 0.02 ? startScale : scale.ScaleX;

            layer.BeginAnimation(OpacityProperty, MotionCurves.Anim(curOp, 1.0, durMs, MotionCurves.SmoothFade, beginTimeMs: beginDelayMs), HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, MotionCurves.Anim(curS, 1.0, durMs, ease, beginTimeMs: beginDelayMs), HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, MotionCurves.Anim(curS, 1.0, durMs, ease, beginTimeMs: beginDelayMs), HandoffBehavior.SnapshotAndReplace);
        }

        static void LayerOut(Grid layer, ScaleTransform scale, double endScale, int durMs, IEasingFunction ease)
        {
            layer.IsHitTestVisible = false;
            if (layer.Visibility != Visibility.Visible) return;
            double curOp = double.IsNaN(layer.Opacity) ? 1.0 : layer.Opacity;
            layer.BeginAnimation(OpacityProperty, MotionCurves.Anim(curOp, 0.0, durMs, ease), HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, MotionCurves.Anim(scale.ScaleX, endScale, durMs, ease), HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, MotionCurves.Anim(scale.ScaleY, endScale, durMs, ease), HandoffBehavior.SnapshotAndReplace);
        }

        int fastOutMs = Math.Max(70, (int)Math.Round(timings.FadeMs * 0.60));
        int hubInMs   = Math.Max(110, (int)Math.Round(timings.ExpandMs * 0.80));
        int hubOutMs  = Math.Max(70, (int)Math.Round(timings.RetractMs * 0.48));

        switch (state)
        {
            case NotchState.Idle:
            {
                int idleDelay = previousState == NotchState.PeekExpanded ? (int)Math.Round(timings.RetractMs * 0.40) : 0;
                LayerIn(IdleContentLayer, IdleScale, 0.90, Math.Max(90, timings.FadeMs), idleDelay, MotionCurves.LiquidSettle);
                LayerOut(HoverContentLayer, HoverScale, 0.88, fastOutMs, MotionCurves.QuickCollapse);
                LayerOut(ExpandedHubContent, HubScale, 0.84, hubOutMs, MotionCurves.QuickCollapse);
                break;
            }

            case NotchState.CollapsedHover:
            {
                int hoverDelay = previousState == NotchState.PeekExpanded ? (int)Math.Round(timings.RetractMs * 0.34) : 0;
                LayerIn(HoverContentLayer, HoverScale, 0.88, Math.Max(90, timings.HoverMs - 30), hoverDelay, MotionCurves.LiquidBloom);
                LayerOut(IdleContentLayer, IdleScale, 0.90, fastOutMs, MotionCurves.QuickCollapse);
                LayerOut(ExpandedHubContent, HubScale, 0.85, hubOutMs, MotionCurves.QuickCollapse);
                break;
            }

            case NotchState.PeekExpanded:
            {
                int hubDelay = previousState == NotchState.Idle ? (int)Math.Round(timings.ExpandMs * 0.16) : 20;
                LayerIn(ExpandedHubContent, HubScale, 0.86, hubInMs, hubDelay, MotionCurves.LiquidBloom);
                LayerOut(IdleContentLayer, IdleScale, 0.88, fastOutMs, MotionCurves.QuickCollapse);
                LayerOut(HoverContentLayer, HoverScale, 0.88, fastOutMs, MotionCurves.QuickCollapse);
                break;
            }

            case NotchState.Stealth:
                LayerOut(IdleContentLayer, IdleScale, 0.88, fastOutMs, MotionCurves.QuickCollapse);
                LayerOut(HoverContentLayer, HoverScale, 0.88, fastOutMs, MotionCurves.QuickCollapse);
                LayerOut(ExpandedHubContent, HubScale, 0.84, fastOutMs, MotionCurves.QuickCollapse);
                break;
        }

        UpdateReminderAccentRim(state, timings.FadeMs);
    }

    private void FinalizeVisualLayers(NotchState state)
    {
        _activeLayerState = state;
        IdleContentLayer.BeginAnimation(OpacityProperty, null);
        HoverContentLayer.BeginAnimation(OpacityProperty, null);
        ExpandedHubContent.BeginAnimation(OpacityProperty, null);

        IdleScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        IdleScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        HoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        HoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        HubScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        HubScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        IdleScale.ScaleX  = IdleScale.ScaleY  = 1.0;
        HoverScale.ScaleX = HoverScale.ScaleY = 1.0;
        HubScale.ScaleX   = HubScale.ScaleY   = 1.0;

        IdleContentLayer.Visibility   = state == NotchState.Idle           ? Visibility.Visible : Visibility.Collapsed;
        HoverContentLayer.Visibility  = state == NotchState.CollapsedHover ? Visibility.Visible : Visibility.Collapsed;
        ExpandedHubContent.Visibility = state == NotchState.PeekExpanded   ? Visibility.Visible : Visibility.Collapsed;

        IdleContentLayer.IsHitTestVisible   = state == NotchState.Idle;
        HoverContentLayer.IsHitTestVisible  = state == NotchState.CollapsedHover;
        ExpandedHubContent.IsHitTestVisible = state == NotchState.PeekExpanded;

        IdleContentLayer.Opacity   = state == NotchState.Idle           ? 1.0 : 0.0;
        HoverContentLayer.Opacity  = state == NotchState.CollapsedHover ? 1.0 : 0.0;
        ExpandedHubContent.Opacity = state == NotchState.PeekExpanded   ? 1.0 : 0.0;

        ReminderAccentRim.BeginAnimation(OpacityProperty, null);
        bool showRem = state == NotchState.CollapsedHover && _vm.IsReminderAlertActive;
        ReminderAccentRim.Visibility = showRem ? Visibility.Visible : Visibility.Collapsed;
        ReminderAccentRim.Opacity    = showRem ? 0.72 : 0.0;
    }

    private void OnHubTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, HubTabControl)) return;
        int newIdx = HubTabControl.SelectedIndex;
        if (newIdx < 0 || newIdx == _lastTabIndex) return;

        int dir = newIdx > _lastTabIndex ? 1 : -1;
        _lastTabIndex = newIdx;

        if (_sm.State != NotchState.PeekExpanded) return;

        var timings = MotionCurves.Resolve(_settings.Current.AnimationPreset);
        if (timings.IsReduced) return;

        if (HubTabControl.Template?.FindName("PART_SelectedContentHost", HubTabControl) is FrameworkElement host)
        {
            if (host.RenderTransform is not TranslateTransform tx)
            {
                tx = new TranslateTransform();
                host.RenderTransform = tx;
            }

            var animSlide = MotionCurves.Anim(dir * 16.0, 0.0, timings.TabMs, MotionCurves.LiquidSettle);
            animSlide.Completed += (_, _) =>
            {
                tx.BeginAnimation(TranslateTransform.XProperty, null);
                tx.X = 0.0;
            };
            tx.BeginAnimation(TranslateTransform.XProperty, animSlide, HandoffBehavior.SnapshotAndReplace);

            int opMs = Math.Max(80, (int)Math.Round(timings.TabMs * 0.85));
            var animOp = MotionCurves.Anim(0.32, 1.0, opMs, MotionCurves.SmoothFade);
            animOp.Completed += (_, _) =>
            {
                host.BeginAnimation(OpacityProperty, null);
                host.Opacity = 1.0;
            };
            host.BeginAnimation(OpacityProperty, animOp, HandoffBehavior.SnapshotAndReplace);
        }
    }

    // ── Dismiss handlers ─────────────────────────────────────────────────────

    private void OnDeactivated(object? sender, EventArgs e)
    {
        App.Log($"[NotchWindow] OnDeactivated fired! State={_sm.State}");
        // Do not collapse if the user clicked into Settings or has an open file picker dialog
        if ((_settingsWindow != null && _settingsWindow.IsActive) || _vm.IsModalPickerOpen) return;

        // Debounce: ignore deactivations during initial expand animation or focus handoff
        if ((DateTime.UtcNow - _lastExpandedTime).TotalMilliseconds < 600)
        {
            App.Log("[NotchWindow] OnDeactivated suppressed by expansion debounce window.");
            return;
        }

        if (_sm.State == NotchState.PeekExpanded)
        {
            App.Log("[NotchWindow] Light-dismissing PeekExpanded to Idle.");
            _sm.Collapse();
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_sm.State != NotchState.PeekExpanded) return;

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_vm.IsAddHomeWidgetOpen)
            {
                _vm.CloseAddHomeWidgetCommand.Execute(null);
                return;
            }
            if (_vm.IsHomeEditMode)
            {
                _vm.ToggleHomeEditModeCommand.Execute(null);
                return;
            }
            if (_vm.IsAddingCalendarEvent)
            {
                _vm.ToggleAddCalendarEventCommand.Execute(null);
                return;
            }
            if (_vm.IsAudioDeviceMenuOpen || _vm.IsBottomAudioMenuOpen || _vm.IsDriveMenuOpen || _vm.IsMediaSourceMenuOpen)
            {
                _vm.CloseAllMenus();
                return;
            }
            _vm.CloseAllMenus();
            _sm.Collapse();
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            int tabIdx = e.Key switch
            {
                Key.D1 => NotchViewModel.TabHome,
                Key.D2 => NotchViewModel.TabMedia,
                Key.D3 => NotchViewModel.TabTimers,
                Key.D4 => NotchViewModel.TabShelf,
                Key.D5 => NotchViewModel.TabCalendar,
                Key.D6 => NotchViewModel.TabResources,
                Key.D7 => NotchViewModel.TabTools,
                Key.D8 => NotchViewModel.TabShare,
                _      => -1
            };
            if (tabIdx >= 0)
            {
                _vm.SelectedTabIndex = tabIdx;
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Space &&
            Keyboard.FocusedElement is not (System.Windows.Controls.Primitives.TextBoxBase
                or PasswordBox
                or System.Windows.Controls.Primitives.ButtonBase
                or ComboBox
                or Slider))
        {
            _vm.PlayPauseCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnWindowPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Allow in-place interactive controls (e.g. Play/Pause, Resize Thumb, Action Buttons) without forcing hub expansion
        if (e.OriginalSource is DependencyObject d &&
            (FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(d) != null ||
             FindVisualParent<System.Windows.Controls.Primitives.Thumb>(d) != null))
        {
            return;
        }

        if (_sm.State == NotchState.PeekExpanded)
        {
            if (e.OriginalSource is DependencyObject src && FindVisualParentWithTag(src, "MenuPopup") != null)
            {
                return;
            }
            _vm.CloseAllMenus();
            return;
        }

        if (_sm.State is NotchState.Idle or NotchState.CollapsedHover)
        {
            _sm.OnClick();
            e.Handled = true;
        }
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T parent) return parent;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    private static FrameworkElement? FindVisualParentWithTag(DependencyObject? child, string tag)
    {
        while (child != null)
        {
            if (child is FrameworkElement fe && Equals(fe.Tag, tag)) return fe;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    private void OnMediaSliderPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider)
        {
            double fraction = Math.Clamp(slider.Value / 100.0, 0.0, 1.0);
            _vm.SeekMediaFractionCommand.Execute(fraction);
        }
    }

    private void OnCalendarTimeBoxGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox tb) tb.SelectAll();
    }

    private void OnCalendarTimeBoxMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is TextBox tb && !tb.IsKeyboardFocusWithin)
        {
            tb.Focus();
            tb.SelectAll();
            e.Handled = true;
        }
    }

    private void OnCalendarTimeBoxLostFocus(object sender, RoutedEventArgs e)
    {
        _vm.NormalizeTimeInputs();
    }

    private void OnCalendarHourMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _vm.StepCalendarHourCommand.Execute(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void OnCalendarMinuteMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _vm.StepCalendarMinuteCommand.Execute(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    // ── Home Bento Grid: Right-click edit, Corner Drag-Resize & Swap-Reorder ──

    private HomeSlotItem? _resizingSlot;
    private int           _resizeStartColSpan;
    private int           _resizeStartRowSpan;
    private Point         _resizeStartMouseInGrid;
    private HomeSlotItem? _draggedHomeSlot;
    private Point         _homeDragStartPoint;

    private void OnHomeSlotRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_vm.IsHomeEditMode)
        {
            _vm.EnterHomeEditModeCommand.Execute(null);
        }
        e.Handled = true;
    }

    private void OnHomeSlotResizeStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        if (sender is not FrameworkElement el || el.Tag is not HomeSlotItem slot) return;

        _resizingSlot           = slot;
        _resizeStartColSpan     = slot.ColSpan;
        _resizeStartRowSpan     = slot.RowSpan;
        IInputElement gridRel   = (IInputElement?)HomeBentoItems ?? this;
        _resizeStartMouseInGrid = Mouse.GetPosition(gridRel);
        slot.IsPreviewResizing  = true;
        _vm.HomeResizeStatusText = $"Resizing {slot.DisplayName} ({slot.SizeLabel})";
        e.Handled = true;
    }

    private void OnHomeSlotResizeDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (_resizingSlot == null) return;

        IInputElement gridRel = (IInputElement?)HomeBentoItems ?? this;
        Point cur             = Mouse.GetPosition(gridRel);
        double dx             = cur.X - _resizeStartMouseInGrid.X;
        double dy             = cur.Y - _resizeStartMouseInGrid.Y;

        double colStep = HomeBentoItems is { ActualWidth: > 200 }
            ? Math.Max(110.0, HomeBentoItems.ActualWidth / 4.0)
            : 158.0;
        double rowStep = Win11Notch.Views.Controls.HomeGridHelper.UnitRowHeight;

        int deltaCols = (int)Math.Round(dx / colStep);
        int deltaRows = (int)Math.Round(dy / rowStep);

        int nextCols = Math.Clamp(_resizeStartColSpan + deltaCols, 1, HomeLayoutService.GridColumns);
        int nextRows = Math.Clamp(_resizeStartRowSpan + deltaRows, 1, HomeLayoutService.MaxRowSpan);

        _vm.ResizeHomeSlot(_resizingSlot, nextCols, nextRows);
        _vm.HomeResizeStatusText = $"{_resizingSlot.DisplayName} → {_resizingSlot.SizeLabel}";
        e.Handled = true;
    }

    private void OnHomeSlotResizeCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (_resizingSlot != null)
        {
            _resizingSlot.IsPreviewResizing = false;
            _resizingSlot = null;
            _vm.HomeLayout.CommitLayout();
        }
        _vm.HomeResizeStatusText = string.Empty;
        e.Handled = true;
    }

    private void OnHomeSlotPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_vm.IsHomeEditMode || _resizingSlot != null) return;
        if (e.OriginalSource is DependencyObject dep &&
            (FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(dep) != null ||
             FindVisualParent<System.Windows.Controls.Primitives.Thumb>(dep) != null))
        {
            return;
        }

        if (sender is FrameworkElement el && el.DataContext is HomeSlotItem slot)
        {
            _draggedHomeSlot    = slot;
            _homeDragStartPoint = e.GetPosition(this);
        }
    }

    private void OnHomeSlotPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_vm.IsHomeEditMode || _draggedHomeSlot == null || _resizingSlot != null) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _draggedHomeSlot = null;
            return;
        }

        Point pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _homeDragStartPoint.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(pos.Y - _homeDragStartPoint.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            var slot = _draggedHomeSlot;
            _draggedHomeSlot = null;
            if (sender is DependencyObject dragSource)
            {
                DragDrop.DoDragDrop(dragSource, slot, DragDropEffects.Move);
            }
        }
    }

    private void OnHomeSlotDragOver(object sender, DragEventArgs e)
    {
        if (!_vm.IsHomeEditMode || !e.Data.GetDataPresent(typeof(HomeSlotItem))) return;
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void OnHomeSlotDrop(object sender, DragEventArgs e)
    {
        if (!_vm.IsHomeEditMode || e.Data.GetData(typeof(HomeSlotItem)) is not HomeSlotItem source) return;
        if (sender is FrameworkElement el && el.DataContext is HomeSlotItem target && !ReferenceEquals(source, target))
        {
            _vm.SwapHomeSlots(source, target);
            e.Handled = true;
        }
    }

    private void OnCloseHomeGalleryBackdropClick(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
        {
            _vm.CloseAddHomeWidgetCommand.Execute(null);
            e.Handled = true;
        }
    }

    // ── Mouse event bridge ───────────────────────────────────────────────────

    private string[]? _pendingDropFiles;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WIN32_POINT { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out WIN32_POINT lpPoint);

    private bool IsCursorInsideWindowBounds()
    {
        try
        {
            if (!GetCursorPos(out var pt)) return false;
            var source = PresentationSource.FromVisual(this);
            double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

            Rect bounds = _hasInitialLayout ? _currentHostRect : new Rect(Left, Top, ActualWidth, ActualHeight);
            double pxLeft   = bounds.Left * dpiX - 6;
            double pxTop    = bounds.Top * dpiY - 6;
            double pxRight  = bounds.Right * dpiX + 6;
            double pxBottom = bounds.Bottom * dpiY + 6;
            return pt.X >= pxLeft && pt.X <= pxRight && pt.Y >= pxTop && pt.Y <= pxBottom;
        }
        catch { return false; }
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        App.Log($"[NotchWindow] OnMouseEnter (State={_sm.State})");
        if (!_vm.HasPendingDropChoice)
        {
            _vm.IsFileDragOverlayVisible = false;
            _vm.IsDropDockHovered = false;
            _vm.IsDropShareHovered = false;
        }
        _sm.OnMouseEnter();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        App.Log($"[NotchWindow] OnMouseLeave (State={_sm.State})");
        _sm.OnMouseLeave();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton == MouseButton.Middle && _sm.State is NotchState.Idle or NotchState.CollapsedHover)
        {
            _vm.PlayPauseCommand.Execute(null);
            e.Handled = true;
            return;
        }
        App.Log($"[NotchWindow] OnMouseDown (Button={e.ChangedButton}, State={_sm.State})");
        _sm.OnClick();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_sm.State is NotchState.Idle or NotchState.CollapsedHover)
        {
            int dir = e.Delta > 0 ? 1 : -1;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            {
                _vm.NudgeBrightnessFromGesture(dir);
            }
            else
            {
                _vm.NudgeVolumeFromGesture(dir);
            }
            e.Handled = true;
        }
    }

    // ── Drag and drop file staging / Quick Share choice ─────────────────────

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        if (_isInternalShelfDrag || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        // If already on the Share tab, allow direct drop onto the queue without overlay
        if (_sm.State != NotchState.PeekExpanded || _vm.SelectedTabIndex != NotchViewModel.TabShare)
        {
            _pendingDropFiles = null;
            _vm.HasPendingDropChoice = false;
            _vm.PendingDropSummary = "Drop left to Stage in Dock • Drop right to Quick Share";
            _vm.IsFileDragOverlayVisible = true;
            _vm.IsDropDockHovered = false;
            _vm.IsDropShareHovered = false;
        }

        if (_settings.Current.AutoExpandOnDrag && _sm.State != NotchState.PeekExpanded)
        {
            _sm.OnDragEnter();
        }

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        if (_isInternalShelfDrag)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if ((_sm.State != NotchState.PeekExpanded || _vm.SelectedTabIndex != NotchViewModel.TabShare) && !_vm.IsFileDragOverlayVisible)
            {
                _vm.HasPendingDropChoice = false;
                _vm.IsFileDragOverlayVisible = true;
            }
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    protected override void OnDragLeave(DragEventArgs e)
    {
        base.OnDragLeave(e);
        if (_vm.HasPendingDropChoice) return;

        // Defer slightly so edge movement or Idle->Expanded transition does not kill the overlay
        Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(70);
            if (_vm.HasPendingDropChoice) return;
            if (!IsCursorInsideWindowBounds())
            {
                _vm.IsFileDragOverlayVisible = false;
                _vm.IsDropDockHovered = false;
                _vm.IsDropShareHovered = false;
            }
        });
    }

    protected override void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        if (_isInternalShelfDrag)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        if (_sm.State == NotchState.PeekExpanded && _vm.SelectedTabIndex == NotchViewModel.TabShare)
        {
            ClearDropOverlayState();
            _quickShareService.AddPaths(files);
            _vm.RefreshQuickShareState();
            e.Handled = true;
            return;
        }

        // Dropped on the notch edge/frame before selecting left/right half: keep overlay open and ask!
        _pendingDropFiles = files;
        string firstName = System.IO.Path.GetFileName(files[0]);
        if (string.IsNullOrEmpty(firstName)) firstName = files[0];
        _vm.PendingDropSummary = files.Length == 1
            ? $"\"{firstName}\" — choose action:"
            : $"{files.Length} items ({firstName}...) — choose action:";
        _vm.HasPendingDropChoice = true;
        _vm.IsFileDragOverlayVisible = true;
        _vm.IsDropDockHovered = false;
        _vm.IsDropShareHovered = false;

        if (_sm.State != NotchState.PeekExpanded)
        {
            _sm.OnDragEnter();
        }
        WindowStyleHelper.SetNoActivate(_hwnd, false);
        Activate();
        e.Handled = true;
    }

    private void ClearDropOverlayState()
    {
        _pendingDropFiles = null;
        _vm.HasPendingDropChoice = false;
        _vm.IsFileDragOverlayVisible = false;
        _vm.IsDropDockHovered = false;
        _vm.IsDropShareHovered = false;
    }

    private void OnDockDropTargetDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            _vm.IsDropDockHovered = true;
            _vm.IsDropShareHovered = false;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnDockDropTargetDragLeave(object sender, DragEventArgs e) => _vm.IsDropDockHovered = false;

    private void OnDockDropTargetDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            ClearDropOverlayState();
            _shelfService.AddFiles(files);
            _vm.SelectedTabIndex = NotchViewModel.TabShelf;
            e.Handled = true;
        }
    }

    private void OnShareDropTargetDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            _vm.IsDropShareHovered = true;
            _vm.IsDropDockHovered = false;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnShareDropTargetDragLeave(object sender, DragEventArgs e) => _vm.IsDropShareHovered = false;

    private async void OnShareDropTargetDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            ClearDropOverlayState();
            e.Handled = true;
            await _vm.SendDroppedFilesViaQuickShareAsync(files);
        }
    }

    private void OnDockChoiceClick(object sender, MouseButtonEventArgs e)
    {
        if (!_vm.HasPendingDropChoice || _pendingDropFiles == null) return;
        var files = _pendingDropFiles;
        ClearDropOverlayState();
        _shelfService.AddFiles(files);
        _vm.SelectedTabIndex = NotchViewModel.TabShelf;
        e.Handled = true;
    }

    private async void OnShareChoiceClick(object sender, MouseButtonEventArgs e)
    {
        if (!_vm.HasPendingDropChoice || _pendingDropFiles == null) return;
        var files = _pendingDropFiles;
        ClearDropOverlayState();
        e.Handled = true;
        await _vm.SendDroppedFilesViaQuickShareAsync(files);
    }

    private void OnCancelDropChoiceClick(object sender, RoutedEventArgs e)
    {
        ClearDropOverlayState();
        _sm.Collapse();
    }

    // ── Drag staged file OUT of the Dock (removes staged entry on drop) ───────

    private void OnShelfListPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
    }

    private void OnShelfListPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;

        var currentPoint = e.GetPosition(null);
        var diff = _dragStartPoint - currentPoint;

        if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            if (sender is ListBox listBox && listBox.SelectedItem is ShelfItem item)
            {
                var data = new DataObject(DataFormats.FileDrop, new[] { item.FilePath });
                _isInternalShelfDrag = true;
                try
                {
                    var result = DragDrop.DoDragDrop(listBox, data, DragDropEffects.Copy | DragDropEffects.Move);
                    if (result != DragDropEffects.None)
                    {
                        _shelfService.RemoveItem(item);
                    }
                }
                finally
                {
                    _isInternalShelfDrag = false;
                }
            }
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    public void SnapToState(NotchState state)
    {
        _animGeneration++;
        BeginAnimation(OpacityProperty, null);
        ClearShellGeometryAnimations();

        SyncWindowToActiveStage();

        Rect visualRect  = ComputeVisualRectFor(state);
        Rect settledHost = _monitor.ComputeSettledHostRect(_settings.Current.DockEdge, state, visualRect, _settings.Current.TargetMonitorIndex);
        double radius    = CornerRadiusFor(state);
        Color bgColor    = BackgroundColorFor(state);

        if (state == NotchState.Idle)
        {
            IdleContentLayer.Width  = visualRect.Width;
            IdleContentLayer.Height = visualRect.Height;
        }
        else if (state == NotchState.CollapsedHover)
        {
            HoverContentLayer.Width  = visualRect.Width;
            HoverContentLayer.Height = visualRect.Height;
        }
        else if (state == NotchState.PeekExpanded)
        {
            ExpandedHubContent.Width  = visualRect.Width;
            ExpandedHubContent.Height = visualRect.Height;
        }

        Opacity = OpacityFor(state);
        MorphShell.Visibility = state == NotchState.Stealth ? Visibility.Collapsed : Visibility.Visible;

        Canvas.SetLeft(MorphShell, visualRect.Left - _stageHostRect.Left);
        Canvas.SetTop(MorphShell,  visualRect.Top  - _stageHostRect.Top);
        MorphShell.Width    = visualRect.Width;
        MorphShell.Height   = visualRect.Height;
        _shellBgBrush.Color = bgColor;
        PillCornerRadius    = radius;
        ApplyShellCornerRadius(radius);

        _targetAnimState   = state;
        _targetVisualRect  = visualRect;
        _targetAnimRadius  = radius;
        _targetAnimColor   = bgColor;
        _currentVisualRect = visualRect;
        _currentHostRect   = settledHost;
        _hasInitialLayout  = true;

        UpdateHoverBridge(state, _stageHostRect, settledHost, visualRect);
        FinalizeVisualLayers(state);
        UpdateHandleAppearance();
        ApplyBorderAnimationPreset(state);

        if (state != NotchState.Stealth && _hwnd != IntPtr.Zero)
        {
            WindowStyleHelper.EnsureTopmost(_hwnd);
        }
    }

    public void UpdateHandleAppearance()
    {
        bool hasExpandedIdle = _vm.ShowFullLiveActivity || _vm.ShowDesktopAmbientPill;

        try
        {
            if (ColorConverter.ConvertFromString(_settings.Current.HandleColor) is Color parsedColor)
            {
                _idleBgColor = parsedColor;
            }
            else
            {
                _idleBgColor = Color.FromArgb(0xE6, 0x1A, 0x1C, 0x20);
            }
        }
        catch
        {
            _idleBgColor = Color.FromArgb(0xE6, 0x1A, 0x1C, 0x20);
        }

        if (_sm.State == NotchState.Idle)
        {
            _shellBgBrush.Color = _idleBgColor;
            if (hasExpandedIdle)
            {
                MorphBorderRim.BorderBrush = (_vm.ShowFullLiveActivity && _vm.IsMediaPlaying)
                    ? _vm.MediaAccentGlowBrush
                    : NotchViewModel.CreateFrozenBrush("#40FFFFFF");
            }
            else
            {
                MorphBorderRim.BorderBrush = NotchViewModel.CreateFrozenBrush("#28FFFFFF");
            }
            MorphBorderRim.BorderThickness = new Thickness(1);
        }
        else
        {
            if (_sm.State is NotchState.CollapsedHover or NotchState.PeekExpanded)
            {
                _shellBgBrush.Color = BackgroundColorFor(_sm.State);
            }
            MorphBorderRim.BorderBrush     = NotchViewModel.CreateFrozenBrush("#32FFFFFF");
            MorphBorderRim.BorderThickness = new Thickness(1);
        }
    }

    public void ApplyBorderAnimationPreset() => ApplyBorderAnimationPreset(_sm.State);

    private void ApplyBorderAnimationPreset(NotchState state)
    {
        string preset = _settings.Current.BorderAnimationPreset;

        MorphBorderGlow.BeginAnimation(OpacityProperty, null);
        MorphBorderGlow.BorderBrush     = null;
        MorphBorderGlow.Opacity         = 1.0;
        MorphBorderGlow.BorderThickness = new Thickness(1.5);

        bool active = state is NotchState.CollapsedHover or NotchState.PeekExpanded;
        if (!active)
        {
            MorphBorderGlow.Visibility = Visibility.Collapsed;
            return;
        }

        Border activeGlow = MorphBorderGlow;

        switch (preset)
        {
            case "MeteorSweep":
            {
                var tx = new TranslateTransform(-0.52, 0);
                activeGlow.BorderBrush     = CreateMeteorSweepBrush(tx);
                activeGlow.BorderThickness = new Thickness(2.0);
                activeGlow.Visibility      = Visibility.Visible;

                var anim = new DoubleAnimation(-0.52, 0.52, new Duration(TimeSpan.FromSeconds(1.35)))
                {
                    AutoReverse    = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                Timeline.SetDesiredFrameRate(anim, 30);
                tx.BeginAnimation(TranslateTransform.XProperty, anim);
                break;
            }

            case "MacAppleGlow":
            {
                var rotate = new RotateTransform(0, 0.5, 0.5);
                activeGlow.BorderBrush     = CreateMacAppleBrush(rotate);
                activeGlow.BorderThickness = new Thickness(2.0);
                activeGlow.Visibility      = Visibility.Visible;

                var spin = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(2.6)))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                var pulse = new DoubleAnimation(0.72, 1.0, new Duration(TimeSpan.FromSeconds(1.6)))
                {
                    AutoReverse    = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                Timeline.SetDesiredFrameRate(spin, 30);
                Timeline.SetDesiredFrameRate(pulse, 30);
                rotate.BeginAnimation(RotateTransform.AngleProperty, spin);
                activeGlow.BeginAnimation(OpacityProperty, pulse);
                break;
            }

            case "RainbowWave":
            {
                var rotate = new RotateTransform(0, 0.5, 0.5);
                activeGlow.BorderBrush = CreateRainbowBrush(rotate);
                activeGlow.Visibility  = Visibility.Visible;

                var anim = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(3.5)))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                Timeline.SetDesiredFrameRate(anim, 30);
                rotate.BeginAnimation(RotateTransform.AngleProperty, anim);
                break;
            }

            case "BreathingGlow":
            {
                var brush = new SolidColorBrush(Color.FromArgb(0xC0, 0x80, 0xD8, 0xFF));
                brush.Freeze();
                activeGlow.BorderBrush = brush;
                activeGlow.Visibility  = Visibility.Visible;

                var anim = new DoubleAnimation(0.25, 0.95, new Duration(TimeSpan.FromSeconds(1.8)))
                {
                    AutoReverse    = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                Timeline.SetDesiredFrameRate(anim, 30);
                activeGlow.BeginAnimation(OpacityProperty, anim);
                break;
            }

            case "NeonGlow":
            {
                var neon = new LinearGradientBrush(
                    Color.FromArgb(0xFF, 0x00, 0xE5, 0xFF),
                    Color.FromArgb(0xFF, 0xFF, 0x00, 0x7F),
                    new Point(0, 0), new Point(1, 1));
                neon.Freeze();
                activeGlow.BorderBrush = neon;
                activeGlow.Visibility  = Visibility.Visible;

                var anim = new DoubleAnimation(0.4, 1.0, new Duration(TimeSpan.FromSeconds(1.2)))
                {
                    AutoReverse    = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                Timeline.SetDesiredFrameRate(anim, 30);
                activeGlow.BeginAnimation(OpacityProperty, anim);
                break;
            }

            default:
                activeGlow.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private static LinearGradientBrush CreateMeteorSweepBrush(TranslateTransform translate)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint        = new Point(0, 0),
            EndPoint          = new Point(1, 0.12),
            RelativeTransform = translate
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.00));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF), 0.30));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF), 0.44));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 0.50));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF), 0.56));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF), 0.70));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.00));
        return brush;
    }

    private static LinearGradientBrush CreateMacAppleBrush(RotateTransform rotate)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint        = new Point(0, 0),
            EndPoint          = new Point(1, 1),
            RelativeTransform = rotate
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0x6D, 0x3F), 0.00));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0x37, 0x5F), 0.17));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xBF, 0x5A, 0xF2), 0.34));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x0A, 0x84, 0xFF), 0.51));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x5A, 0xC8, 0xFA), 0.68));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x30, 0xD1, 0x58), 0.85));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0x6D, 0x3F), 1.00));
        return brush;
    }

    private static LinearGradientBrush CreateRainbowBrush(RotateTransform rotate)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint        = new Point(0, 0),
            EndPoint          = new Point(1, 1),
            RelativeTransform = rotate
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0x3D, 0x00), 0.00));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0x91, 0x00), 0.16));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0xEA, 0x00), 0.33));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x00, 0xE6, 0x76), 0.50));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x00, 0xE5, 0xFF), 0.66));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x29, 0x79, 0xFF), 0.83));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xD5, 0x00, 0xF9), 1.00));
        return brush;
    }

    private double OpacityFor(NotchState s) => s switch
    {
        NotchState.Stealth => 0.0,
        NotchState.Idle    => (_vm.ShowFullLiveActivity || _vm.ShowDesktopAmbientPill)
            ? Math.Max(_settings.Current.IdleOpacity, 0.90)
            : _settings.Current.IdleOpacity,
        _                  => 1.0
    };

    private void OnClosed(object? sender, EventArgs e)
    {
        _fullscreenDetector.ForegroundWindowChanged -= OnForegroundWindowChanged;
        _fullscreenDetector.DesktopContextChanged -= OnDesktopContextChanged;
        _hotkeyService.Dispose();
        _fullscreenDetector.Dispose();
        _clipboardService.Dispose();
        _settingsWindow?.Close();
    }
}
