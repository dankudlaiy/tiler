using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Tiler;

/// <summary>
/// Which virtual desktop a window is on, and which one is shown. Windows on the other desktops are cloaked;
/// Tiler keeps them in their desktop's layout instead of taking them out.
/// Everything returns null when the shell doesn't answer, and Tiler then treats all windows as on one desktop.
/// </summary>
internal static class VirtualDesktops
{
    static readonly Lazy<IVirtualDesktopManager?> Manager = new(() =>
    {
        try
        {
            return (IVirtualDesktopManager?)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a"))!);
        }
        catch (Exception e)
        {
            Log.Error("Virtual desktops unavailable", e);
            return null;
        }
    });

    /// <summary>The desktop the window belongs to; null for one that belongs to none (pinned to all, or not managed).</summary>
    public static Guid? DesktopOf(nint hwnd)
    {
        try
        {
            if (Manager.Value is { } manager && manager.GetWindowDesktopId(hwnd, out var id) == 0 && id != Guid.Empty)
                return id;
        }
        catch (Exception)
        {
        }
        return null;
    }

    /// <summary>False only when the window is known to be on a desktop that isn't shown.</summary>
    public static bool IsOnCurrent(nint hwnd)
    {
        try
        {
            if (Manager.Value is { } manager && manager.IsWindowOnCurrentVirtualDesktop(hwnd, out bool onCurrent) == 0)
                return onCurrent;
        }
        catch (Exception)
        {
        }
        return true;
    }

    /// <summary>
    /// The desktop shown now. Explorer keeps it in the registry once there's more than one: Windows 11 per user,
    /// Windows 10 per logon session. Failing that, the active window's desktop, and failing that (the taskbar
    /// is active, say) the last one known, so that windows don't end up split between two layouts.
    /// </summary>
    public static Guid Current()
    {
        const string explorer = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer";
        foreach (var key in new[] { $@"{explorer}\VirtualDesktops", $@"{explorer}\SessionInfo\{SessionId}\VirtualDesktops" })
        {
            if (Registry.GetValue(key, "CurrentVirtualDesktop", null) is byte[] { Length: 16 } bytes)
                return (last = new Guid(bytes)).Value;
        }
        if (DesktopOf(NativeMethods.GetForegroundWindow()) is { } active)
            last = active;
        return last ?? Guid.Empty;
    }

    /// <summary>Seen on a window of the current desktop: the fallback for when nothing else tells.</summary>
    public static void Seen(nint hwnd)
    {
        if (last == null && DesktopOf(hwnd) is { } desktop)
            last = desktop;
    }

    static Guid? last;

    static readonly int SessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;

    [ComImport]
    [Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVirtualDesktopManager
    {
        [PreserveSig]
        int IsWindowOnCurrentVirtualDesktop(nint topLevelWindow, [MarshalAs(UnmanagedType.Bool)] out bool onCurrentDesktop);

        [PreserveSig]
        int GetWindowDesktopId(nint topLevelWindow, out Guid desktopId);

        [PreserveSig]
        int MoveWindowToDesktop(nint topLevelWindow, ref Guid desktopId);
    }
}
