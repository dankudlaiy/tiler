using System;
using System.Collections.Generic;
using System.IO;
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
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Pixels between tiles and around the edge of the screen.</summary>
    public int Gap { get; set; } = 8;

    /// <summary>How long windows glide to their tiles; 0 moves them instantly.</summary>
    public int AnimationMs { get; set; } = 220;

    /// <summary>Windows can be resized smaller than their tiles, leaving the rest of the tile empty.</summary>
    public bool FreeSize { get; set; }

    /// <summary>Look for a newer release on GitHub once a day.</summary>
    public bool CheckUpdates { get; set; } = true;

    /// <summary>Keep Windows Snap off while Tiler runs.</summary>
    public bool DisableSnap { get; set; } = true;

    /// <summary>Tiler turned Snap off and still has to turn it back on.</summary>
    public bool SnapWasOn { get; set; }

    /// <summary>Programs whose windows are never tiled, by exe file name.</summary>
    public List<string> IgnoredApps { get; set; } = [];

    /// <summary>Key for each action, as "Win+Alt+Left"; empty for none.</summary>
    public Dictionary<HotkeyAction, string> Hotkeys { get; set; } = new(Hotkey.Defaults);

    /// <summary>Held while dropping a window, takes it out of the layout.</summary>
    public ModifierKey FloatModifier { get; set; } = ModifierKey.Ctrl;

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tiler");
    static string FilePath => Path.Combine(Folder, "settings.json");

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

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new Settings();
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
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception e)
        {
            Log.Error("Could not save settings", e);
        }
    }
}
