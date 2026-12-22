using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using static Tiler.NativeMethods;

namespace Tiler;

/// <summary>
/// The mouse wheel over a tiled window, taken for resizing it: anywhere on the window with Alt held, or on
/// the empty part of its title bar without. The window itself doesn't get to see it then.
/// Every movement of the mouse waits for the hook, so it lives on a thread that does nothing else.
/// </summary>
internal sealed class MouseWheel : IDisposable
{
    /// <summary>A resized window slides from under the mouse; turns of the wheel this close together still mean it.</summary>
    const int SameTurnMs = 700;
    const int SameTurnPixels = 12;

    /// <summary>How far below the top of a window its title bar can be: further down there's no need to ask.</summary>
    const int TitleBarReach = 64;

    readonly Action<nint, double> handler;
    readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    readonly HookProc callback; // kept in a field so the GC doesn't collect the native callback
    readonly Thread thread;
    readonly ManualResetEventSlim started = new();
    Dispatcher? listener;
    volatile IReadOnlySet<nint> windows = new HashSet<nint>();

    // The last turn; hook thread only.
    nint lastWindow;
    uint lastTime;
    POINT lastPoint;

    /// <param name="handler">Called on the UI thread with the window and the number of notches, positive away from the user.</param>
    public MouseWheel(Action<nint, double> handler)
    {
        this.handler = handler;
        callback = OnMouse;
        thread = new Thread(Listen) { IsBackground = true, Name = "MouseWheel", Priority = ThreadPriority.Highest };
        thread.Start();
        started.Wait();
    }

    /// <summary>The windows the wheel resizes. The set mustn't change once it's given.</summary>
    public IReadOnlySet<nint> Windows
    {
        set => windows = value;
    }

    public void Dispose()
    {
        listener?.InvokeShutdown();
        thread.Join(TimeSpan.FromSeconds(1));
    }

    void Listen()
    {
        nint hook = SetWindowsHookExW(WH_MOUSE_LL, callback, GetModuleHandleW(null), 0);
        if (hook == 0)
            Log.Error("Could not listen to the mouse wheel");
        listener = Dispatcher.CurrentDispatcher;
        started.Set();
        Dispatcher.Run();
        if (hook != 0)
            UnhookWindowsHookEx(hook);
    }

    nint OnMouse(int code, nint message, nint data)
    {
        if (code == 0 && message == WM_MOUSEWHEEL)
        {
            // An exception escaping into native code would take the whole process down.
            try
            {
                if (Take(Marshal.PtrToStructure<MSLLHOOKSTRUCT>(data)))
                    return 1;
            }
            catch (Exception e)
            {
                Log.Error("Mouse wheel", e);
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    bool Take(MSLLHOOKSTRUCT mouse)
    {
        var windows = this.windows;
        if (windows.Count == 0 || WindowOps.IsKeyDown(VK_CONTROL) || WindowOps.IsKeyDown(VK_SHIFT) || WindowOps.IsKeyDown(VK_LBUTTON))
            return false;
        bool alt = WindowOps.IsKeyDown(VK_MENU);
        bool sameTurn = unchecked(mouse.time - lastTime) < SameTurnMs
            && Math.Abs(mouse.pt.X - lastPoint.X) <= SameTurnPixels && Math.Abs(mouse.pt.Y - lastPoint.Y) <= SameTurnPixels
            && windows.Contains(lastWindow);
        nint window = sameTurn ? lastWindow : GetAncestor(WindowFromPoint(mouse.pt), GA_ROOT);
        if (!sameTurn && (!windows.Contains(window) || !alt && !IsOnTitleBar(window, mouse.pt)))
        {
            lastWindow = 0;
            return false;
        }

        lastWindow = window;
        lastTime = mouse.time;
        lastPoint = mouse.pt;
        if (alt)
        {
            // An app that saw Alt go down and up with nothing in between opens its menu. A key that means nothing prevents that.
            keybd_event(VK_NONE, 0, 0, 0);
            keybd_event(VK_NONE, 0, KEYEVENTF_KEYUP, 0);
        }
        double notches = (short)(mouse.mouseData >> 16) / 120.0;
        ui.BeginInvoke(DispatcherPriority.Normal, () => handler(window, notches));
        return true;
    }

    /// <summary>On the part of the title bar that moves the window: not on its buttons, nor on tabs a browser put there.</summary>
    static bool IsOnTitleBar(nint window, POINT point)
    {
        if (WindowOps.VisualRect(window) is not { } rect || point.Y - rect.Top > TitleBarReach * Math.Max(96, GetDpiForWindow(window)) / 96)
            return false;
        nint position = (point.Y << 16) | (point.X & 0xFFFF);
        return SendMessageTimeoutW(window, WM_NCHITTEST, 0, position, SMTO_ABORTIFHUNG, 30, out var hit) != 0 && hit == HTCAPTION;
    }
}
