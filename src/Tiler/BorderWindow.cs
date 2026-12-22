using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Tiler.Core;
using static Tiler.NativeMethods;

namespace Tiler;

/// <summary>
/// The gap between two tiles, to take hold of with the mouse and drag. Can't be seen until the mouse is over it.
/// Never takes the focus, and stays out of the taskbar and Alt+Tab.
/// </summary>
internal sealed class BorderWindow : Window
{
    // Fully transparent parts of a window let the mouse through; this can't be told from transparent.
    static readonly SolidColorBrush IdleBrush = Brush(0x01, Colors.Black);
    static readonly SolidColorBrush HoverBrush = Brush(0xA0, Colors.Gray);

    /// <summary>A narrower gap is hard to hit; the window then reaches a little over the tiles.</summary>
    const int MinThickness = 8;

    readonly Border strip = new() { Background = IdleBrush };
    readonly Action<TileBorder, int> drag;
    readonly Action<TileBorder> dropped;
    IntRect place;
    int grabbedAt; // from the start of the gap to the mouse
    bool dragging;

    /// <param name="drag">The gap is being dragged: where it should start now.</param>
    /// <param name="dropped">It was let go of.</param>
    public BorderWindow(Action<TileBorder, int> drag, Action<TileBorder> dropped)
    {
        this.drag = drag;
        this.dropped = dropped;
        Title = "Tiler border";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Left = -32000;
        Top = -32000;
        Width = 1;
        Height = 1;
        Content = strip;

        Handle = new WindowInteropHelper(this).EnsureHandle();
        SetWindowLong(Handle, GWL_EXSTYLE, GetWindowLong(Handle, GWL_EXSTYLE) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        HwndSource.FromHwnd(Handle).AddHook(WndProc);
    }

    public nint Handle { get; }

    /// <summary>The gap this window is over; null while hidden.</summary>
    public TileBorder? Border { get; private set; }

    public void Show(TileBorder border)
    {
        if (dragging && Border?.IsSameAs(border) != true)
            ReleaseMouseCapture(); // the tiles changed under the mouse
        Border = border;
        if (PlaceOf(border) is var wanted && place != wanted)
        {
            place = wanted;
            Cursor = border.Kind == SplitKind.Columns ? Cursors.SizeWE : Cursors.SizeNS;
            SetWindowPos(Handle, 0, place.Left, place.Top, place.Width, place.Height, SWP_NOACTIVATE | SWP_NOZORDER);
        }
        if (!IsVisible)
            Show();
    }

    public void HideBorder()
    {
        if (dragging)
            ReleaseMouseCapture();
        Border = null;
        if (IsVisible)
            Hide();
    }

    protected override void OnMouseEnter(MouseEventArgs e) => strip.Background = HoverBrush;

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (!dragging)
            strip.Background = IdleBrush;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Border is not { } border || !CaptureMouse())
            return;
        dragging = true;
        grabbedAt = Along(border, WindowOps.CursorPos()) - Start(border);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging && Border is { } border)
            drag(border, Along(border, WindowOps.CursorPos()) - grabbedAt);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (!dragging)
            return;
        dragging = false;
        if (!IsMouseOver)
            strip.Background = IdleBrush;
        if (Border is { } border)
            dropped(border);
    }

    static IntRect PlaceOf(TileBorder border)
    {
        var gap = border.Gap;
        if (border.Kind == SplitKind.Columns)
        {
            int more = Math.Max(0, MinThickness - gap.Width);
            return gap with { Left = gap.Left - more / 2, Right = gap.Right + more - more / 2 };
        }
        else
        {
            int more = Math.Max(0, MinThickness - gap.Height);
            return gap with { Top = gap.Top - more / 2, Bottom = gap.Bottom + more - more / 2 };
        }
    }

    static int Along(TileBorder border, IntPoint p) => border.Kind == SplitKind.Columns ? p.X : p.Y;

    static int Start(TileBorder border) => border.Kind == SplitKind.Columns ? border.Gap.Left : border.Gap.Top;

    nint WndProc(nint h, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && IsVisible)
        {
            // WPF resizes the window by itself when it crosses into a monitor with another DPI; keep it on its gap.
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((pos.flags & SWP_NOMOVE) == 0)
            {
                pos.x = place.Left;
                pos.y = place.Top;
            }
            if ((pos.flags & SWP_NOSIZE) == 0)
            {
                pos.cx = place.Width;
                pos.cy = place.Height;
            }
            Marshal.StructureToPtr(pos, lParam, false);
        }
        else if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return MA_NOACTIVATE;
        }
        return 0;
    }

    static SolidColorBrush Brush(byte alpha, Color color)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }
}
