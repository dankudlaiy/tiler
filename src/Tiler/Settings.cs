using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Tiler.NativeMethods;

namespace Tiler;

internal enum ModifierKey
{
    Shift,
    Ctrl,
    Alt,
}

internal sealed class Settings
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        // Keeps "Win+Alt+Left" and Cyrillic titles readable in the file instead of escape codes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Pixels between tiles and around the edge of the screen.</summary>
    public int Gap { get; set; } = 8;

    /// <summary>How long windows glide to their tiles; 0 moves them instantly.</summary>
    public int AnimationMs { get; set; } = 220;

    /// <summary>
    /// Windows can be resized smaller than their tiles, leaving the rest of the tile empty. Otherwise they fill
    /// the screen and make room for one another. Saved under a new name since that became the usual way:
    /// what was chosen before there was anything else to choose doesn't count.
    /// </summary>
    [JsonPropertyName("SmallerThanTile")]
    public bool FreeSize { get; set; }

    /// <summary>Look for a newer release on GitHub once a day.</summary>
    public bool CheckUpdates { get; set; } = true;

    /// <summary>Keep Windows Snap off while Tiler runs, except for dragging a window out of maximized.</summary>
    public bool DisableSnap { get; set; } = true;

    /// <summary>How Snap was before Tiler changed it, to put back; null when there's nothing to put back.</summary>
    public SnapParts? SnapBefore { get; set; }

    /// <summary>Only from older versions, which turned Snap off whole: it still has to be turned back on.</summary>
    public bool SnapWasOn { get; set; }

    /// <summary>Programs whose windows are never tiled, by exe file name.</summary>
    public List<string> IgnoredApps { get; set; } = [];

    /// <summary>Key for each action, as "Win+Alt+Left"; empty for none.</summary>
    public Dictionary<HotkeyAction, string> Hotkeys { get; set; } = new(Hotkey.Defaults);

    /// <summary>Held while dropping a window, takes it out of the layout.</summary>
    public ModifierKey FloatModifier { get; set; } = ModifierKey.Ctrl;

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tiler");
    static string FilePath => Path.Combine(Folder, "settings.json");

    /// <summary>The sandbox starts from the real settings but keeps its changes apart, so that testing leaves them alone.</summary>
    static string SandboxPath => Path.Combine(Folder, "settings.sandbox.json");

    [JsonIgnore]
    bool sandbox;

    /// <summary>Held while dropping a window onto another tile, stacks it there as a tab.</summary>
    public ModifierKey StackModifier { get; set; } = ModifierKey.Shift;

    [JsonIgnore]
    public int FloatVirtualKey => VirtualKey(FloatModifier);

    [JsonIgnore]
    public int StackVirtualKey => VirtualKey(StackModifier);

    static int VirtualKey(ModifierKey key) => key switch
    {
        ModifierKey.Shift => VK_SHIFT,
        ModifierKey.Alt => VK_MENU,
        _ => VK_CONTROL,
    };

    public static Settings Load(bool sandbox)
    {
        var settings = Read(sandbox && File.Exists(SandboxPath) ? SandboxPath : FilePath);
        settings.sandbox = sandbox;
        return settings;
    }

    static Settings Read(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json) ?? new Settings();
        }
        catch (Exception e)
        {
            Log.Error("Could not read settings, using defaults", e);
        }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(sandbox ? SandboxPath : FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception e)
        {
            Log.Error("Could not save settings", e);
        }
    }
}
