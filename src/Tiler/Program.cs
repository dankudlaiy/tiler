using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;

namespace Tiler;

internal static class Program
{
    const string InstanceMutex = @"Local\Tiler.SingleInstance";

    /// <summary>
    /// Command line:
    ///   --no-elevate           run without asking for administrator rights (windows of elevated apps are then out of reach).
    ///   --only-title PREFIX    development sandbox: tile only windows whose title starts with PREFIX;
    ///                          may run next to a normal instance.
    ///   --after PID            started by an update: wait for the old version to exit first.
    /// </summary>
    [STAThread]
    static int Main(string[] args)
    {
        int afterAt = Array.IndexOf(args, "--after");
        if (afterAt >= 0 && afterAt + 1 < args.Length && int.TryParse(args[afterAt + 1], out int oldPid))
            WaitForExit(oldPid);
        Updater.CleanUp();

        int filterAt = Array.IndexOf(args, "--only-title");
        if (filterAt >= 0 && filterAt + 1 < args.Length)
            WindowOps.TitleFilter = args[filterAt + 1];
        bool sandbox = WindowOps.TitleFilter != null;

        if (!sandbox && IsAlreadyRunning())
            return 0;

        bool elevated = Elevation.IsElevated();
        if (!elevated && !args.Contains("--no-elevate"))
        {
            // The autostart task starts Tiler elevated without a UAC prompt, but it passes no arguments.
            if (args.Length == 0 && Autostart.TryRunElevated())
                return 0;
            if (Elevation.TryRelaunchElevated(args))
                return 0;
        }

        Mutex? mutex = null;
        if (!sandbox)
        {
            mutex = new Mutex(true, InstanceMutex, out bool created);
            if (!created)
            {
                mutex.Dispose();
                return 0;
            }
        }
        using var ownedMutex = mutex;

        Log.Rotate();
        Log.Info($"Starting, elevated={elevated}, title filter={WindowOps.TitleFilter ?? "none"}");

        System.Windows.Forms.Application.EnableVisualStyles();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Error("Unhandled exception", e.Exception);
            e.Handled = true;
        };

        var settings = Settings.Load(sandbox);
        // The sandbox runs next to a normal instance and leaves system settings and updates to it.
        using var snap = sandbox ? null : new SnapGuard(settings);
        using var controller = new TilerController(settings);
        using var updater = sandbox ? null : new Updater(settings);
        using var tray = new TrayIcon(settings, controller, snap, updater, elevated, app.Shutdown);
        updater?.Start();
        app.Run();

        Log.Info("Stopped");
        return 0;
    }

    static void WaitForExit(int pid)
    {
        try
        {
            using var old = Process.GetProcessById(pid);
            old.WaitForExit(TimeSpan.FromSeconds(15));
        }
        catch (ArgumentException)
        {
            // Already gone.
        }
    }

    static bool IsAlreadyRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(InstanceMutex, out var existing))
                return false;
            existing.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // The mutex belongs to an elevated instance.
            return true;
        }
    }
}
