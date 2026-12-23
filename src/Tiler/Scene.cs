using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Tiler.Core;
using static Tiler.NativeMethods;

namespace Tiler;

/// <summary>
/// A picture of the screen, put together by the video card from live pictures of the windows on it, that covers
/// the real windows while they are moved and resized. It sits right above the highest window that moves: what's over
/// that one stays as it is, and what's under it, down to the wallpaper, is in the picture. The mouse goes through it.
/// Everything here belongs to the thread that made it.
/// </summary>
internal sealed class Scene : IDisposable
{
    readonly nint host;
    readonly List<Picture> pictures = [];
    bool shown;

    public Scene()
    {
        host = CreateWindowExW((uint)(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE), "Static", "Tiler scene",
            (uint)WS_POPUP, 0, 0, 1, 1, 0, 0, GetModuleHandleW(null), 0);
        if (host == 0)
        {
            Log.Error("Could not make the window for animations");
            return;
        }
        SetLayeredWindowAttributes(host, 0, 255, LWA_ALPHA);
        // Cloaked, it's all there but not on screen, so it can be shown and hidden between two frames.
        Cloak(true);
        ShowWindow(host, SW_SHOWNOACTIVATE);
    }

    /// <summary>Takes in the windows as they are now.</summary>
    public void Set(List<Animator.Glide> moving)
    {
        PumpMessages();
        Clear();
        var order = new List<nint>();
        EnumWindows((hwnd, _) =>
        {
            order.Add(hwnd);
            return true;
        }, 0);
        int front = order.FindIndex(w => moving.Any(g => g.Window == w));
        if (host == 0 || front < 0)
        {
            Hide();
            return;
        }

        var area = AreaOf(moving);
        SetWindowPos(host, WindowOps.JustAbove(order[front], w => w == host), area.Left, area.Top, area.Width, area.Height, SWP_NOACTIVATE);
        // From the wallpaper up: later pictures are drawn over earlier ones.
        foreach (var hwnd in order.Skip(front).Reverse())
        {
            if (hwnd == host || !IsWindowVisible(hwnd) || IsIconic(hwnd) || WindowOps.IsCloaked(hwnd)
                || WindowOps.VisualRect(hwnd) is not { IsEmpty: false } rect || !Overlap(rect, area) && !moving.Any(g => g.Window == hwnd))
                continue;
            if (DwmRegisterThumbnail(host, hwnd, out nint thumbnail) == 0)
                pictures.Add(new Picture(hwnd, thumbnail));
        }
        origin = new IntPoint(area.Left, area.Top);
    }

    IntPoint origin;

    public void Draw(List<Animator.Glide> moving)
    {
        PumpMessages();
        foreach (var picture in pictures)
        {
            var glide = moving.Find(g => g.Window == picture.Window);
            if ((glide != null ? glide.Actual() : picture.Actual()) is not { } actual)
                continue;
            var place = glide?.Shown ?? actual;
            var properties = new DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_VISIBLE | DWM_TNP_OPACITY,
                opacity = 255,
                fVisible = 1,
            };
            if (glide != null)
            {
                if (glide.Lagging)
                    place = IntRect.FromSize(place.Left, place.Top, Math.Min(place.Width, actual.Width), Math.Min(place.Height, actual.Height));
                // The top left part that fits; a window that hasn't grown to its size yet is stretched for the moment.
                var frame = glide.Frame;
                properties.dwFlags |= DWM_TNP_RECTSOURCE;
                properties.rcSource = new RECT
                {
                    Left = frame.Left,
                    Top = frame.Top,
                    Right = frame.Left + Math.Min(place.Width, actual.Width),
                    Bottom = frame.Top + Math.Min(place.Height, actual.Height),
                };
            }
            else if (DwmQueryThumbnailSourceSize(picture.Thumbnail, out var size) == 0 && size.Width > 0)
            {
                // The desktop's windows can be larger than what they show.
                place = IntRect.FromSize(actual.Left, actual.Top, size.Width, size.Height);
            }
            properties.rcDestination = new RECT
            {
                Left = place.Left - origin.X,
                Top = place.Top - origin.Y,
                Right = place.Right - origin.X,
                Bottom = place.Bottom - origin.Y,
            };
            if (picture.Last is { } last && last.Equals(properties))
                continue;
            picture.Last = properties;
            DwmUpdateThumbnailProperties(picture.Thumbnail, ref properties);
        }
        if (!shown && pictures.Count > 0)
        {
            // The first frame has to be complete before anyone sees it.
            DwmFlush();
            Cloak(false);
            shown = true;
        }
    }

    public void Hide()
    {
        PumpMessages();
        if (shown)
        {
            Cloak(true);
            shown = false;
        }
        Clear();
    }

    public void Dispose()
    {
        Hide();
        if (host != 0)
            DestroyWindow(host);
    }

    void Clear()
    {
        foreach (var picture in pictures)
            DwmUnregisterThumbnail(picture.Thumbnail);
        pictures.Clear();
    }

    void Cloak(bool on)
    {
        int value = on ? 1 : 0;
        DwmSetWindowAttribute(host, DWMWA_CLOAK, ref value, sizeof(int));
    }

    /// <summary>The monitors the windows leave from and go to, whole.</summary>
    static IntRect AreaOf(List<Animator.Glide> moving)
    {
        IntRect? area = null;
        foreach (var rect in moving.SelectMany(g => new[] { g.Shown, g.Target }))
        {
            var monitor = WindowOps.MonitorRect(WindowOps.MonitorAt(WindowOps.Center(rect)));
            area = area is not { } a ? monitor : new IntRect(
                Math.Min(a.Left, monitor.Left), Math.Min(a.Top, monitor.Top), Math.Max(a.Right, monitor.Right), Math.Max(a.Bottom, monitor.Bottom));
        }
        return area!.Value;
    }

    static bool Overlap(IntRect a, IntRect b) => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    /// <summary>The thread has no message loop, but other programs may be waiting for its window to answer.</summary>
    static void PumpMessages()
    {
        while (PeekMessageW(out var message, 0, 0, 0, PM_REMOVE))
            DispatchMessageW(ref message);
    }

    sealed class Picture(nint window, nint thumbnail)
    {
        public nint Window { get; } = window;
        public nint Thumbnail { get; } = thumbnail;
        public DWM_THUMBNAIL_PROPERTIES? Last { get; set; }

        IntRect? outer;
        IntRect? visible;

        /// <summary>The visible frame, asked for again only when the window has moved: it can take a frame of the screen to answer.</summary>
        public IntRect? Actual()
        {
            var now = WindowOps.WindowRect(Window);
            if (now != outer)
                (outer, visible) = (now, WindowOps.VisualRect(Window));
            return visible;
        }
    }
}
