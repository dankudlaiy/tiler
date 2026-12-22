using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Tiler.Core;
using static Tiler.NativeMethods;

namespace Tiler;

/// <summary>
/// Glides windows to their tiles. Each window is animated on its own thread with blocking
/// SetWindowPos calls, one per display frame: a slow app simply gets fewer frames instead of
/// piling up queued moves and lagging behind the others.
/// </summary>
internal sealed class Animator
{
    // Apps that change DPI or enforce a minimum size adjust themselves right after a move; check once more after that.
    static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(150);

    readonly Dictionary<nint, IMotion> motions = []; // UI thread only
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;

    public int DurationMs { get; set; }

    /// <summary>
    /// A window stayed bigger than its tile (window, tile size, actual size): it has a minimum size
    /// it didn't report. Raised on the UI thread.
    /// </summary>
    public event Action<nint, IntSize, IntSize>? SizeRefused;

    public void Animate(IReadOnlyDictionary<nint, IntRect> targets)
    {
        foreach (var (hwnd, to) in targets)
        {
            if (!IsWindow(hwnd) || IsIconic(hwnd) || IsZoomed(hwnd))
                continue;

            // A window already in motion continues from where it is now, so retargeting stays smooth.
            IntRect? from = null;
            if (motions.Remove(hwnd, out var running) && !running.Finished)
            {
                running.Cancel();
                // One that followed the mouse may not have got where it was sent: look where it really is.
                from = running is Follower ? null : running.Current;
            }
            from ??= WindowOps.VisualRect(hwnd);
            if (from is not { } start || start == to)
                continue;

            if (DurationMs <= 0)
            {
                WindowOps.MoveVisual(hwnd, to);
                continue;
            }

            var window = hwnd;
            var motion = new Motion(hwnd, start, to, DurationMs,
                (tile, actual) => dispatcher.BeginInvoke(() => SizeRefused?.Invoke(window, tile, actual)));
            motions[hwnd] = motion;
            motion.Start();
        }
    }

    /// <summary>
    /// Keeps windows at rectangles that change with every movement of the mouse. Each goes straight to the latest
    /// one as fast as its app can take it; a slow app skips some rather than falling behind.
    /// </summary>
    public void Follow(IReadOnlyDictionary<nint, IntRect> targets)
    {
        foreach (var (hwnd, to) in targets)
        {
            if (!IsWindow(hwnd) || IsIconic(hwnd) || IsZoomed(hwnd))
                continue;
            if (motions.TryGetValue(hwnd, out var running))
            {
                if (running is Follower follower && follower.TryRetarget(to))
                    continue;
                running.Cancel();
            }
            if (WindowOps.VisualRect(hwnd) is not { } start)
                continue;
            var next = new Follower(hwnd, start, to);
            motions[hwnd] = next;
            next.Start();
        }
    }

    /// <summary>Stops animating the window, e.g. because the user grabbed it.</summary>
    public void Cancel(nint hwnd)
    {
        if (motions.Remove(hwnd, out var motion))
            motion.Cancel();
    }

    interface IMotion
    {
        IntRect Current { get; }
        bool Finished { get; }
        void Cancel();
    }

    sealed class Follower(nint hwnd, IntRect start, IntRect to) : IMotion
    {
        /// <summary>With no new target for this long the thread ends.</summary>
        static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(500);

        readonly object sync = new();
        IntRect current = start;
        IntRect target = to;
        bool finished;

        public IntRect Current
        {
            get
            {
                lock (sync)
                    return current;
            }
        }

        public bool Finished
        {
            get
            {
                lock (sync)
                    return finished;
            }
        }

        public void Cancel()
        {
            lock (sync)
            {
                finished = true;
                Monitor.Pulse(sync);
            }
        }

        /// <summary>False when it has stopped following.</summary>
        public bool TryRetarget(IntRect to)
        {
            lock (sync)
            {
                if (finished)
                    return false;
                target = to;
                Monitor.Pulse(sync);
                return true;
            }
        }

        public void Start() => Task.Factory.StartNew(Run, TaskCreationOptions.LongRunning);

        void Run()
        {
            try
            {
                var frame = WindowOps.FrameOf(hwnd);
                while (true)
                {
                    IntRect to;
                    lock (sync)
                    {
                        if (!finished && target == current)
                            Monitor.Wait(sync, Patience);
                        if (finished || target == current)
                            return;
                        to = target;
                    }
                    if (!IsWindow(hwnd) || IsHungAppWindow(hwnd))
                        return;
                    WindowOps.MoveVisual(hwnd, to, frame, async: false);
                    lock (sync)
                        current = to;
                    if (DwmFlush() != 0)
                        Thread.Sleep(8);
                }
            }
            catch (Exception e)
            {
                Log.Error($"Following with 0x{hwnd:X}", e);
            }
            finally
            {
                lock (sync)
                    finished = true;
            }
        }
    }

    /// <param name="refused">Called from the animation thread with the tile and actual size when the window won't shrink to fit.</param>
    sealed class Motion(nint hwnd, IntRect start, IntRect to, int durationMs, Action<IntSize, IntSize> refused) : IMotion
    {
        readonly CancellationTokenSource cancel = new();
        readonly object sync = new();
        readonly IntRect from = start;
        IntRect current = start;

        public IntRect Current
        {
            get
            {
                lock (sync)
                    return current;
            }
        }

        volatile bool finished;

        public bool Finished => finished;

        public void Cancel() => cancel.Cancel();

        public void Start() => Task.Factory.StartNew(Run, TaskCreationOptions.LongRunning);

        void Run()
        {
            try
            {
                // The frame stays the same while the window moves within one monitor.
                var frame = WindowOps.FrameOf(hwnd);
                var clock = Stopwatch.StartNew();
                while (!cancel.IsCancellationRequested)
                {
                    if (!IsWindow(hwnd))
                        return;
                    if (IsHungAppWindow(hwnd))
                    {
                        // Queue the final position; it lands whenever the app wakes up.
                        WindowOps.MoveVisual(hwnd, to);
                        return;
                    }

                    double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / durationMs);
                    var rect = Lerp(from, to, EaseOutCubic(t));
                    lock (sync)
                        current = rect;
                    WindowOps.MoveVisual(hwnd, rect, frame, async: false);
                    if (t >= 1)
                        break;
                    if (DwmFlush() != 0)
                        Thread.Sleep(8);
                }

                if (cancel.Token.WaitHandle.WaitOne(SettleDelay))
                    return;
                if (!IsWindow(hwnd) || IsZoomed(hwnd) || IsIconic(hwnd) || WindowOps.VisualRect(hwnd) == to)
                    return;
                WindowOps.MoveVisual(hwnd, to, async: false);
                if (WindowOps.VisualRect(hwnd) is { } actual && (actual.Width > to.Width || actual.Height > to.Height))
                    refused(new IntSize(to.Width, to.Height), new IntSize(actual.Width, actual.Height));
            }
            catch (Exception e)
            {
                Log.Error($"Animation of 0x{hwnd:X}", e);
            }
            finally
            {
                finished = true;
            }
        }

        static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);

        static IntRect Lerp(IntRect a, IntRect b, double t) => new(
            (int)Math.Round(a.Left + (b.Left - a.Left) * t),
            (int)Math.Round(a.Top + (b.Top - a.Top) * t),
            (int)Math.Round(a.Right + (b.Right - a.Right) * t),
            (int)Math.Round(a.Bottom + (b.Bottom - a.Bottom) * t));
    }
}
