using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Threading;
using static Tiler.NativeMethods;

namespace Tiler;

/// <summary>
/// Listens for what happens to windows on a thread of its own and passes it on to the UI thread, in order.
/// Listening on the UI thread itself doesn't work well: Windows calls back from inside the wait for the next message,
/// and work the callback queues for later doesn't end that wait. A dropped window then hung in the air
/// until something else, a second or more later, happened to wake the thread.
/// </summary>
internal sealed class WinEvents : IDisposable
{
    readonly (uint Min, uint Max)[] ranges;
    readonly Action<uint, nint> handler;
    readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    readonly WinEventDelegate callback; // kept in a field so the GC doesn't collect the native callback
    readonly Thread thread;
    readonly ManualResetEventSlim started = new();
    readonly object sync = new();
    List<(uint Type, nint Window)> pending = [];
    Dispatcher? listener;
    bool disposed; // UI thread only

    /// <param name="ranges">First and last event of each range to listen for.</param>
    /// <param name="handler">Called on the UI thread with the event and the window; must not throw.</param>
    public WinEvents((uint Min, uint Max)[] ranges, Action<uint, nint> handler)
    {
        this.ranges = ranges;
        this.handler = handler;
        callback = OnEvent;
        thread = new Thread(Listen) { IsBackground = true, Name = "WinEvents" };
        thread.Start();
        // Whoever looks at the windows after this can rely on hearing about every later change.
        started.Wait();
    }

    public void Dispose()
    {
        disposed = true;
        listener?.InvokeShutdown();
        thread.Join(TimeSpan.FromSeconds(1));
    }

    void Listen()
    {
        // Hooks belong to the thread that set them: it gets the calls, and only it can remove them.
        var hooks = new List<nint>();
        foreach (var (min, max) in ranges)
        {
            var hook = SetWinEventHook(min, max, 0, callback, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (hook == 0)
                Log.Error($"SetWinEventHook 0x{min:X} failed");
            else
                hooks.Add(hook);
        }
        listener = Dispatcher.CurrentDispatcher;
        started.Set();
        Dispatcher.Run();
        foreach (var hook in hooks)
            UnhookWinEvent(hook);
    }

    void OnEvent(nint hook, uint type, nint hwnd, int idObject, int idChild, uint eventThread, uint time)
    {
        // Every move of the mouse and the caret comes through here too; they aren't windows.
        if (hwnd == 0 || idObject != OBJID_WINDOW || idChild != CHILDID_SELF)
            return;
        lock (sync)
        {
            // The handler looks at how the window is now, so the same event twice in a row says nothing new.
            if (pending.Count > 0 && pending[^1] == (type, hwnd))
                return;
            pending.Add((type, hwnd));
            if (pending.Count > 1)
                return;
        }
        ui.BeginInvoke(DispatcherPriority.Normal, Deliver);
    }

    void Deliver()
    {
        List<(uint Type, nint Window)> events;
        lock (sync)
        {
            events = pending;
            pending = [];
        }
        foreach (var (type, hwnd) in events)
        {
            if (disposed)
                return;
            handler(type, hwnd);
        }
    }
}
