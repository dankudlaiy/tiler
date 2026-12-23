using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using Microsoft.Win32;
using Tiler.Core;
using static Tiler.NativeMethods;

namespace Tiler;

/// <summary>
/// Keeps every ordinary window tiled, one <see cref="Workspace"/> per monitor, and re-tiles
/// when windows are dragged, opened, closed, minimized, maximized or restored.
/// Everything runs on the UI thread: <see cref="WinEvents"/> passes on to it what happens to windows.
/// </summary>
internal sealed class TilerController : IDisposable
{
    /// <summary>Height of the tab bar over a stacked tile, before scaling to the monitor's DPI.</summary>
    const int TabBarDips = 30;

    /// <summary>
    /// A window joining next to another takes its size only when the two are alike: neither is less than
    /// this share of the other by area. A calculator next to a browser stays a calculator, and the browser stays a browser.
    /// </summary>
    const double MatchMinShare = 0.5;

    /// <summary>A press on the title bar that moves the mouse less than this is a click, not a drag.</summary>
    const int DragThreshold = 8;

    /// <summary>How much bigger one notch of the mouse wheel makes a window compared to the others.</summary>
    const double WheelStep = 1.12;

    /// <summary>A gap dragged this close to an even share settles there; before scaling to the monitor's DPI.</summary>
    const int BorderMagnetDips = 12;

    readonly Settings settings;
    readonly Animator animator = new();
    readonly HotkeyManager hotkeys = new();
    readonly List<TabBarWindow> tabBars = [];
    readonly List<BorderWindow> borders = [];
    readonly OverlayWindow overlay = new();
    readonly MouseWheel wheel;
    readonly DispatcherTimer dragTimer;
    readonly WinEvents winEvents;
    // A layout per monitor and virtual desktop; the ones of the desktops not shown wait until they are.
    readonly Dictionary<(nint Handle, Guid Desktop), Monitor> monitors = [];
    readonly HashSet<nint> floating = [];
    readonly Dictionary<nint, SizeLimits> sizeLimits = [];
    // Shared by all monitors, so a window keeps its size when it moves to another one or comes back from minimized.
    readonly Dictionary<nint, FreeSize> freeSizes = [];
    // Sizes of windows for when they have a monitor to themselves; with others there they fill their tiles.
    readonly Dictionary<nint, FreeSize> aloneSizes = [];
    readonly HashSet<Monitor> dirty = [];
    readonly DispatcherTimer saveTimer;
    readonly bool sandbox = WindowOps.TitleFilter != null;
    // Where windows that turn up go: the layout from before a restart, a pause or a display change.
    LayoutMemory? memory;
    bool sessionEnding;
    bool arrangeScheduled;
    bool tabsScheduled;
    bool bordersScheduled;
    bool desktopCheckScheduled;
    bool layersScheduled;
    // Windows last seen maximized or fullscreen: only a change of that makes a move matter for the layers.
    readonly HashSet<nint> covers = [];
    // Tiled windows snapped by Windows and on their way back to their tiles.
    readonly HashSet<nint> arranged = [];
    bool paused;
    DragSession? drag;
    HotkeysWindow? hotkeysWindow;

    public TilerController(Settings settings)
    {
        this.settings = settings;
        WindowOps.IgnoredApps.UnionWith(settings.IgnoredApps);
        animator.DurationMs = settings.AnimationMs;
        animator.SizeRefused += OnSizeRefused;
        dragTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(15) };
        dragTimer.Tick += (_, _) => UpdateDrag();
        // Saving waits for a quiet moment, so a burst of changes is written once.
        saveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        saveTimer.Tick += (_, _) =>
        {
            saveTimer.Stop();
            SaveLayout();
        };

        winEvents = new WinEvents(
        [
            (EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND),
            (EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZEEND),
            (EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND),
            (EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE),
            (EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_NAMECHANGE),
            (EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED),
        ], OnWinEvent);
        wheel = new MouseWheel(OnWheel);
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionEnding += OnSessionEnding;

        // Actions added in a newer version get their default key.
        foreach (var (action, key) in Hotkey.Defaults)
            settings.Hotkeys.TryAdd(action, key);
        hotkeys.Pressed += OnHotkey;
        ApplyHotkeys();

        Retile(LayoutMemory.Load(sandbox));
    }

    public bool Paused
    {
        get => paused;
        set
        {
            if (paused == value)
                return;
            paused = value;
            Log.Info(paused ? "Paused" : "Resumed");
            if (paused)
            {
                drag = null;
                dragTimer.Stop();
                overlay.HidePreview();
                foreach (var bar in tabBars)
                    bar.HideBar();
                UpdateBorders();
            }
            else
            {
                // Back into the layout from before the pause, rather than wherever the windows were moved meanwhile.
                Retile(Snapshot());
            }
        }
    }

    /// <summary>Forgets the layout and tiles all windows again, each near where it is now.</summary>
    public void Retile() => Retile(null);

    /// <summary>Tiles all windows again: into the remembered layout where they have a place in it, else each near where it is now.</summary>
    void Retile(LayoutMemory? remembered)
    {
        memory = remembered;
        monitors.Clear();
        dirty.Clear();
        sizeLimits.Clear();
        var windows = new List<nint>();
        EnumWindows((hwnd, _) =>
        {
            if (!floating.Contains(hwnd) && WindowOps.IsTileable(hwnd, otherDesktops: true) && !WindowOps.IsFixedSize(hwnd))
            {
                windows.Add(hwnd);
                if (VirtualDesktops.IsOnCurrent(hwnd))
                    VirtualDesktops.Seen(hwnd);
            }
            return true;
        }, 0);
        // Bottom of the z-order first, so the windows in front are placed last and keep their spot best.
        windows.Reverse();
        var restored = new HashSet<nint>();
        foreach (var claim in memory?.ClaimAll(windows, WindowOps.Key) ?? [])
        {
            if (PlaceRemembered(claim))
                restored.Add(claim.Window);
        }
        foreach (var hwnd in windows.Where(w => !restored.Contains(w)))
            Tile(hwnd, null);
        Log.Info($"Tiled {windows.Count} windows in {monitors.Count} layout(s) (monitors and desktops), {restored.Count} into the remembered layout");
        covers.Clear();
        ScheduleLayers();
        ScheduleTabs();
        ScheduleBorders();
    }

    public void SetGap(int gap)
    {
        settings.Gap = gap;
        foreach (var monitor in monitors.Values)
        {
            monitor.Layout.Gap = gap;
            monitor.Layout.Bounds = LayoutBounds(monitor.WorkArea);
            MarkDirty(monitor);
        }
    }

    public void SetFreeSize(bool enabled)
    {
        settings.FreeSize = enabled;
        if (!enabled)
            freeSizes.Clear();
        foreach (var monitor in monitors.Values)
        {
            monitor.Layout.FreeSizes = enabled ? freeSizes : null;
            monitor.Layout.MakeRoom = !enabled;
            MarkDirty(monitor);
        }
    }

    /// <summary>
    /// Programs with windows open now, whether they are tiled or not, and the ignored ones:
    /// exe file name, a name to show, and whether it's ignored.
    /// </summary>
    public List<(string Exe, string Name, bool Ignored)> Apps()
    {
        var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        EnumWindows((hwnd, _) =>
        {
            if (WindowOps.IsTileable(hwnd, allowMaximized: true, ignoredApps: false) && WindowOps.ExePath(hwnd) is { } path)
                apps.TryAdd(Path.GetFileName(path), AppName(path));
            return true;
        }, 0);
        foreach (var exe in settings.IgnoredApps)
            apps.TryAdd(exe, Path.GetFileNameWithoutExtension(exe));
        return apps
            .Select(app => (app.Key, app.Value, WindowOps.IgnoredApps.Contains(app.Key)))
            .OrderBy(app => app.Value, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>The program's own name for itself, falling back to the file name.</summary>
    static string AppName(string exePath)
    {
        try
        {
            if (FileVersionInfo.GetVersionInfo(exePath).FileDescription is { Length: > 0 } description)
                return description;
        }
        catch (Exception)
        {
        }
        return Path.GetFileNameWithoutExtension(exePath);
    }

    /// <summary>Takes the program's windows out of the layout for good, or lets them back in.</summary>
    public void SetIgnored(string exe, bool ignored)
    {
        settings.IgnoredApps.RemoveAll(e => string.Equals(e, exe, StringComparison.OrdinalIgnoreCase));
        if (ignored)
        {
            settings.IgnoredApps.Add(exe);
            WindowOps.IgnoredApps.Add(exe);
        }
        else
        {
            WindowOps.IgnoredApps.Remove(exe);
        }
        Log.Info($"{(ignored ? "Ignoring" : "Tiling")} {exe}");

        EnumWindows((hwnd, _) =>
        {
            if (string.Equals(WindowOps.ExeName(hwnd), exe, StringComparison.OrdinalIgnoreCase))
            {
                if (ignored)
                    Untile(hwnd);
                else if (Owner(hwnd) == null && !floating.Contains(hwnd) && WindowOps.IsTileable(hwnd) && !WindowOps.IsFixedSize(hwnd))
                    Tile(hwnd, null);
            }
            return true;
        }, 0);
    }

    /// <summary>Opens the window for rebinding the hotkeys; they're registered anew when it closes.</summary>
    public void EditHotkeys()
    {
        if (hotkeysWindow != null)
        {
            hotkeysWindow.Activate();
            return;
        }
        hotkeysWindow = new HotkeysWindow(settings, hotkeys);
        hotkeysWindow.Closed += (_, _) =>
        {
            hotkeysWindow = null;
            ApplyHotkeys();
        };
        hotkeysWindow.Show();
        hotkeysWindow.Activate();
    }

    void ApplyHotkeys()
    {
        var taken = hotkeys.Register(settings.Hotkeys);
        if (taken.Count > 0)
            Log.Info($"Hotkeys taken by other programs: {string.Join(", ", taken)}");
    }

    void OnHotkey(HotkeyAction action)
    {
        try
        {
            if (action == HotkeyAction.Pause)
            {
                Paused = !Paused;
                return;
            }
            if (paused)
                return;
            switch (action)
            {
                case HotkeyAction.FocusLeft: Focus(Direction.Left); break;
                case HotkeyAction.FocusRight: Focus(Direction.Right); break;
                case HotkeyAction.FocusUp: Focus(Direction.Up); break;
                case HotkeyAction.FocusDown: Focus(Direction.Down); break;
                case HotkeyAction.SwapLeft: Swap(Direction.Left); break;
                case HotkeyAction.SwapRight: Swap(Direction.Right); break;
                case HotkeyAction.SwapUp: Swap(Direction.Up); break;
                case HotkeyAction.SwapDown: Swap(Direction.Down); break;
                case HotkeyAction.NextTab: CycleTabs(1); break;
                case HotkeyAction.PreviousTab: CycleTabs(-1); break;
                case HotkeyAction.ToggleFloating: ToggleFloating(); break;
                case HotkeyAction.Equalize: Equalize(); break;
            }
        }
        catch (Exception e)
        {
            Log.Error($"Hotkey {action}", e);
        }
    }

    static nint ForegroundWindow() => GetForegroundWindow() is var hwnd and not 0 ? GetAncestor(hwnd, GA_ROOT) : 0;

    /// <summary>
    /// Where every window one can see is, on all monitors: moving past a screen edge goes on to the next one,
    /// and the tabs behind the front one of a stack don't count.
    /// </summary>
    Dictionary<nint, IntRect> AllWindows() =>
        Shown().SelectMany(m => m.Layout.Arrange(frontOnly: true)).ToDictionary(w => w.Key, w => w.Value);

    /// <summary>The layouts of the virtual desktop shown now.</summary>
    IEnumerable<Monitor> Shown()
    {
        var desktop = VirtualDesktops.Current();
        return monitors.Values.Where(m => m.Desktop == desktop);
    }

    /// <summary>Brings the next or previous tab of the active window's stack to the front.</summary>
    void CycleTabs(int step)
    {
        var active = ForegroundWindow();
        if (Owner(active)?.Layout.Cycle(active, step) is { } next)
        {
            SetForegroundWindow(next);
            UpdateTabs();
        }
    }

    /// <summary>A tab was clicked.</summary>
    void ActivateTab(nint window)
    {
        Owner(window)?.Layout.Activate(window);
        SetForegroundWindow(window);
        UpdateTabs();
    }

    /// <summary>Titles change often, a browser's on every page: redraw the tabs once things settle.</summary>
    void ScheduleTabs()
    {
        if (tabsScheduled)
            return;
        tabsScheduled = true;
        overlay.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            tabsScheduled = false;
            UpdateTabs();
        });
    }

    /// <summary>One tab bar per stack, and the tab in front on top of the others.</summary>
    void UpdateTabs()
    {
        if (paused)
            return;
        var stacks = Shown().SelectMany(m => m.Layout.Stacks()).ToList();
        while (tabBars.Count < stacks.Count)
            tabBars.Add(new TabBarWindow(ActivateTab));
        for (int i = 0; i < tabBars.Count; i++)
        {
            if (i >= stacks.Count)
            {
                tabBars[i].HideBar();
                continue;
            }
            foreach (var behind in stacks[i].Windows.Where(w => w != stacks[i].Active))
                SetWindowPos(behind, stacks[i].Active, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
            tabBars[i].Show(stacks[i]);
        }
    }

    void ScheduleBorders()
    {
        if (bordersScheduled)
            return;
        bordersScheduled = true;
        overlay.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            bordersScheduled = false;
            UpdateBorders();
        });
    }

    /// <summary>
    /// Puts something to take hold of into every gap between tiles, and tells the wheel which windows it can resize.
    /// Neither works while windows can be smaller than their tiles: the gaps one sees then aren't the ones between tiles.
    /// </summary>
    void UpdateBorders()
    {
        var gaps = new List<TileBorder>();
        var resizable = new HashSet<nint>();
        if (!paused && !settings.FreeSize)
        {
            foreach (var monitor in Shown())
            {
                gaps.AddRange(monitor.Layout.Borders());
                resizable.UnionWith(monitor.Layout.Arrange(frontOnly: true).Keys);
            }
        }
        wheel.Windows = resizable;
        PlaceBorders(gaps);
        RaiseBorders(resizable);
    }

    void PlaceBorders(List<TileBorder> gaps)
    {
        // A gap keeps its window for as long as it's there: it may be the one being dragged.
        var free = borders.Where(b => b.Border is not { } old || !gaps.Any(old.IsSameAs)).ToList();
        foreach (var gap in gaps)
        {
            var window = borders.FirstOrDefault(b => b.Border?.IsSameAs(gap) == true);
            if (window == null && free.Count > 0)
            {
                window = free[^1];
                free.RemoveAt(free.Count - 1);
            }
            if (window == null)
            {
                window = new BorderWindow(OnBorderDragged, OnBorderDropped);
                borders.Add(window);
            }
            window.Show(gap);
        }
        foreach (var window in free)
            window.HideBorder();
    }

    /// <summary>
    /// Right above the tiled window in front: the edges of windows reach into the gaps, unseen,
    /// but whatever floats over the tiles stays over the gaps too.
    /// </summary>
    void RaiseBorders(HashSet<nint> tiled)
    {
        var shown = borders.Where(b => b.Border != null).Select(b => b.Handle).ToList();
        if (shown.Count == 0)
            return;
        nint front = 0;
        int above = 0;
        EnumWindows((hwnd, _) =>
        {
            if (tiled.Contains(hwnd))
                front = hwnd;
            else if (shown.Contains(hwnd))
                above++;
            return front == 0;
        }, 0);
        if (front == 0 || above == shown.Count)
            return;
        nint after = WindowOps.JustAbove(front, shown.Contains);
        foreach (var hwnd in shown)
            SetWindowPos(hwnd, after, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
    }

    void OnBorderDragged(TileBorder border, int position)
    {
        foreach (var monitor in Shown())
        {
            int magnet = (int)Math.Round(BorderMagnetDips * WindowOps.Scale(WindowOps.MonitorAt(WindowOps.Center(monitor.WorkArea))));
            if (!monitor.Layout.MoveBorder(border, position, magnet))
                continue;
            animator.Follow(monitor.Layout.Arrange());
            PlaceBorders(Shown().SelectMany(m => m.Layout.Borders()).ToList());
            if (monitor.Layout.Stacks().Any())
                UpdateTabs();
            return;
        }
    }

    /// <summary>The windows are there already, but one may have refused to get as small as it should.</summary>
    void OnBorderDropped(TileBorder border)
    {
        foreach (var monitor in Shown())
        {
            if (monitor.Layout.Borders().Any(border.IsSameAs))
                MarkDirty(monitor);
        }
    }

    void OnWheel(nint window, double notches)
    {
        if (!paused && !settings.FreeSize && Owner(window) is { } monitor && monitor.Layout.Grow(window, Math.Pow(WheelStep, notches)))
            MarkDirty(monitor);
    }

    /// <summary>Activates the window next to the active one; from a window that isn't tiled, the one next to it on screen.</summary>
    void Focus(Direction direction)
    {
        var windows = AllWindows();
        var active = ForegroundWindow();
        IntRect? from = windows.TryGetValue(active, out var tile) ? tile : WindowOps.VisualRect(active);
        if (active == 0 || from is not { } rect)
        {
            var cursor = WindowOps.CursorPos();
            rect = IntRect.FromSize(cursor.X, cursor.Y, 1, 1);
        }
        if (Navigation.Neighbor(windows, rect, direction, active) is { } target)
            SetForegroundWindow(target);
    }

    /// <summary>The active window and its neighbour trade places, across monitors too.</summary>
    void Swap(Direction direction)
    {
        var active = ForegroundWindow();
        var windows = AllWindows();
        if (!windows.TryGetValue(active, out var rect) || Navigation.Neighbor(windows, rect, direction, active) is not { } target)
            return;
        var (from, to) = (Owner(active)!, Owner(target)!);
        if (from == to)
        {
            from.Layout.Swap(active, target);
        }
        else
        {
            from.Layout.Replace(active, target);
            to.Layout.Replace(target, active);
        }
        MarkDirty(from);
        MarkDirty(to);
    }

    /// <summary>Takes the active window out of the layout, or puts a floating one back.</summary>
    void ToggleFloating()
    {
        var active = ForegroundWindow();
        if (active == 0)
            return;
        if (Owner(active) != null)
        {
            floating.Add(active);
            Untile(active);
            Log.Info($"Floating {WindowOps.Describe(active)}");
        }
        else
        {
            floating.Remove(active);
            if (WindowOps.IsTileable(active) && !WindowOps.IsFixedSize(active))
                Tile(active, null);
        }
    }

    /// <summary>Gives the tiles on the active window's monitor equal shares.</summary>
    void Equalize()
    {
        var active = ForegroundWindow();
        var monitor = Owner(active) ?? MonitorAt(WindowOps.CursorPos());
        monitor.Layout.Equalize(active);
        MarkDirty(monitor);
    }

    public void SetAnimation(int durationMs)
    {
        settings.AnimationMs = durationMs;
        animator.DurationMs = durationMs;
    }

    public void Dispose()
    {
        if (saveTimer.IsEnabled)
            SaveLayout();
        saveTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        hotkeys.Dispose();
        wheel.Dispose();
        foreach (var bar in tabBars)
            bar.Close();
        foreach (var border in borders)
            border.Close();
        winEvents.Dispose();
        dragTimer.Stop();
        animator.Dispose();
        overlay.Close();
    }

    void OnWinEvent(uint type, nint hwnd)
    {
        if (paused)
            return;
        // One window that goes wrong mustn't cost the events of the others.
        try
        {
            switch (type)
            {
                case EVENT_SYSTEM_FOREGROUND:
                    // A tab brought forward some other way, from the taskbar or Alt+Tab, say.
                    if (Owner(hwnd) is { } owner && owner.Layout.Activate(hwnd))
                        ScheduleTabs();
                    // A window that comes forward comes over the gaps next to it, and over the pictures of windows on the move.
                    animator.Restack();
                    ScheduleBorders();
                    ScheduleDesktopCheck();
                    break;
                case EVENT_OBJECT_NAMECHANGE:
                    if (monitors.Values.Any(m => m.Layout.Stacks().Any(s => s.Windows.Contains(hwnd))))
                        ScheduleTabs();
                    break;
                case EVENT_SYSTEM_MOVESIZESTART:
                    BeginDrag(hwnd);
                    break;
                case EVENT_SYSTEM_MOVESIZEEND:
                    EndDrag(hwnd);
                    break;
                case EVENT_OBJECT_DESTROY:
                    floating.Remove(hwnd);
                    sizeLimits.Remove(hwnd);
                    freeSizes.Remove(hwnd);
                    aloneSizes.Remove(hwnd);
                    arranged.Remove(hwnd);
                    Untile(hwnd);
                    WindowOps.Forget(hwnd);
                    break;
                case EVENT_SYSTEM_MINIMIZESTART:
                case EVENT_OBJECT_HIDE:
                    Untile(hwnd);
                    break;
                case EVENT_OBJECT_CLOAKED:
                    OnCloaked(hwnd);
                    break;
                case EVENT_OBJECT_UNCLOAKED:
                    // Switched to its desktop: its layout is the one shown now, and may have changed meanwhile.
                    if (Owner(hwnd) is { } shown)
                        MarkDirty(shown);
                    else
                        Reconsider(hwnd);
                    ScheduleDesktopCheck();
                    break;
                case EVENT_SYSTEM_MINIMIZEEND:
                case EVENT_OBJECT_SHOW:
                case EVENT_OBJECT_LOCATIONCHANGE:
                    Reconsider(hwnd);
                    break;
            }
            OnLayersMaybeChanged(type, hwnd);
        }
        catch (Exception e)
        {
            Log.Error($"WinEvent 0x{type:X} for 0x{hwnd:X}", e);
        }
    }

    void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        overlay.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Log.Info("Display settings changed");
            if (!paused)
                Retile(Snapshot());
        });

    /// <summary>
    /// Windows close their apps on the way out, and each closed window would shrink the layout that gets
    /// saved. The layout from before is the one to come back to.
    /// </summary>
    void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        sessionEnding = true;
        overlay.Dispatcher.BeginInvoke(saveTimer.Stop);
    }

    /// <summary>
    /// A window got hidden without being closed. When that's because its virtual desktop was switched away from,
    /// it stays in that desktop's layout; when it was sent to another desktop, it moves to that one's layout.
    /// Otherwise it's gone from sight and leaves the layout.
    /// </summary>
    void OnCloaked(nint hwnd)
    {
        if (Owner(hwnd) is not { } owner)
            return;
        if (VirtualDesktops.IsOnCurrent(hwnd) || VirtualDesktops.DesktopOf(hwnd) is not { } desktop)
        {
            Untile(hwnd);
            return;
        }
        if (desktop != owner.Desktop)
            MoveToDesktop(hwnd, owner, desktop);
        ScheduleTabs();
        ScheduleBorders();
    }

    void MoveToDesktop(nint hwnd, Monitor owner, Guid desktop)
    {
        var at = WindowOps.VisualRect(hwnd) is { } rect ? WindowOps.Center(rect) : WindowOps.Center(owner.WorkArea);
        owner.Layout.Remove(hwnd);
        MarkDirty(owner);
        var target = MonitorAt(at, desktop);
        target.Layout.Add(hwnd, at);
        MarkDirty(target);
        Log.Info($"Moved {WindowOps.Describe(hwnd)} to another desktop");
    }

    /// <summary>
    /// Windows can change desktops without being cloaked: closing a desktop moves its windows to the one
    /// next to it, in plain sight. After a desktop switch, check where every window really is.
    /// </summary>
    void ScheduleDesktopCheck()
    {
        if (desktopCheckScheduled)
            return;
        desktopCheckScheduled = true;
        overlay.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            desktopCheckScheduled = false;
            foreach (var monitor in monitors.Values.ToList())
            {
                foreach (var hwnd in monitor.Layout.Windows.ToList())
                {
                    if (VirtualDesktops.DesktopOf(hwnd) is { } desktop && desktop != monitor.Desktop)
                        MoveToDesktop(hwnd, monitor, desktop);
                }
            }
        });
    }

    /// <summary>
    /// A window changed state on its own: joins the layout when it became an ordinary window
    /// (restored, shown, new) and leaves it when it stopped being one (maximized, went fullscreen).
    /// </summary>
    void Reconsider(nint hwnd)
    {
        if (drag?.Window == hwnd || GetAncestor(hwnd, GA_ROOT) != hwnd)
            return;
        // Windows of the desktops not shown count: Tiler moves them too when their layout changes.
        if (Owner(hwnd) is { } owner)
        {
            if (!WindowOps.IsTileable(hwnd, otherDesktops: true))
                Untile(hwnd);
            else if (settings.DisableSnap)
                UndoSnap(hwnd, owner);
        }
        else if (!floating.Contains(hwnd) && WindowOps.IsTileable(hwnd, otherDesktops: true) && !WindowOps.IsFixedSize(hwnd))
        {
            Log.Info($"Tiling {WindowOps.Describe(hwnd)}");
            Tile(hwnd, null);
        }
    }

    /// <summary>
    /// Win+arrows still snap windows; a tiled one goes back into its tile. Windows calls it snapped even there,
    /// so what tells the next snap from this one is that the window had made it back in between.
    /// </summary>
    void UndoSnap(nint hwnd, Monitor owner)
    {
        if (!WindowOps.IsArranged(hwnd))
            arranged.Remove(hwnd);
        else if (owner.Layout.Arrange().TryGetValue(hwnd, out var tile) && WindowOps.VisualRect(hwnd) == tile)
            arranged.Remove(hwnd);
        else if (arranged.Add(hwnd))
            MarkDirty(owner);
    }

    void BeginDrag(nint hwnd)
    {
        // Maximized windows count: dragging one restores it, and it joins the layout where it's dropped.
        if (!WindowOps.IsTileable(hwnd, allowMaximized: true) || Owner(hwnd) == null && WindowOps.IsFixedSize(hwnd))
            return;

        animator.Cancel(hwnd);
        drag = new DragSession(hwnd, WindowOps.CursorPos(), WindowOps.VisualRect(hwnd), IsZoomed(hwnd));
        dragTimer.Start();
    }

    /// <summary>
    /// Moving keeps the size; resizing keeps at least one edge in place. (Asking the window what's under
    /// the cursor doesn't work: by the time the start event arrives, the cursor has already moved on.)
    /// </summary>
    static bool IsResize(IntRect start, IntRect now) =>
        (now.Width != start.Width || now.Height != start.Height)
        && (now.Left == start.Left || now.Top == start.Top || now.Right == start.Right || now.Bottom == start.Bottom);

    void DetectResize(DragSession d)
    {
        // A maximized window can't be resized; dragging it only restores it, which changes its size.
        if (d.Resizing || d.StartedMaximized || d.StartRect is not { } start || WindowOps.VisualRect(d.Window) is not { } now)
            return;
        d.Resizing = IsResize(start, now);
    }

    void UpdateDrag()
    {
        if (drag is not { } d)
        {
            dragTimer.Stop();
            return;
        }

        DetectResize(d);
        if (d.Resizing)
        {
            // Alt while resizing one window of a pair resizes it alone.
            d.Independent |= WindowOps.IsKeyDown(VK_MENU);
            overlay.HidePreview();
            return;
        }

        var cursor = WindowOps.CursorPos();
        if (!d.Moved)
        {
            if (Math.Abs(cursor.X - d.StartCursor.X) < DragThreshold && Math.Abs(cursor.Y - d.StartCursor.Y) < DragThreshold)
                return;
            d.Moved = true;
        }
        d.LastCursor = cursor;
        if (WindowOps.IsKeyDown(VK_ESCAPE))
            d.Cancelled = true;
        d.Floating = WindowOps.IsKeyDown(settings.FloatVirtualKey);
        d.Stacking = !d.Floating && WindowOps.IsKeyDown(settings.StackVirtualKey);

        if (d.Cancelled || d.Floating)
        {
            overlay.HidePreview();
            return;
        }

        var monitor = MonitorAt(cursor);
        d.Maximizing = !d.Stacking && MaximizesAt(d.Window, cursor, monitor);
        if (d.Maximizing)
        {
            overlay.ShowPreview(monitor.WorkArea, new() { [d.Window] = monitor.WorkArea }, d.Window);
            return;
        }
        var preview = monitor.Layout.Clone();
        Drop(preview, d.Window, cursor, d.Stacking);
        overlay.ShowPreview(monitor.WorkArea, preview.Arrange(frontOnly: true), d.Window);
    }

    /// <summary>
    /// Dropped with the mouse at the very top of the screen, a window is maximized. That's a part of Snap;
    /// while Tiler keeps Snap off it does this itself, and otherwise Windows does.
    /// </summary>
    bool MaximizesAt(nint hwnd, IntPoint cursor, Monitor monitor) =>
        settings.DisableSnap && cursor.Y <= monitor.WorkArea.Top && (GetWindowLong(hwnd, GWL_STYLE) & WS_MAXIMIZEBOX) != 0;

    void Maximize(nint hwnd, Monitor monitor)
    {
        // A window is maximized on the monitor most of it is on, which may not be the one the mouse is on.
        if (WindowOps.MonitorAt(WindowOps.Center(monitor.WorkArea)) != MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST))
            WindowOps.MoveVisual(hwnd, monitor.WorkArea);
        // It leaves the layout when it's seen maximized, like any other window.
        ShowWindowAsync(hwnd, SW_MAXIMIZE);
        Log.Info($"Maximized {WindowOps.Describe(hwnd)}, dropped at the top of the screen");
    }

    void EndDrag(nint hwnd)
    {
        if (drag is not { } d || d.Window != hwnd)
            return;
        // No final UpdateDrag: this event arrives after the mouse button is up, and by then the modifier
        // is often released too. The drop must match what the preview last showed.
        drag = null;
        dragTimer.Stop();
        overlay.HidePreview();
        DetectResize(d);

        var owner = Owner(hwnd);
        if (d.Resizing)
        {
            if (owner != null && WindowOps.VisualRect(hwnd) is { } rect)
            {
                owner.Layout.Resize(hwnd, rect, independent: d.Independent || WindowOps.IsKeyDown(VK_MENU));
                MarkDirty(owner);
            }
            return;
        }

        // Esc makes Windows put the window back exactly where it was; a quick tap can slip between two
        // polls of the key, so an unchanged rect counts as a cancel too.
        if (d.Cancelled || !d.Moved || WindowOps.VisualRect(hwnd) == d.StartRect)
        {
            // Back into its tile.
            if (owner != null)
                MarkDirty(owner);
            return;
        }

        if (d.Floating || IsZoomed(hwnd))
        {
            // Floated on purpose, or Windows maximized it because it was dropped on the top edge.
            if (d.Floating)
            {
                floating.Add(hwnd);
                Log.Info($"Floating {WindowOps.Describe(hwnd)}");
            }
            Untile(hwnd);
            return;
        }

        if (d.Maximizing)
        {
            Maximize(hwnd, MonitorAt(d.LastCursor));
            return;
        }

        floating.Remove(hwnd);
        bool fresh = owner == null && KeepOwnSize(hwnd);
        var target = MonitorAt(d.LastCursor);
        if (owner != null && owner != target)
        {
            owner.Layout.Remove(hwnd);
            MarkDirty(owner);
        }
        Drop(target.Layout, hwnd, d.LastCursor, d.Stacking);
        if (fresh && !d.Stacking)
            MatchNeighbour(target, hwnd);
        MarkDirty(target);
        Log.Info($"Dropped {WindowOps.Describe(hwnd)} at {d.LastCursor.X},{d.LastCursor.Y}");
    }

    /// <param name="stack">Into the tile under the point, as a tab.</param>
    static void Drop(Workspace layout, nint hwnd, IntPoint point, bool stack)
    {
        if (stack)
            layout.StackAt(hwnd, point);
        else if (layout.Contains(hwnd))
            layout.MoveTo(hwnd, point);
        else
            layout.Add(hwnd, point, keepTarget: true);
    }

    void Tile(nint hwnd, IntPoint? point)
    {
        if (point == null && memory?.Claim(hwnd, WindowOps.Key(hwnd)) is { } claim && PlaceRemembered(claim))
            return;
        var at = point ?? (WindowOps.VisualRect(hwnd) is { } rect ? WindowOps.Center(rect) : WindowOps.CursorPos());
        var monitor = MonitorAt(at, VirtualDesktops.DesktopOf(hwnd));
        bool fresh = KeepOwnSize(hwnd);
        monitor.Layout.Add(hwnd, at);
        if (fresh)
            MatchNeighbour(monitor, hwnd);
        MarkDirty(monitor);
    }

    /// <summary>Puts a window back into its remembered place, with the size it had there. False when its old neighbours aren't here.</summary>
    bool PlaceRemembered(Claim claim)
    {
        var monitor = MonitorAt(WindowOps.Center(claim.Monitor.WorkArea), VirtualDesktops.DesktopOf(claim.Window));
        if (!monitor.Layout.AddLike(claim.Window, claim.Monitor.Root, claim.Place, memory!.Resolve))
            return false;
        if (claim.Place.Size is { } size)
            (settings.FreeSize ? freeSizes : aloneSizes)[claim.Window] = size;
        MarkDirty(monitor);
        Log.Info($"Restored {WindowOps.Describe(claim.Window)}");
        return true;
    }

    /// <summary>The current layout of every monitor, to come back to.</summary>
    LayoutMemory Snapshot() => new(monitors.Values
        .Select(m => m.Layout.Save(WindowOps.Key) is { } root ? new SavedMonitor(m.WorkArea, root, m.Desktop) : null)
        .OfType<SavedMonitor>()
        .ToList());

    void SaveLayout()
    {
        var snapshot = Snapshot();
        // With nothing tiled (everything minimized, say) the saved layout is still the better guess.
        if (sessionEnding || snapshot.Monitors.Count == 0)
            return;
        snapshot.Save(sandbox);
    }

    /// <summary>
    /// When windows can be smaller than their tiles, a window joining the layout keeps the size it has,
    /// unless it already has one from before.
    /// </summary>
    /// <returns>True when the window had no size yet: it's new to the layout, not back from minimized.</returns>
    bool KeepOwnSize(nint hwnd)
    {
        if (!settings.FreeSize || freeSizes.ContainsKey(hwnd) || WindowOps.VisualRect(hwnd) is not { } rect)
            return false;
        freeSizes[hwnd] = new FreeSize(rect.Width, rect.Height);
        return true;
    }

    /// <summary>
    /// A window new to the layout takes the size of the window whose tile it split, and the two become a pair
    /// that keeps the same size, so that they look like one arrangement rather than two windows that happen to be there.
    /// </summary>
    void MatchNeighbour(Monitor monitor, nint hwnd)
    {
        // The neighbour may be hidden under a maximized window: the pair is for when it's shown again.
        if (!settings.FreeSize || monitor.Layout.Neighbour(hwnd) is not { } neighbour
            || !monitor.Layout.Arrange(includeHidden: true).TryGetValue(neighbour, out var reference) || WindowOps.VisualRect(hwnd) is not { } own)
            return;
        long ownArea = (long)own.Width * own.Height, referenceArea = (long)reference.Width * reference.Height;
        if (ownArea < MatchMinShare * referenceArea || referenceArea < MatchMinShare * ownArea)
            return;
        freeSizes[hwnd] = freeSizes.GetValueOrDefault(neighbour);
        monitor.Layout.Link(hwnd);
        Log.Info($"Matched {WindowOps.Describe(hwnd)} to its neighbour");
    }

    /// <summary>Events that can cover or uncover windows: a maximized window comes, goes, or another comes to the front.</summary>
    void OnLayersMaybeChanged(uint type, nint hwnd)
    {
        switch (type)
        {
            case EVENT_SYSTEM_FOREGROUND:
            case EVENT_SYSTEM_MINIMIZESTART:
            case EVENT_SYSTEM_MINIMIZEEND:
            case EVENT_OBJECT_DESTROY:
            case EVENT_OBJECT_SHOW:
            case EVENT_OBJECT_HIDE:
            case EVENT_OBJECT_CLOAKED:
            case EVENT_OBJECT_UNCLOAKED:
                covers.Remove(hwnd);
                ScheduleLayers();
                break;
            case EVENT_OBJECT_LOCATIONCHANGE:
                // Maximizing and restoring show up only as moves, and moves are many: look only for a change.
                if (WindowOps.IsCover(hwnd, out _) ? covers.Add(hwnd) : covers.Remove(hwnd))
                    ScheduleLayers();
                break;
        }
    }

    void ScheduleLayers()
    {
        if (layersScheduled)
            return;
        layersScheduled = true;
        overlay.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (layersScheduled)
                UpdateLayers();
        });
    }

    /// <summary>
    /// A maximized or fullscreen window hides the tiled windows under it: they keep their places but take no room,
    /// and the ones brought forward over it are arranged as if they were alone. Once brought forward, a window
    /// stays in that layer until the maximized window is gone, so going back and forth between them moves nothing.
    /// </summary>
    void UpdateLayers()
    {
        layersScheduled = false;
        if (paused)
            return;
        // Top of the z-order first.
        var order = new List<nint>();
        EnumWindows((hwnd, _) =>
        {
            order.Add(hwnd);
            return true;
        }, 0);

        var desktop = VirtualDesktops.Current();
        foreach (var ((handle, spaceDesktop), monitor) in monitors)
        {
            if (spaceDesktop != desktop)
                continue;
            var layout = monitor.Layout;
            int coverAt = order.FindIndex(w => WindowOps.IsCover(w, out var on) && on == handle);
            var hidden = new HashSet<nint>();
            if (coverAt < 0)
            {
                monitor.Layer.Clear();
            }
            else
            {
                foreach (var above in order.Take(coverAt))
                {
                    if (layout.Contains(above))
                        monitor.Layer.Add(above);
                }
                monitor.Layer.IntersectWith(layout.Windows);
                hidden.UnionWith(layout.Windows.Where(w => !monitor.Layer.Contains(w)));
            }
            if (hidden.SetEquals(layout.Hidden))
                continue;
            Log.Info(coverAt < 0 ? "Layer gone" : $"Layer: {monitor.Layer.Count} window(s) over a maximized one, {hidden.Count} under it");
            layout.Hidden.Clear();
            layout.Hidden.UnionWith(hidden);
            MarkDirty(monitor);
        }
    }

    void Untile(nint hwnd)
    {
        if (Owner(hwnd) is not { } monitor)
            return;
        monitor.Layout.Remove(hwnd);
        MarkDirty(monitor);
        Log.Info($"Untiled 0x{hwnd:X}");
    }

    Monitor? Owner(nint hwnd) => monitors.Values.FirstOrDefault(m => m.Layout.Contains(hwnd));

    /// <summary>The layout of the monitor at the point, on the given virtual desktop or else the one shown.</summary>
    Monitor MonitorAt(IntPoint point, Guid? desktop = null)
    {
        var handle = WindowOps.MonitorAt(point);
        var key = (handle, desktop ?? VirtualDesktops.Current());
        if (!monitors.TryGetValue(key, out var monitor))
        {
            var workArea = WindowOps.WorkArea(handle);
            monitor = new Monitor(workArea, key.Item2, new Workspace(LayoutBounds(workArea), settings.Gap)
            {
                MinSize = hwnd => LimitsOf(hwnd).Min,
                MaxSize = hwnd => LimitsOf(hwnd).Max,
                FreeSizes = settings.FreeSize ? freeSizes : null,
                AloneSizes = aloneSizes,
                MakeRoom = !settings.FreeSize,
                TabBarHeight = (int)Math.Round(TabBarDips * WindowOps.Scale(handle)),
            });
            monitors[key] = monitor;
        }
        return monitor;
    }

    SizeLimits LimitsOf(nint hwnd)
    {
        if (!sizeLimits.TryGetValue(hwnd, out var limits))
        {
            // A window that doesn't answer gets no limits rather than being asked again on every layout pass.
            limits = WindowOps.SizeLimitsOf(hwnd) ?? SizeLimits.None;
            sizeLimits[hwnd] = limits;
        }
        return limits;
    }

    /// <summary>
    /// Some apps enforce a minimum or maximum size without reporting it. When a window ends up bigger than its
    /// tile, remember that size as its minimum and lay out again; when it stays smaller, as its maximum.
    /// One that didn't grow either way has a size of its own and leaves the layout.
    /// </summary>
    void OnSizeRefused(nint hwnd, IntSize tile, IntSize actual)
    {
        if (Owner(hwnd) is not { } owner)
            return;
        bool narrow = actual.Width < tile.Width - Animator.ShortOfTile, low = actual.Height < tile.Height - Animator.ShortOfTile;
        // It may have settled on its size only after it was shown.
        if (WindowOps.IsFixedSize(hwnd) || narrow && low)
        {
            floating.Add(hwnd);
            Untile(hwnd);
            var middle = WindowOps.Center(owner.WorkArea);
            WindowOps.MoveVisual(hwnd, IntRect.FromSize(middle.X - actual.Width / 2, middle.Y - actual.Height / 2, actual.Width, actual.Height));
            Log.Info($"Floating {WindowOps.Describe(hwnd)}, it can't be resized");
            return;
        }
        var known = LimitsOf(hwnd);
        var (min, max) = (known.Min, known.Max);
        if (actual.Width > tile.Width)
            min = min with { Width = Math.Max(min.Width, actual.Width) };
        else if (narrow)
            max = max with { Width = Math.Max(min.Width, actual.Width) };
        if (actual.Height > tile.Height)
            min = min with { Height = Math.Max(min.Height, actual.Height) };
        else if (low)
            max = max with { Height = Math.Max(min.Height, actual.Height) };
        var learned = new SizeLimits(min, new IntSize(Math.Max(min.Width, max.Width), Math.Max(min.Height, max.Height)));
        if (learned == known)
            return;
        sizeLimits[hwnd] = learned;
        Log.Info($"Learned that {WindowOps.Describe(hwnd)} takes from {learned.Min.Width}x{learned.Min.Height} to {learned.Max.Width}x{learned.Max.Height}");

        // It was placed before its real minimum was known; place it again now that it is.
        if (!owner.Layout.Fits() && owner.Layout.Arrange().TryGetValue(hwnd, out var rect))
        {
            owner.Layout.Remove(hwnd);
            owner.Layout.Add(hwnd, WindowOps.Center(rect));
        }
        MarkDirty(owner);
    }

    /// <summary>The same gap around the screen edge as between tiles.</summary>
    IntRect LayoutBounds(IntRect workArea) =>
        new(workArea.Left + settings.Gap, workArea.Top + settings.Gap, workArea.Right - settings.Gap, workArea.Bottom - settings.Gap);

    /// <summary>Batches layout changes: several events in a row produce a single animation.</summary>
    void MarkDirty(Monitor monitor)
    {
        dirty.Add(monitor);
        if (arrangeScheduled)
            return;
        arrangeScheduled = true;
        overlay.Dispatcher.BeginInvoke(DispatcherPriority.Background, ArrangeDirty);
    }

    void ArrangeDirty()
    {
        arrangeScheduled = false;
        // Whatever changed may have hidden or shown windows: settle that first, so hidden ones aren't moved.
        if (layersScheduled)
            UpdateLayers();
        var targets = new Dictionary<nint, IntRect>();
        foreach (var monitor in dirty)
        {
            foreach (var (hwnd, rect) in monitor.Layout.Arrange())
            {
                // The window in the user's hand goes to its tile when it's dropped.
                if (hwnd != drag?.Window)
                    targets[hwnd] = rect;
            }
        }
        dirty.Clear();
        animator.Animate(targets);
        UpdateTabs();
        UpdateBorders();
        saveTimer.Stop();
        saveTimer.Start();
    }

    sealed class Monitor(IntRect workArea, Guid desktop, Workspace layout)
    {
        public IntRect WorkArea { get; } = workArea;
        public Guid Desktop { get; } = desktop;
        public Workspace Layout { get; } = layout;

        /// <summary>Tiled windows brought forward over the maximized window covering this monitor, if one does.</summary>
        public HashSet<nint> Layer { get; } = [];
    }

    sealed class DragSession(nint window, IntPoint startCursor, IntRect? startRect, bool startedMaximized)
    {
        public nint Window { get; } = window;
        public IntPoint StartCursor { get; } = startCursor;
        public IntRect? StartRect { get; } = startRect;
        public bool StartedMaximized { get; } = startedMaximized;
        public bool Resizing { get; set; }
        public bool Moved { get; set; }
        public IntPoint LastCursor { get; set; } = startCursor;
        public bool Cancelled { get; set; }
        public bool Floating { get; set; }
        public bool Stacking { get; set; }
        public bool Maximizing { get; set; }
        public bool Independent { get; set; }
    }
}
