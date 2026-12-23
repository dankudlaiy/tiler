# Tiler

Automatic window tiling for Windows 10/11 in the spirit of [komorebi](https://github.com/LGUG2Z/komorebi): every regular window on a monitor gets its own tile, and where a window lands is decided by where you drop it.

<!-- TODO: add a short GIF of drag-to-tile here (docs/demo.gif) -->

## Features

- **Drag to tile.** Drop a window near the edge of another tile — it takes that side and the tile splits in half. Drop it in the center of another tile — the two windows swap. Drop it over its own tile — it goes back.
  While you drag, "ghosts" of the future layout are drawn over the monitor and smoothly follow the cursor.
- **Maximized and full-screen windows** are left alone. Drag a maximized window and it is restored and placed where you drop it.
- **Layers.** A maximized or full-screen window hides what is under it: those windows take no room and stay where they are, while windows brought forward over it (taskbar, Alt+Tab, newly opened) are tiled as if they were the only ones — a single one is centered. The layer is sticky: switching back and forth moves nothing. Minimize, close or restore the maximized window and everything is back in place.
- **New, restored and shown windows** join the layout automatically; closed and minimized ones leave it and their neighbours close the gap.
- **Resizing.** Hold **Alt** and turn the mouse wheel anywhere over a window: it grows or shrinks and the others make room for it. Over the empty part of a title bar the wheel does it without Alt. Or drag the gap between two tiles: both sides follow the mouse, and the gap settles at a quarter, a third or a half when it comes close. Dragging the edge of a window works too.
- **A window on its own** can be resized as well and stays centered. It gets narrower first, down to the shape of a page (4:3), and only then smaller as a whole; it grows back the same way. When another window joins, both fill the screen, and when that one leaves, the first gets its own size back. Win+Alt+= makes it fill the screen again.
- **Making room.** A window that joins a row or column takes a share from all of it, not just from the window it is dropped beside; one that leaves gives its share back to all. Win+Alt+= makes the shares equal again.
- **Windows smaller than their tile** (tray option, off by default; it replaces the wheel, the draggable gaps and making room). A window smaller than its tile is centered in it. Windows joining the layout keep their size (a window larger than its tile shrinks to fit). Shrink a window and it stays that size while its neighbours stay put; drag its edge past the tile and the shared border moves as usual; stretch it to the full tile and it fills the tile again. The size is kept when the window is dragged, minimized or moved to another monitor.
- **Pairs of the same size** (with smaller-than-tile windows). A window joining next to another takes its size, and the two become a pair: resize one and the other follows, the border between them staying in the middle. Hold **Alt** while resizing to change just one and end the pair; Win+Alt+= pairs them again. Windows of very different sizes (one less than half the other by area) keep their own.
- **Tabs.** Drop a window onto another tile while holding **Shift** and both share that tile, with a tab bar over it. Click a tab, use Alt+Tab or Win+Alt+] / Win+Alt+[ to switch. Drag a window anywhere else — even to an edge of its own tile — to take it out of the stack.
- **Minimum sizes.** Tiles never get smaller than a window is willing to shrink (`WM_GETMINMAXINFO`). If there is no room beside a neighbour, the window goes above or below it, and a new window goes to another tile that has space. Windows that silently refuse to shrink are detected after the first attempt and re-placed.
- **Maximum sizes.** A window that can't fill its tile sits in the middle of it instead of being stretched. One that can't be resized at all stays out of the layout, at its own size.
- **Floating windows.** Drop a window while holding **Ctrl** and it leaves the layout. A normal drag puts it back.
- **Exclusions.** The tray's *Не раскладывать* (don't tile) submenu lists the programs with windows open; a checked program is left out of the layout for good. Programs are matched by exe name.
- **Hotkeys** (rebind them from the tray, *Горячие клавиши…*): Win+Alt+arrows move the focus to the neighbouring window, across monitors too; Win+Alt+Shift+arrows swap with it; Win+Alt+F floats a window or puts it back; Win+Alt+= equalizes the tiles; Win+Alt+P pauses.
- **The layout is remembered** across restarts, display changes and a pause: windows go back beside their old neighbours, in any order they turn up. Each virtual desktop has a layout of its own.
- **Esc** while dragging cancels.
- Everything is animated; windows glide to their tiles at the full refresh rate of the screen, however slow the apps are.

Not tiled: dialogs, always-on-top windows (picture-in-picture etc.), non-resizable windows, including those that only look resizable, like Explorer's progress of copying and deleting.

Tray menu: pause, re-tile, gap size, smaller-than-tile windows, animation speed, exclusions, hotkeys, floating and tab modifier keys, Snap, start at logon, updates, open log folder.
The interface is in Russian. Settings and the log live in `%AppData%\Tiler`.

Windows' built-in Snap interferes with the tiling, so while Tiler runs it keeps only one part of it: dragging a maximized window by its title bar restores it. Snapping to screen edges is off, except that Tiler itself maximizes a window dropped with the mouse at the very top of the screen, and a tiled window snapped with Win+arrows goes back to its tile. Everything is put back as it was when Tiler exits; untick *Выключать Snap Windows* in the tray to keep Snap whole.

The snap layouts of Windows 11 (over the maximize button and at the top of the screen) belong to Explorer and stay on; turn them off in Settings → System → Multitasking → Snap windows.

## Running

```bash
dotnet run --project src/Tiler
```

On start Tiler asks for administrator rights — otherwise Windows won't let it move windows of elevated programs. *Запускать при входе в Windows* (start at logon) in the tray registers a Task Scheduler task with the highest run level: Tiler then starts at logon without a UAC prompt, and an ordinary start of the exe goes through that task too.

- `--no-elevate` — run without administrator rights.
- `--only-title PREFIX` — development sandbox: only windows whose title starts with the prefix are tiled; can run next to a normal instance. It keeps its settings and layout in separate files.

```bash
dotnet test
```

## Releasing

`build.ps1` builds two exes into `dist\`: `Tiler.exe` with .NET inside (≈70 MB, runs anywhere) and `Tiler-net.exe` (≈0.3 MB, needs the .NET 10 Desktop Runtime), plus checksums and winget manifests.
The version comes from `src/Tiler/Tiler.csproj`; a GitHub release is tagged `v<version>` with `Tiler.exe` attached.
A published exe checks for the latest release once a day and offers the update in the tray.

## How it works

- `src/Tiler.Core` — logic with no Win32 dependencies: `Workspace` is the split tree of one monitor (add a window at a point, move, remove, resize, grow, drag a gap, stacks, pairs, hidden windows), `DropZones` computes the drop targets, `Navigation` finds neighbours, `SavedLayout` is what gets saved. Covered by xUnit tests in `tests/Tiler.Core.Tests`.
- `src/Tiler` — WPF tray application (.NET 10):
  - `TilerController` — `SetWinEventHook` hooks (drag, show/hide, minimize, location change, foreground), one `Workspace` per monitor and virtual desktop, layers;
  - `OverlayWindow` — transparent overlay that draws the layout ghosts; `TabBarWindow` — the tabs over a stack; `BorderWindow` — a gap between tiles, to drag;
  - `MouseWheel` — a low-level mouse hook on its own thread that takes the wheel for resizing;
  - `Animator` — smooth movement: springs move live pictures of the windows, and the real windows are resized once or twice behind them; `Scene` — the picture of the screen, put together from DWM thumbnails;
  - `WindowOps` — decides which windows to tile and corrects for the invisible frame (`DWMWA_EXTENDED_FRAME_BOUNDS`);
  - `LayoutMemory`, `Hotkeys`, `VirtualDesktops`, `SnapGuard`, `Autostart`, `Updater` — the saved layout, hotkeys, virtual desktops, Snap, start at logon and updates.

## Tech

C# · .NET 10 · WPF · Win32 interop (P/Invoke: `SetWinEventHook`, `SetWindowPos`, DWM, `RegisterHotKey`) · COM (Task Scheduler, virtual desktops) · per-monitor DPI awareness · xUnit
