using System.Runtime.InteropServices;
using System.Windows;
using Win11Notch.Core.State;

namespace Win11Notch.Services;

public sealed class MonitorItem
{
    public int    Index      { get; init; }
    public string Name       { get; init; } = string.Empty;
    public bool   IsPrimary  { get; init; }
    public IntPtr Handle     { get; init; }
    public double DpiScale   { get; init; } = 1.0;

    // Logical DIP bounds for WPF Window positioning
    public double Left       { get; init; }
    public double Top        { get; init; }
    public double Width      { get; init; }
    public double Height     { get; init; }
    public double WorkLeft   { get; init; }
    public double WorkTop    { get; init; }
    public double WorkWidth  { get; init; }
    public double WorkHeight { get; init; }

    // Physical pixel bounds for GDI / BitBlt screen capture
    public int    PhysLeft   { get; init; }
    public int    PhysTop    { get; init; }
    public int    PhysWidth  { get; init; }
    public int    PhysHeight { get; init; }
}

/// <summary>
/// Provides screen-geometry helpers for notch window positioning across Top, Left, and Right docking edges.
/// Supports multi-monitor targeting, work-area offsets, and expanded Dynamic Island notification pill sizes.
/// </summary>
public sealed class MonitorService
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private static double GetMonitorDpiScale(IntPtr hMonitor)
    {
        try
        {
            if (GetDpiForMonitor(hMonitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX >= 96)
            {
                return dpiX / 96.0;
            }
        }
        catch { /* fallback for older OS builds */ }
        return 1.0;
    }

    public IReadOnlyList<MonitorItem> GetMonitors()
    {
        var list = new List<MonitorItem>();
        int index = 1;

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                bool isPrimary = (mi.dwFlags & 1 /* MONITORINFOF_PRIMARY */) != 0;
                int pw  = mi.rcMonitor.Right - mi.rcMonitor.Left;
                int ph  = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                int pww = mi.rcWork.Right - mi.rcWork.Left;
                int pwh = mi.rcWork.Bottom - mi.rcWork.Top;

                double scale = GetMonitorDpiScale(hMon);

                string label = isPrimary ? $"Primary Display ({pw}×{ph})" : $"Display {index} ({pw}×{ph})";

                list.Add(new MonitorItem
                {
                    Index      = index,
                    Name       = label,
                    IsPrimary  = isPrimary,
                    Handle     = hMon,
                    DpiScale   = scale,
                    Left       = mi.rcMonitor.Left / scale,
                    Top        = mi.rcMonitor.Top  / scale,
                    Width      = pw  / scale,
                    Height     = ph  / scale,
                    WorkLeft   = mi.rcWork.Left / scale,
                    WorkTop    = mi.rcWork.Top  / scale,
                    WorkWidth  = pww / scale,
                    WorkHeight = pwh / scale,
                    PhysLeft   = mi.rcMonitor.Left,
                    PhysTop    = mi.rcMonitor.Top,
                    PhysWidth  = pw,
                    PhysHeight = ph
                });
                index++;
            }
            return true;
        }, IntPtr.Zero);

        return list;
    }

    public MonitorItem? GetTargetMonitor(int monitorIndex = 0)
    {
        var monitors = GetMonitors();
        return (monitorIndex > 0 && monitorIndex <= monitors.Count)
            ? monitors[monitorIndex - 1]
            : monitors.FirstOrDefault(m => m.IsPrimary) ?? (monitors.Count > 0 ? monitors[0] : null);
    }

    public (double Width, double Height) GetDimensions(
        string dockEdge,
        NotchState state,
        bool isMediaToast = false,
        bool isVolumeToast = false,
        bool isPowerToast = false,
        bool isMediaPlaying = false,
        bool isStopwatchRunning = false,
        int handleWidth = 72,
        int handleThickness = 8,
        bool dynamicSizing = true,
        bool dualActivityEnabled = true,
        bool hasBluetoothBattery = false,
        bool isBrightnessToast = false,
        bool hasUpcomingReminder = false,
        bool showFullLivePreview = true,
        bool showDesktopAmbient = false,
        bool isReminderAlertActive = false)
    {
        bool isVerticalEdge = dockEdge is "Left" or "Right";
        int hw = Math.Clamp(handleWidth, 40, 200);
        int ht = Math.Clamp(handleThickness, 4, 16);

        bool isDualActivity = dualActivityEnabled && isMediaPlaying && isStopwatchRunning;
        bool idleShowsMedia = showFullLivePreview && isMediaPlaying;
        bool idleShowsTimer = showFullLivePreview && isStopwatchRunning;
        bool idleDual       = dualActivityEnabled && idleShowsMedia && idleShowsTimer;
        bool idleHasLive    = idleShowsMedia || idleShowsTimer;

        double hoverWidth;
        if (!dynamicSizing)
        {
            hoverWidth = isReminderAlertActive ? 430 : isPowerToast ? 355 : (isVolumeToast || isBrightnessToast) ? 290 : (isMediaToast ? 370 : 300);
        }
        else if (isVolumeToast || isBrightnessToast)
        {
            hoverWidth = 290;
        }
        else if (isPowerToast)
        {
            hoverWidth = 355;
        }
        else if (isReminderAlertActive)
        {
            hoverWidth = 430;
        }
        else if (isMediaToast)
        {
            hoverWidth = 370;
        }
        else if (isDualActivity)
        {
            hoverWidth = 455;
        }
        else if (isMediaPlaying)
        {
            hoverWidth = 375;
        }
        else if (isStopwatchRunning)
        {
            hoverWidth = 315;
        }
        else
        {
            hoverWidth = 275; // minimal clock, date & network badge capsule
        }

        if (hasBluetoothBattery && !isVolumeToast && !isPowerToast && !isBrightnessToast && !isReminderAlertActive)
        {
            hoverWidth += 54;
        }
        if (hasUpcomingReminder && !isMediaPlaying && !isStopwatchRunning && !isVolumeToast && !isPowerToast && !isBrightnessToast && !isMediaToast && !isReminderAlertActive)
        {
            hoverWidth += 92;
        }

        int idleWidth = idleDual ? 230 : (idleHasLive ? 168 : 148);

        return state switch
        {
            NotchState.Idle => (idleHasLive || showDesktopAmbient)
                ? (isVerticalEdge ? (24, idleWidth) : (idleWidth, 24))
                : (isVerticalEdge ? (ht, hw) : (hw, ht)),
            NotchState.CollapsedHover => (hoverWidth, 44),
            NotchState.PeekExpanded   => (680, 412),
            _                         => isVerticalEdge ? (ht, hw) : (hw, ht)
        };
    }

    public const double HoverEdgeGap = 12.0;
    public const double HubEdgeGap   = 4.0;

    public (double Left, double Top) ComputePosition(string dockEdge, double windowWidth, double windowHeight, int monitorIndex = 0)
    {
        var rect = ComputeVisualRect(dockEdge, NotchState.PeekExpanded, windowWidth, windowHeight, monitorIndex, useFloatingOffsets: false);
        return (rect.Left, rect.Top);
    }

    public Rect ComputeVisualRect(
        string dockEdge,
        NotchState state,
        double visualWidth,
        double visualHeight,
        int monitorIndex = 0,
        bool useFloatingOffsets = true)
    {
        double edgeOffset = !useFloatingOffsets
            ? 0.0
            : state switch
            {
                NotchState.CollapsedHover => HoverEdgeGap,
                NotchState.PeekExpanded   => HubEdgeGap,
                _                         => 0.0
            };

        var target = GetTargetMonitor(monitorIndex);
        double workL = target?.WorkLeft   ?? 0.0;
        double workT = target?.WorkTop    ?? SystemParameters.WorkArea.Top;
        double workW = target?.WorkWidth  ?? SystemParameters.PrimaryScreenWidth;
        double workH = target?.WorkHeight ?? SystemParameters.WorkArea.Height;

        double maxW = Math.Max(40.0, workW - 8.0);
        double maxH = Math.Max(8.0, workH - 8.0);
        double w = Math.Min(visualWidth, maxW);
        double h = Math.Min(visualHeight, maxH);

        double left;
        double top;
        switch (dockEdge)
        {
            case "Left":
                left = workL + edgeOffset;
                top  = workT + (workH - h) / 2.0;
                break;
            case "Right":
                left = workL + workW - w - edgeOffset;
                top  = workT + (workH - h) / 2.0;
                break;
            default: // Top
                left = workL + (workW - w) / 2.0;
                top  = workT + edgeOffset;
                break;
        }

        // Clamp safely inside monitor work area
        left = Math.Clamp(left, workL, Math.Max(workL, workL + workW - w));
        top  = Math.Clamp(top,  workT, Math.Max(workT, workT + workH - h));
        return new Rect(left, top, w, h);
    }

    public static Rect ComputeStageRect(Rect startVisual, Rect targetVisual, double overshootPad = 18.0)
    {
        var union = Rect.Union(startVisual, targetVisual);
        union.Inflate(overshootPad, overshootPad);
        return union;
    }

    /// <summary>
    /// Computes one stable monitor-clamped HWND stage rect enclosing Idle, CollapsedHover, and PeekExpanded
    /// plus interior overshoot headroom so state morphs never resize/move the underlying WS_EX_LAYERED HWND.
    /// </summary>
    public Rect ComputeActiveStageRect(string dockEdge, int monitorIndex = 0, double overshootPad = 18.0)
    {
        var target = GetTargetMonitor(monitorIndex);
        double workL = target?.WorkLeft   ?? 0.0;
        double workT = target?.WorkTop    ?? SystemParameters.WorkArea.Top;
        double workW = target?.WorkWidth  ?? SystemParameters.PrimaryScreenWidth;
        double workH = target?.WorkHeight ?? SystemParameters.WorkArea.Height;
        double workR = workL + workW;
        double workB = workT + workH;

        var hubRect   = ComputeVisualRect(dockEdge, NotchState.PeekExpanded,   680, 412, monitorIndex);
        var hoverRect = ComputeVisualRect(dockEdge, NotchState.CollapsedHover, 360,  44, monitorIndex);
        var idleRect  = ComputeVisualRect(dockEdge, NotchState.Idle,           320,  24, monitorIndex);

        var union = Rect.Union(hubRect, Rect.Union(hoverRect, idleRect));

        double padL = dockEdge == "Left"  ? 0.0 : overshootPad;
        double padR = dockEdge == "Right" ? 0.0 : overshootPad;
        double padT = dockEdge == "Top"   ? 0.0 : overshootPad;
        double padB = overshootPad;

        double l = Math.Max(workL, union.Left   - padL);
        double t = Math.Max(workT, union.Top    - padT);
        double r = Math.Min(workR, union.Right  + padR);
        double b = Math.Min(workB, union.Bottom + padB);

        return new Rect(l, t, Math.Max(1.0, r - l), Math.Max(1.0, b - t));
    }

    /// <summary>
    /// Computes the tighter resting HWND bounds when settled in a non-animating state:
    /// In Idle: exact IdlePill rect (~8px thin, zero wasted screen space).
    /// In CollapsedHover: expands just to the monitor edge (12px gutter) so bezel mouse hover stays active.
    /// In PeekExpanded: exact Hub rect + tiny shadow margin (1px).
    /// </summary>
    public Rect ComputeSettledHostRect(string dockEdge, NotchState state, Rect visualRect, int monitorIndex = 0)
    {
        if (state != NotchState.CollapsedHover)
        {
            return visualRect;
        }

        var target = GetTargetMonitor(monitorIndex);
        double workL = target?.WorkLeft   ?? 0.0;
        double workT = target?.WorkTop    ?? SystemParameters.WorkArea.Top;
        double workW = target?.WorkWidth  ?? SystemParameters.PrimaryScreenWidth;
        double workR = workL + workW;

        return dockEdge switch
        {
            "Left"  => new Rect(workL, visualRect.Top, Math.Max(visualRect.Right - workL, visualRect.Width), visualRect.Height),
            "Right" => new Rect(visualRect.Left, visualRect.Top, Math.Max(workR - visualRect.Left, visualRect.Width), visualRect.Height),
            _       => new Rect(visualRect.Left, workT, visualRect.Width, Math.Max(visualRect.Bottom - workT, visualRect.Height))
        };
    }
}
