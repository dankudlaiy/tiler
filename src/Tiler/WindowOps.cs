using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Tiler.Core;
using static Tiler.NativeMethods;

namespace Tiler;

internal static class WindowOps
{
    // Shell surfaces that look like ordinary resizable windows but must never be tiled.
    static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "NotifyIconOverflowWindow",
        "MultitaskingViewFrame",
        "ForegroundStaging",
    };

    public static readonly uint OwnProcessId = (uint)Environment.ProcessId;

    /// <summary>Development aid: when set, only windows whose title starts with it are tiled.</summary>
    public static string? TitleFilter { get; set; }

    /// <summary>Programs whose windows are never tiled, by exe file name.</summary>
    public static HashSet<string> IgnoredApps { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Asked on every move of every window, so looked up once per window.
    static readonly Dictionary<nint, string?> exePaths = [];

    /// <summary>The frame the user sees, without the invisible resize borders of Windows 10/11.</summary>
    public static IntRect? VisualRect(nint hwnd)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, Marshal.SizeOf<RECT>()) == 0)
            return ToRect(r);
        return WindowRect(hwnd);
    }

    public static IntRect? WindowRect(nint hwnd) => GetWindowRect(hwnd, out RECT r) ? ToRect(r) : null;

    /// <summary>Cloaked windows are "visible" but not shown: other virtual desktops, suspended UWP apps.</summary>
    public static bool IsCloaked(nint hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    public static uint ProcessId(nint hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid;
    }

    public static string ClassName(nint hwnd)
    {
        var sb = new StringBuilder(256);
        GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string Title(nint hwnd)
    {
        var sb = new StringBuilder(256);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>
    /// What a window is, in terms that outlive its handle: the program and the window class, plus the title,
    /// which tells apart windows of the same app while it still matches.
    /// </summary>
    public static (string App, string Title) Key(nint hwnd) => ($"{ExePath(hwnd) ?? "?"}|{StableClass(ClassName(hwnd))}", Title(hwnd));

    /// <summary>
    /// The part of a window class name that stays the same from one run of the app to the next. WinForms and WPF
    /// make theirs up anew each time: "WindowsForms10.Window.8.app.0.3968d8d_r10_ad1", "HwndWrapper[App;;guid]".
    /// </summary>
    public static string StableClass(string name)
    {
        if (WinFormsClass.Match(name) is { Success: true } winForms)
            return winForms.Groups[1].Value;
        if (WpfClass.Match(name) is { Success: true } wpf)
            return $"HwndWrapper[{wpf.Groups[1].Value}]";
        return name;
    }

    static readonly Regex WinFormsClass = new(@"^(WindowsForms10\.[^.]+\.[^.]+)\.app\.", RegexOptions.Compiled);
    static readonly Regex WpfClass = new(@"^HwndWrapper\[([^;\]]*);", RegexOptions.Compiled);

    public static string? ExePath(nint hwnd)
    {
        if (!exePaths.TryGetValue(hwnd, out var path))
        {
            path = ExePath(ProcessId(hwnd));
            exePaths[hwnd] = path;
        }
        return path;
    }

    public static string? ExeName(nint hwnd) => ExePath(hwnd) is { } path ? Path.GetFileName(path) : null;

    /// <summary>The window is gone; its handle may be reused by another program.</summary>
    public static void Forget(nint hwnd) => exePaths.Remove(hwnd);

    static string? ExePath(uint processId)
    {
        nint process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (process == 0)
            return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageNameW(process, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    public static string Describe(nint hwnd) => $"0x{hwnd:X} [{ClassName(hwnd)}] \"{Title(hwnd)}\"";

    /// <summary>
    /// Ordinary resizable top-level windows only: no maximized or fullscreen windows,
    /// dialogs, tool windows, always-on-top windows, popups or shell surfaces.
    /// </summary>
    /// <param name="allowMaximized">Accept a maximized window: dragging it restores it.</param>
    /// <param name="ignoredApps">Leave out the windows of <see cref="IgnoredApps"/>.</param>
    /// <param name="otherDesktops">Accept windows cloaked because they're on another virtual desktop.</param>
    public static bool IsTileable(nint hwnd, bool allowMaximized = false, bool ignoredApps = true, bool otherDesktops = false)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;
        if (!allowMaximized && IsZoomed(hwnd))
            return false;
        if (GetAncestor(hwnd, GA_ROOT) != hwnd || ProcessId(hwnd) == OwnProcessId)
            return false;

        long style = GetWindowLong(hwnd, GWL_STYLE);
        long exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        if ((style & WS_CHILD) != 0 || (style & WS_THICKFRAME) == 0)
            return false;
        // Always-on-top windows are picture-in-picture players, widgets and the like: they float.
        if ((exStyle & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST)) != 0)
            return false;
        // Owned windows are usually dialogs; the ones that can maximize are real app windows.
        if (GetWindow(hwnd, GW_OWNER) != 0 && (style & WS_MAXIMIZEBOX) == 0)
            return false;
        if (IgnoredClasses.Contains(ClassName(hwnd)))
            return false;
        if (IsCloaked(hwnd) && !(otherDesktops && !VirtualDesktops.IsOnCurrent(hwnd)))
            return false;
        if (TitleFilter != null && !Title(hwnd).StartsWith(TitleFilter, StringComparison.Ordinal))
            return false;
        if (ignoredApps && IgnoredApps.Count > 0 && ExeName(hwnd) is { } exe && IgnoredApps.Contains(exe))
            return false;

        // On a monitor without a taskbar a maximized window covers all of it, but it isn't fullscreen.
        return VisualRect(hwnd) is { IsEmpty: false } rect && (IsZoomed(hwnd) || !CoversMonitor(hwnd, rect));
    }

    static readonly bool CanTellArranged = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362);

    /// <summary>Snapped by Windows to a part of the screen, with Win+arrows, say. Always false before Windows 10 1903.</summary>
    public static bool IsArranged(nint hwnd) => CanTellArranged && IsWindowArranged(hwnd);

    /// <summary>
    /// A window that hides everything under it on its monitor: maximized or fullscreen, shown and opaque.
    /// Overlays drawn over the whole screen (click-through, tool windows) don't count.
    /// </summary>
    public static bool IsCover(nint hwnd, out nint monitor)
    {
        monitor = 0;
        if (hwnd == 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd) || GetAncestor(hwnd, GA_ROOT) != hwnd || ProcessId(hwnd) == OwnProcessId)
            return false;
        if ((GetWindowLong(hwnd, GWL_EXSTYLE) & (WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0)
            return false;
        if (IsCloaked(hwnd) || IgnoredClasses.Contains(ClassName(hwnd)))
            return false;
        if (TitleFilter != null && !Title(hwnd).StartsWith(TitleFilter, StringComparison.Ordinal))
            return false;
        if (!IsZoomed(hwnd) && !(VisualRect(hwnd) is { IsEmpty: false } rect && CoversMonitor(hwnd, rect)))
            return false;
        monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        return true;
    }

    static bool CoversMonitor(nint hwnd, IntRect rect)
    {
        if (MonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)) is not { } info)
            return false;
        var monitor = ToRect(info.rcMonitor);
        return rect.Left <= monitor.Left && rect.Top <= monitor.Top && rect.Right >= monitor.Right && rect.Bottom >= monitor.Bottom;
    }

    public static nint MonitorAt(IntPoint p) => MonitorFromPoint(new POINT { X = p.X, Y = p.Y }, MONITOR_DEFAULTTONEAREST);

    /// <summary>The whole monitor.</summary>
    public static IntRect MonitorRect(nint monitor) => MonitorInfo(monitor) is { } info ? ToRect(info.rcMonitor) : default;

    /// <summary>
    /// What to put a window after for it to be right above <paramref name="hwnd"/>, itself not always on top.
    /// Windows takes only the window to go below, and below an always-on-top one a window would become one too.
    /// </summary>
    /// <param name="own">The windows being placed, which don't count.</param>
    public static nint JustAbove(nint hwnd, Func<nint, bool> own)
    {
        nint above = GetWindow(hwnd, GW_HWNDPREV);
        while (above != 0 && own(above))
            above = GetWindow(above, GW_HWNDPREV);
        return above == 0 || (GetWindowLong(above, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0 ? HWND_TOP : above;
    }

    /// <summary>The monitor without the taskbar and docked app bars.</summary>
    public static IntRect WorkArea(nint monitor) => MonitorInfo(monitor) is { } info ? ToRect(info.rcWork) : default;

    static MONITORINFO? MonitorInfo(nint monitor)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        return GetMonitorInfoW(monitor, ref info) ? info : null;
    }

    /// <summary>The monitor's scale: 1 at 96 DPI.</summary>
    public static double Scale(nint monitor) =>
        GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1;

    public static IntPoint Center(IntRect r) => new(r.Left + r.Width / 2, r.Top + r.Height / 2);

    /// <summary>
    /// The visible sizes the window accepts, from WM_GETMINMAXINFO. Null when the window doesn't answer in time.
    /// </summary>
    public static SizeLimits? SizeLimitsOf(nint hwnd)
    {
        // Pre-filled with the system defaults, as Windows does itself: apps usually adjust only the fields they care about.
        var info = new MINMAXINFO
        {
            ptMinTrackSize = new POINT { X = GetSystemMetrics(SM_CXMINTRACK), Y = GetSystemMetrics(SM_CYMINTRACK) },
            ptMaxTrackSize = new POINT { X = GetSystemMetrics(SM_CXMAXTRACK), Y = GetSystemMetrics(SM_CYMAXTRACK) },
        };
        // SMTO_BLOCK: don't dispatch other messages (and so our own WinEvent callbacks) while waiting.
        if (SendMessageTimeoutW(hwnd, WM_GETMINMAXINFO, 0, ref info, SMTO_BLOCK | SMTO_ABORTIFHUNG, 100, out _) == 0)
            return null;
        if (FrameOf(hwnd) is not { } frame)
            return null;

        // A DPI-unaware app answers in its own 96-DPI pixels; Windows only scales it when it sends the message itself.
        double scale = 1;
        uint windowDpi = GetDpiForWindow(hwnd);
        if (windowDpi > 0 && GetDpiForMonitor(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), MDT_EFFECTIVE_DPI, out uint monitorDpi, out _) == 0)
            scale = monitorDpi / (double)windowDpi;

        // The track size is the whole window rect; the tile is the visible frame.
        int Visible(int outer, int borders) => outer >= Unlimited ? int.MaxValue : Math.Max(0, (int)Math.Ceiling(outer * scale) - borders);
        int across = frame.Left + frame.Right, down = frame.Top + frame.Bottom;
        var min = new IntSize(Visible(info.ptMinTrackSize.X, across), Visible(info.ptMinTrackSize.Y, down));
        var max = new IntSize(Visible(info.ptMaxTrackSize.X, across), Visible(info.ptMaxTrackSize.Y, down));
        return new SizeLimits(min, new IntSize(Math.Max(min.Width, max.Width), Math.Max(min.Height, max.Height)));
    }

    /// <summary>Apps without a largest size say so with some huge number; screens don't get that large.</summary>
    const int Unlimited = 30000;

    /// <summary>
    /// The window has the frame of a resizable one but takes only one size, like Explorer's progress of copying or deleting.
    /// Such windows are small and don't stay long: they're dialogs in all but name.
    /// </summary>
    public static bool IsFixedSize(nint hwnd) => SizeLimitsOf(hwnd) is { } limits && limits.Min == limits.Max;

    /// <summary>How far the window rect extends past the visible frame on each side (the invisible resize borders).</summary>
    public static Frame? FrameOf(nint hwnd)
    {
        if (WindowRect(hwnd) is not { } outer || VisualRect(hwnd) is not { } inner)
            return null;
        return new Frame(inner.Left - outer.Left, inner.Top - outer.Top, outer.Right - inner.Right, outer.Bottom - inner.Bottom);
    }

    /// <summary>Places the window so that its visible frame matches <paramref name="visual"/>.</summary>
    /// <param name="frame">Borders measured beforehand; animations pass them to skip measuring on every frame.</param>
    /// <param name="async">Don't wait for the window to process the move, so a hung app can't block the caller.</param>
    public static void MoveVisual(nint hwnd, IntRect visual, Frame? frame = null, bool async = true)
    {
        if ((frame ?? FrameOf(hwnd)) is not { } f)
            return;
        uint flags = SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | (async ? SWP_ASYNCWINDOWPOS : 0);
        SetWindowPos(hwnd, 0, visual.Left - f.Left, visual.Top - f.Top, visual.Width + f.Left + f.Right, visual.Height + f.Top + f.Bottom, flags);
    }

    /// <summary>The window has got to everything asked of it so far.</summary>
    public static bool Responds(nint hwnd) => SendMessageTimeoutW(hwnd, WM_NULL, 0, 0, SMTO_BLOCK | SMTO_ABORTIFHUNG, 200, out _) != 0;

    public static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    public static IntPoint CursorPos() => GetCursorPos(out POINT p) ? new IntPoint(p.X, p.Y) : default;

    static IntRect ToRect(RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);
}

/// <summary>The least and the most a window can be resized to; int.MaxValue for no limit.</summary>
internal readonly record struct SizeLimits(IntSize Min, IntSize Max)
{
    public static readonly SizeLimits None = new(default, new IntSize(int.MaxValue, int.MaxValue));
}

internal readonly record struct Frame(int Left, int Top, int Right, int Bottom);
