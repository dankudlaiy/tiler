using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tiler.Core;

namespace Tiler;

/// <summary>
/// The tiling of one monitor on one virtual desktop as it was saved; the monitor is found again by the middle of its work area.
/// </summary>
internal sealed record SavedMonitor(IntRect WorkArea, SavedNode Root, Guid Desktop = default);

/// <summary>A saved window matched to one that exists now.</summary>
internal sealed record Claim(nint Window, SavedMonitor Monitor, SavedWindow Place);

/// <summary>
/// A saved layout that windows are put back into as they turn up. Each saved window is claimed
/// by one window at most, the first that matches, so a window closed and opened again later is
/// placed like a new one.
/// </summary>
internal sealed class LayoutMemory(List<SavedMonitor> monitors)
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        // Keeps "Win+Alt+Left" and Cyrillic titles readable in the file instead of escape codes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    readonly Dictionary<SavedWindow, nint> claimed = new(ReferenceEqualityComparer.Instance);

    public List<SavedMonitor> Monitors { get; } = monitors;

    /// <summary>The window that took this saved place, if any.</summary>
    public nint? Resolve(SavedWindow place) => claimed.TryGetValue(place, out var window) ? window : null;

    /// <summary>The saved place of a window that just turned up: the same app, the same title if one has it.</summary>
    public Claim? Claim(nint window, (string App, string Title) key) =>
        Claim(window, key, exactTitle: true) ?? Claim(window, key, exactTitle: false);

    /// <summary>
    /// Claims places for windows that are all there at once, in the order of the saved layout.
    /// Exact titles go first, so that a window can't take the place of another one of the same app.
    /// </summary>
    public List<Claim> ClaimAll(IEnumerable<nint> windows, Func<nint, (string App, string Title)> describe)
    {
        var keys = windows.ToDictionary(w => w, describe);
        var claims = new List<Claim>();
        foreach (bool exactTitle in new[] { true, false })
        {
            foreach (var (window, key) in keys)
            {
                if (claims.All(c => c.Window != window) && Claim(window, key, exactTitle) is { } claim)
                    claims.Add(claim);
            }
        }
        var order = Monitors.SelectMany(m => m.Root.Windows()).Select((place, i) => (place, i)).ToDictionary(p => p.place, p => p.i);
        return claims.OrderBy(c => order[c.Place]).ToList();
    }

    Claim? Claim(nint window, (string App, string Title) key, bool exactTitle)
    {
        foreach (var monitor in Monitors)
        {
            foreach (var place in monitor.Root.Windows())
            {
                if (place.App == key.App && (!exactTitle || place.Title == key.Title) && claimed.TryAdd(place, window))
                    return new Claim(window, monitor, place);
            }
        }
        return null;
    }

    static string FilePath(bool sandbox) => Path.Combine(Settings.Folder, sandbox ? "layout.sandbox.json" : "layout.json");

    public static LayoutMemory? Load(bool sandbox)
    {
        try
        {
            if (File.Exists(FilePath(sandbox)) && JsonSerializer.Deserialize<List<SavedMonitor>>(File.ReadAllText(FilePath(sandbox)), Json) is { } saved)
                return new LayoutMemory(saved);
        }
        catch (Exception e)
        {
            Log.Error("Could not read the saved layout", e);
        }
        return null;
    }

    public void Save(bool sandbox)
    {
        try
        {
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(FilePath(sandbox), JsonSerializer.Serialize(Monitors, Json));
        }
        catch (Exception e)
        {
            Log.Error("Could not save the layout", e);
        }
    }
}
