using System;
using Microsoft.Win32;
using static Tiler.NativeMethods;

namespace Tiler;

/// <summary>Which parts of Windows Snap are on.</summary>
/// <param name="Arranging">The master switch: with it off none of the others work, whatever they're set to.</param>
/// <param name="Docking">A window dragged to a screen edge snaps to it.</param>
/// <param name="EdgeSizing">A window resized up to the top or bottom edge becomes as tall as the screen.</param>
/// <param name="DragFromMaximized">Dragging a maximized window by its title bar restores it.</param>
internal sealed record SnapParts(bool Arranging, bool Docking, bool EdgeSizing, bool DragFromMaximized);

/// <summary>
/// Windows Snap fights the tiling: it resizes windows dropped near a screen edge. But dragging a maximized window
/// out of maximized is a part of Snap too, and goes away when Snap is turned off whole. So while Tiler runs only
/// that part is on, and when it stops everything is put back as it was. How it was is kept in the settings,
/// so that a run that crashed still gets it back on the next exit.
/// </summary>
internal sealed class SnapGuard : IDisposable
{
    static readonly SnapParts OnlyDragFromMaximized = new(Arranging: true, Docking: false, EdgeSizing: false, DragFromMaximized: true);

    readonly Settings settings;

    public SnapGuard(Settings settings)
    {
        this.settings = settings;
        SystemEvents.SessionEnding += OnSessionEnding;
        if (settings.SnapWasOn)
        {
            // An older version turned Snap off whole and never got to turn it back on.
            settings.SnapBefore ??= Read() with { Arranging = true };
            settings.SnapWasOn = false;
        }
        if (settings.DisableSnap)
            Limit();
    }

    /// <summary>Whether Tiler keeps the rest of Snap off while it runs.</summary>
    public bool Enabled
    {
        get => settings.DisableSnap;
        set
        {
            settings.DisableSnap = value;
            if (value)
                Limit();
            else
                Restore();
            settings.Save();
        }
    }

    public void Dispose()
    {
        SystemEvents.SessionEnding -= OnSessionEnding;
        Restore();
    }

    /// <summary>Otherwise Snap would stay limited after logging out, until Tiler starts again.</summary>
    void OnSessionEnding(object? sender, SessionEndingEventArgs e) => Restore();

    void Limit()
    {
        // After a crash Snap is still the way Tiler left it; what was saved back then is how it really was.
        settings.SnapBefore ??= Read();
        settings.Save();
        Apply(OnlyDragFromMaximized);
        Log.Info($"Snap limited to dragging maximized windows, was {settings.SnapBefore}");
    }

    void Restore()
    {
        if (settings.SnapBefore is not { } before)
            return;
        Apply(before);
        settings.SnapBefore = null;
        settings.Save();
        Log.Info("Snap put back as it was");
    }

    static SnapParts Read() => new(
        IsOn(SPI_GETWINARRANGING), IsOn(SPI_GETDOCKMOVING), IsOn(SPI_GETSNAPSIZING), IsOn(SPI_GETDRAGFROMMAXIMIZE));

    static void Apply(SnapParts parts)
    {
        Set(SPI_GETWINARRANGING, SPI_SETWINARRANGING, parts.Arranging);
        Set(SPI_GETDOCKMOVING, SPI_SETDOCKMOVING, parts.Docking);
        Set(SPI_GETSNAPSIZING, SPI_SETSNAPSIZING, parts.EdgeSizing);
        Set(SPI_GETDRAGFROMMAXIMIZE, SPI_SETDRAGFROMMAXIMIZE, parts.DragFromMaximized);
    }

    static bool IsOn(uint get) => SystemParametersInfoW(get, 0, out int on, 0) && on != 0;

    static void Set(uint get, uint set, bool on)
    {
        if (IsOn(get) == on)
            return;
        // The value goes in the second argument, whatever the documentation says about pvParam: passed there, it's taken
        // for "off" every time, and the call still reports success. Saved to the user profile, so that Settings shows
        // the actual state.
        if (!SystemParametersInfoW(set, on ? 1u : 0u, 0, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE) || IsOn(get) != on)
            Log.Error($"Could not turn Snap parameter 0x{set:X} {(on ? "on" : "off")}");
    }
}
