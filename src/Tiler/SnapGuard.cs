using System;
using Microsoft.Win32;
using static Tiler.NativeMethods;

namespace Tiler;

/// <summary>
/// Windows Snap fights the tiling: it resizes windows dropped near a screen edge and offers its own layouts.
/// Turns it off while Tiler runs and back on when it stops. Whether it was on is kept in the settings,
/// so that a run that crashed still gets it back on the next exit.
/// </summary>
internal sealed class SnapGuard : IDisposable
{
    readonly Settings settings;

    public SnapGuard(Settings settings)
    {
        this.settings = settings;
        SystemEvents.SessionEnding += OnSessionEnding;
        if (settings.DisableSnap)
            TurnOff();
    }

    /// <summary>Whether Tiler keeps Snap off while it runs.</summary>
    public bool Enabled
    {
        get => settings.DisableSnap;
        set
        {
            settings.DisableSnap = value;
            if (value)
                TurnOff();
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

    /// <summary>Otherwise Snap would stay off after logging out, until Tiler starts again.</summary>
    void OnSessionEnding(object? sender, SessionEndingEventArgs e) => Restore();

    void TurnOff()
    {
        if (!IsOn())
            return;
        settings.SnapWasOn = true;
        settings.Save();
        Set(false);
        Log.Info("Snap turned off");
    }

    void Restore()
    {
        if (!settings.SnapWasOn)
            return;
        Set(true);
        settings.SnapWasOn = false;
        settings.Save();
        Log.Info("Snap turned back on");
    }

    static bool IsOn() => SystemParametersInfoW(SPI_GETWINARRANGING, 0, out int on, 0) && on != 0;

    static void Set(bool on)
    {
        // Saved to the user profile, so that Settings shows the actual state.
        if (!SystemParametersInfoW(SPI_SETWINARRANGING, 0, on ? 1 : 0, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE))
            Log.Error($"Could not turn Snap {(on ? "on" : "off")}");
    }
}
