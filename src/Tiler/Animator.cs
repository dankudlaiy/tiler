using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using Tiler.Core;
using static Tiler.NativeMethods;

namespace Tiler;

/// <summary>
/// Glides windows to their tiles. Apps can't keep up with a new size on every frame: they stutter, each at its own
/// pace, and show themselves half painted. So what moves are live pictures of the windows, in a
/// <see cref="Scene"/> over the real ones, and each real window is resized once or twice behind it.
/// </summary>
internal sealed class Animator : IDisposable
{
    /// <summary>The springs have all but arrived after this many of their time constants.</summary>
    const double SettledAfter = 8;

    /// <summary>A window growing after the mouse gets this much more than it needs, so as not to be resized for every pixel.</summary>
    const int Spare = 64;

    /// <summary>How long to wait for a slow app to take its size before showing it as it is.</summary>
    const long PatienceMs = 300;

    /// <summary>
    /// A window this long without the size it was asked to take won't take it, or not soon: its picture is no longer
    /// stretched to where the window should be.
    /// </summary>
    const long StretchMs = 120;

    /// <summary>Terminals grow by whole characters and stop a little short of their tiles; that's not a refusal.</summary>
    public const int ShortOfTile = 48;

    /// <summary>The mouse is held still, or whoever moved the windows is gone: finish up.</summary>
    const long FollowPatienceMs = 1000;

    // Apps that change DPI or enforce a minimum size adjust themselves right after a move; check once more after that.
    const long SettleMs = 150;

    readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly object sync = new();
    readonly Dictionary<nint, Glide> glides = [];
    readonly List<Settling> settling = [];
    readonly Thread thread;
    bool stale; // the scene has to be set up anew
    bool stopping;

    public Animator()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "Animator" };
        thread.Start();
    }

    public int DurationMs { get; set; }

    /// <summary>
    /// A window stayed bigger than its tile, or much smaller (window, tile size, actual size): it has a minimum
    /// or maximum size it didn't report. Raised on the UI thread.
    /// </summary>
    public event Action<nint, IntSize, IntSize>? SizeRefused;

    /// <summary>Glides the windows there. One already on its way turns toward the new place without losing its speed.</summary>
    public void Animate(IReadOnlyDictionary<nint, IntRect> targets) => Move(targets, follow: false);

    /// <summary>Puts the windows at rectangles that change with every movement of the mouse, with no delay.</summary>
    public void Follow(IReadOnlyDictionary<nint, IntRect> targets) => Move(targets, follow: true);

    void Move(IReadOnlyDictionary<nint, IntRect> targets, bool follow)
    {
        lock (sync)
        {
            foreach (var (hwnd, to) in targets)
            {
                if (!IsWindow(hwnd) || IsIconic(hwnd) || IsZoomed(hwnd))
                    continue;
                if (!glides.TryGetValue(hwnd, out var glide))
                {
                    if (WindowOps.VisualRect(hwnd) is not { } now || now == to)
                        continue;
                    if (DurationMs <= 0 && !follow)
                    {
                        WindowOps.MoveVisual(hwnd, to);
                        settling.Add(new Settling(hwnd, to, clock.ElapsedMilliseconds + SettleMs, false));
                        continue;
                    }
                    if (WindowOps.FrameOf(hwnd) is not { } frame)
                        continue;
                    glides[hwnd] = glide = new Glide(hwnd, now, frame);
                    stale = true;
                }
                settling.RemoveAll(s => s.Window == hwnd);
                glide.Turn(to, follow, clock.ElapsedMilliseconds);
            }
            Monitor.Pulse(sync);
        }
    }

    /// <summary>Stops moving the window, e.g. because the user grabbed it.</summary>
    public void Cancel(nint hwnd)
    {
        lock (sync)
        {
            settling.RemoveAll(s => s.Window == hwnd);
            if (glides.Remove(hwnd))
                stale = true;
        }
    }

    /// <summary>Another window came to the front, perhaps over the scene.</summary>
    public void Restack()
    {
        lock (sync)
            stale |= glides.Count > 0;
    }

    /// <summary>Windows still on their way are put where they were going.</summary>
    public void Dispose()
    {
        lock (sync)
        {
            stopping = true;
            Monitor.Pulse(sync);
        }
        thread.Join(TimeSpan.FromSeconds(1));
    }

    void Run()
    {
        using var scene = new Scene();
        double last = 0;
        while (true)
        {
            try
            {
                List<Glide> moving;
                bool rebuild;
                lock (sync)
                {
                    if (glides.Count == 0 && !stopping)
                    {
                        scene.Hide();
                        if (settling.Count == 0)
                            Monitor.Wait(sync);
                        else
                            Monitor.Wait(sync, (int)Math.Clamp(settling.Min(s => s.Due) - clock.ElapsedMilliseconds, 1, SettleMs));
                        last = clock.Elapsed.TotalSeconds;
                    }
                    if (stopping)
                    {
                        foreach (var glide in glides.Values)
                            WindowOps.MoveVisual(glide.Window, glide.Target, glide.Frame);
                        return;
                    }
                    // Closed, minimized or maximized on the way: it's not going to its tile any more.
                    foreach (var gone in glides.Keys.Where(w => !IsWindow(w) || IsIconic(w) || IsZoomed(w)).ToList())
                    {
                        glides.Remove(gone);
                        stale = true;
                    }
                    moving = [.. glides.Values];
                    rebuild = stale;
                    stale = false;
                }
                CheckSettled();
                if (moving.Count == 0)
                    continue;

                double now = clock.Elapsed.TotalSeconds;
                double step = Math.Min(now - last, 0.05);
                last = now;
                lock (sync)
                {
                    foreach (var glide in moving)
                        glide.Advance(step, SettledAfter * 1000 / Math.Max(1, DurationMs), clock.ElapsedMilliseconds);
                }
                if (rebuild)
                    scene.Set(moving);
                scene.Draw(moving);
                if (DwmFlush() != 0)
                    Thread.Sleep(8);
                // Only now that the pictures are up may the windows behind them change.
                foreach (var glide in moving)
                    Resize(glide);
                Finish(moving);
            }
            catch (Exception e)
            {
                Log.Error("Animation", e);
                // Don't leave pictures of windows in front of the windows.
                lock (sync)
                {
                    foreach (var glide in glides.Values)
                        WindowOps.MoveVisual(glide.Window, glide.Target);
                    glides.Clear();
                }
            }
        }
    }

    /// <summary>
    /// Gives the real window a size only when it's needed: at once when it has to grow, since the picture can show
    /// a part of a larger window but not more than there is, and at the end when it shrinks.
    /// </summary>
    void Resize(Glide glide)
    {
        if (glide.Actual() is not { } actual)
            return;
        long now = clock.ElapsedMilliseconds;
        IntRect target, shown;
        bool follow, arrived;
        lock (sync)
            (target, shown, follow, arrived) = (glide.Target, glide.Shown, glide.Follow, glide.Arrived);

        glide.Lagging = glide.Asked is { } last && last != actual && now - glide.AskedAt >= StretchMs;
        // One size at a time: a slow app would fall behind by all those it hasn't got to yet.
        if (glide.Asked is { } asked && asked != actual && now - glide.AskedAt < PatienceMs && !(arrived && asked != target))
            return;

        IntRect wanted;
        if (arrived || !follow && target.Width >= actual.Width && target.Height >= actual.Height)
        {
            wanted = target;
        }
        else
        {
            int width = Math.Max(shown.Width, target.Width), height = Math.Max(shown.Height, target.Height);
            if (width <= actual.Width && height <= actual.Height)
                return;
            int spare = follow ? Spare : 0;
            width = width > actual.Width ? width + spare : actual.Width;
            height = height > actual.Height ? height + spare : actual.Height;
            wanted = IntRect.FromSize(Math.Min(target.Left, actual.Left), Math.Min(target.Top, actual.Top), width, height);
        }
        if (wanted == actual || wanted == glide.Asked && now - glide.AskedAt < PatienceMs)
            return;
        glide.Asked = wanted;
        glide.AskedAt = now;
        WindowOps.MoveVisual(glide.Window, wanted, glide.Frame);
    }

    /// <summary>The pictures go away all together, once every window is where its picture is.</summary>
    void Finish(List<Glide> moving)
    {
        long now = clock.ElapsedMilliseconds;
        lock (sync)
        {
            if (stale || moving.Count != glides.Count)
                return;
            foreach (var glide in moving)
            {
                if (!IsWindow(glide.Window))
                    continue;
                if (!glide.Arrived || glide.Actual() != glide.Target && now - glide.ArrivedAt < PatienceMs)
                    return;
            }
            foreach (var glide in moving)
                settling.Add(new Settling(glide.Window, glide.Target, now + SettleMs, false));
            glides.Clear();
        }
    }

    void CheckSettled()
    {
        long now = clock.ElapsedMilliseconds;
        List<Settling> due;
        lock (sync)
        {
            due = settling.Where(s => s.Due <= now).ToList();
            settling.RemoveAll(s => s.Due <= now);
        }
        foreach (var (hwnd, to, _, again) in due)
        {
            if (!IsWindow(hwnd) || IsZoomed(hwnd) || IsIconic(hwnd) || WindowOps.VisualRect(hwnd) is not { } actual || actual == to)
                continue;
            if (!again)
            {
                WindowOps.MoveVisual(hwnd, to);
                lock (sync)
                    settling.Add(new Settling(hwnd, to, now + SettleMs, true));
            }
            // One that's only slow to answer may still take the size.
            else if (actual.Width > to.Width || actual.Height > to.Height
                || (actual.Width < to.Width - ShortOfTile || actual.Height < to.Height - ShortOfTile) && WindowOps.Responds(hwnd))
            {
                ui.BeginInvoke(() => SizeRefused?.Invoke(hwnd, new IntSize(to.Width, to.Height), new IntSize(actual.Width, actual.Height)));
            }
        }
    }

    readonly record struct Settling(nint Window, IntRect Target, long Due, bool Again);

    /// <summary>A window on its way: each edge is pulled to its place by a spring that doesn't overshoot.</summary>
    internal sealed class Glide(nint window, IntRect start, Frame frame)
    {
        readonly double[] edges = [start.Left, start.Top, start.Right, start.Bottom];
        readonly double[] speeds = new double[4];
        long turnedAt;

        public nint Window { get; } = window;
        public Frame Frame { get; } = frame;
        public IntRect Target { get; private set; } = start;
        public bool Follow { get; private set; }
        public bool Arrived { get; private set; }
        public long ArrivedAt { get; private set; }

        /// <summary>What was last asked of the real window, and when.</summary>
        public IntRect? Asked { get; set; }
        public long AskedAt { get; set; }

        /// <summary>The real window doesn't take the size it was asked to.</summary>
        public bool Lagging { get; set; }

        public IntRect Shown => new((int)Math.Round(edges[0]), (int)Math.Round(edges[1]), (int)Math.Round(edges[2]), (int)Math.Round(edges[3]));

        /// <summary>
        /// Where the real window is. Asking for its visible frame can wait for the next frame of the screen,
        /// so that's done only once, and the frame is taken off its outer rectangle, which comes at once.
        /// </summary>
        public IntRect? Actual() => WindowOps.WindowRect(Window) is { } r
            ? new IntRect(r.Left + Frame.Left, r.Top + Frame.Top, r.Right - Frame.Right, r.Bottom - Frame.Bottom)
            : null;

        public void Turn(IntRect to, bool follow, long now)
        {
            if (to != Target || follow)
                Arrived = false;
            Target = to;
            Follow = follow;
            turnedAt = now;
        }

        /// <param name="pull">How stiff the springs are, in 1/s.</param>
        public void Advance(double seconds, double pull, long now)
        {
            if (Follow && now - turnedAt > FollowPatienceMs)
                Follow = false;
            if (Arrived)
                return;
            ReadOnlySpan<int> goal = [Target.Left, Target.Top, Target.Right, Target.Bottom];
            bool there = true;
            double fade = Math.Exp(-pull * seconds);
            for (int i = 0; i < 4; i++)
            {
                if (Follow)
                {
                    (edges[i], speeds[i]) = (goal[i], 0);
                    continue;
                }
                double away = edges[i] - goal[i];
                double push = speeds[i] + pull * away;
                edges[i] = goal[i] + (away + push * seconds) * fade;
                speeds[i] = (speeds[i] - pull * push * seconds) * fade;
                there &= Math.Abs(edges[i] - goal[i]) < 0.5 && Math.Abs(speeds[i]) < 60;
            }
            if (Follow || !there)
                return;
            for (int i = 0; i < 4; i++)
                (edges[i], speeds[i]) = (goal[i], 0);
            Arrived = true;
            ArrivedAt = now;
        }
    }
}
