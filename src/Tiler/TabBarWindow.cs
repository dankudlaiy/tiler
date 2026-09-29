using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tiler.Core;
using static Tiler.NativeMethods;

namespace Tiler;

/// <summary>
/// The tabs over a stacked tile: one per window, the one in front highlighted. Clicking a tab brings
/// its window to the front. Never takes the focus, and stays out of the taskbar and Alt+Tab.
/// </summary>
internal sealed class TabBarWindow : Window
{
    static readonly SolidColorBrush BarBrush = Brush(0xE6, Color.FromRgb(0x20, 0x20, 0x20));
    static readonly SolidColorBrush TabBrush = Brush(0xFF, Color.FromRgb(0x2E, 0x2E, 0x2E));
    static readonly SolidColorBrush HoverBrush = Brush(0xFF, Color.FromRgb(0x3C, 0x3C, 0x3C));
    static readonly SolidColorBrush TextBrush = Brush(0xFF, Color.FromRgb(0xE8, 0xE8, 0xE8));
    static readonly SolidColorBrush DimTextBrush = Brush(0xFF, Color.FromRgb(0xA8, 0xA8, 0xA8));

    readonly UniformGrid strip = new() { Rows = 1 };
    readonly SolidColorBrush activeBrush = Brush(0xFF, OverlayWindow.ReadAccentColor());
    readonly Action<nint> activate;
    readonly nint hwnd;
    IntRect bar;

    public TabBarWindow(Action<nint> activate)
    {
        this.activate = activate;
        Title = "Tiler tabs";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = BarBrush;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Left = -32000;
        Top = -32000;
        Width = 1;
        Height = 1;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        Content = strip;

        hwnd = new WindowInteropHelper(this).EnsureHandle();
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        HwndSource.FromHwnd(hwnd).AddHook(WndProc);
    }

    /// <summary>Shows the tabs of a stack over its tile, just above its windows.</summary>
    public void Show(Tabs tabs)
    {
        bar = tabs.Bar;
        strip.Children.Clear();
        foreach (var window in tabs.Windows)
            strip.Children.Add(CreateTab(window, window == tabs.Active));

        if (!IsVisible)
            Show();
        // Right above the tab in front: under windows that float over the tile, over the tabs behind it.
        SetWindowPos(hwnd, 0, bar.Left, bar.Top, bar.Width, bar.Height, SWP_NOACTIVATE | SWP_NOZORDER);
        SetWindowPos(hwnd, tabs.Active, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
        // SetWindowPos puts a window below the one given; swap the two back.
        SetWindowPos(tabs.Active, hwnd, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
    }

    public void HideBar()
    {
        if (IsVisible)
            Hide();
    }

    UIElement CreateTab(nint window, bool active)
    {
        var icon = new Image { Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0), Source = WindowIcon(window) };
        var title = new TextBlock
        {
            Text = WindowOps.Title(window) is { Length: > 0 } t ? t : "(без названия)",
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = active ? TextBrush : DimTextBrush,
        };
        var content = new DockPanel { LastChildFill = true, Margin = new Thickness(10, 0, 10, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        content.Children.Add(icon);
        content.Children.Add(title);

        var tab = new Border
        {
            Background = active ? activeBrush : TabBrush,
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            Margin = new Thickness(1, 3, 1, 0),
            Child = content,
            Cursor = Cursors.Hand,
            ToolTip = title.Text,
        };
        if (!active)
        {
            tab.MouseEnter += (_, _) => tab.Background = HoverBrush;
            tab.MouseLeave += (_, _) => tab.Background = TabBrush;
        }
        tab.MouseLeftButtonUp += (_, _) => activate(window);
        return tab;
    }

    /// <summary>The small icon the window shows in its title bar, or its class icon.</summary>
    static ImageSource? WindowIcon(nint window)
    {
        nint icon = 0;
        if (SendMessageTimeoutW(window, WM_GETICON, ICON_SMALL2, 0, SMTO_ABORTIFHUNG, 50, out var result) != 0)
            icon = result;
        if (icon == 0)
            icon = GetClassLongPtrW(window, GCLP_HICONSM);
        if (icon == 0)
            return null;
        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception)
        {
            return null;
        }
    }

    nint WndProc(nint h, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && IsVisible)
        {
            // WPF resizes the window by itself when it crosses into a monitor with another DPI; keep it on its bar.
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((pos.flags & SWP_NOMOVE) == 0)
            {
                pos.x = bar.Left;
                pos.y = bar.Top;
            }
            if ((pos.flags & SWP_NOSIZE) == 0)
            {
                pos.cx = bar.Width;
                pos.cy = bar.Height;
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
