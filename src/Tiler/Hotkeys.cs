using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using System.Windows.Interop;
using static Tiler.NativeMethods;

namespace Tiler;

internal enum HotkeyAction
{
    FocusLeft,
    FocusRight,
    FocusUp,
    FocusDown,
    SwapLeft,
    SwapRight,
    SwapUp,
    SwapDown,
    NextTab,
    PreviousTab,
    ToggleFloating,
    Equalize,
    Pause,
}

/// <summary>A key with modifiers, written as "Win+Alt+Left" in the settings.</summary>
internal readonly record struct Hotkey(ModifierKeys Modifiers, Key Key)
{
    public static readonly IReadOnlyDictionary<HotkeyAction, string> Defaults = new Dictionary<HotkeyAction, string>
    {
        [HotkeyAction.FocusLeft] = "Win+Alt+Left",
        [HotkeyAction.FocusRight] = "Win+Alt+Right",
        [HotkeyAction.FocusUp] = "Win+Alt+Up",
        [HotkeyAction.FocusDown] = "Win+Alt+Down",
        [HotkeyAction.SwapLeft] = "Win+Alt+Shift+Left",
        [HotkeyAction.SwapRight] = "Win+Alt+Shift+Right",
        [HotkeyAction.SwapUp] = "Win+Alt+Shift+Up",
        [HotkeyAction.SwapDown] = "Win+Alt+Shift+Down",
        [HotkeyAction.NextTab] = "Win+Alt+]",
        [HotkeyAction.PreviousTab] = "Win+Alt+[",
        [HotkeyAction.ToggleFloating] = "Win+Alt+F",
        [HotkeyAction.Equalize] = "Win+Alt+=",
        [HotkeyAction.Pause] = "Win+Alt+P",
    };

    public static string Describe(HotkeyAction action) => action switch
    {
        HotkeyAction.FocusLeft => "Перейти к окну слева",
        HotkeyAction.FocusRight => "Перейти к окну справа",
        HotkeyAction.FocusUp => "Перейти к окну сверху",
        HotkeyAction.FocusDown => "Перейти к окну снизу",
        HotkeyAction.SwapLeft => "Поменять с окном слева",
        HotkeyAction.SwapRight => "Поменять с окном справа",
        HotkeyAction.SwapUp => "Поменять с окном сверху",
        HotkeyAction.SwapDown => "Поменять с окном снизу",
        HotkeyAction.NextTab => "Следующая вкладка",
        HotkeyAction.PreviousTab => "Предыдущая вкладка",
        HotkeyAction.ToggleFloating => "Сделать окно плавающим или вернуть",
        HotkeyAction.Equalize => "Выровнять плитки",
        _ => "Пауза",
    };

    static readonly (ModifierKeys Modifier, string Name)[] ModifierNames =
        [(ModifierKeys.Windows, "Win"), (ModifierKeys.Control, "Ctrl"), (ModifierKeys.Alt, "Alt"), (ModifierKeys.Shift, "Shift")];

    // Keys whose names aren't what is printed on them.
    static readonly (Key Key, string Name)[] KeyNames =
        [(Key.OemPlus, "="), (Key.OemMinus, "-"), (Key.OemComma, ","), (Key.OemPeriod, "."), (Key.OemOpenBrackets, "["), (Key.OemCloseBrackets, "]")];

    /// <summary>Null for an empty or unreadable text, which leaves the action without a key.</summary>
    public static Hotkey? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        var modifiers = ModifierKeys.None;
        foreach (var part in parts[..^1])
        {
            var modifier = ModifierNames.FirstOrDefault(m => string.Equals(m.Name, part, StringComparison.OrdinalIgnoreCase));
            if (modifier.Name == null)
                return null;
            modifiers |= modifier.Modifier;
        }

        string keyName = parts[^1];
        var named = KeyNames.FirstOrDefault(k => k.Name == keyName);
        if (named.Name != null)
            return new Hotkey(modifiers, named.Key);
        if (keyName.Length == 1 && char.IsAsciiDigit(keyName[0]))
            return new Hotkey(modifiers, Key.D0 + (keyName[0] - '0'));
        return Enum.TryParse<Key>(keyName, ignoreCase: true, out var key) && key != Key.None ? new Hotkey(modifiers, key) : null;
    }

    /// <summary>The modifiers held so far, while the key is still to come.</summary>
    public static string Pending(ModifierKeys modifiers) => Join(modifiers, "…");

    public override string ToString()
    {
        var key = Key;
        string keyName = KeyNames.FirstOrDefault(k => k.Key == key).Name
            ?? (Key is >= Key.D0 and <= Key.D9 ? ((char)('0' + (Key - Key.D0))).ToString() : Key.ToString());
        return Join(Modifiers, keyName);
    }

    static string Join(ModifierKeys modifiers, string key) =>
        string.Join('+', ModifierNames.Where(m => modifiers.HasFlag(m.Modifier)).Select(m => m.Name).Append(key));

    public uint NativeModifiers =>
        (Modifiers.HasFlag(ModifierKeys.Alt) ? MOD_ALT : 0)
        | (Modifiers.HasFlag(ModifierKeys.Control) ? MOD_CONTROL : 0)
        | (Modifiers.HasFlag(ModifierKeys.Shift) ? MOD_SHIFT : 0)
        | (Modifiers.HasFlag(ModifierKeys.Windows) ? MOD_WIN : 0);

    public uint VirtualKey => (uint)KeyInterop.VirtualKeyFromKey(Key);
}

/// <summary>System-wide hotkeys, received by a message-only window on the UI thread.</summary>
internal sealed class HotkeyManager : IDisposable
{
    const int WM_HOTKEY = 0x0312;
    const int TestId = 0xBFFF;

    readonly HwndSource window = new(new HwndSourceParameters("Tiler hotkeys") { ParentWindow = HWND_MESSAGE, WindowStyle = 0 });
    readonly List<int> registered = [];

    public HotkeyManager() => window.AddHook(WndProc);

    public event Action<HotkeyAction>? Pressed;

    /// <summary>Registers every action that has a key. Returns the ones whose key another program already holds.</summary>
    public List<HotkeyAction> Register(IReadOnlyDictionary<HotkeyAction, string> bindings)
    {
        UnregisterAll();
        var taken = new List<HotkeyAction>();
        foreach (var (action, text) in bindings)
        {
            if (Hotkey.Parse(text) is not { } hotkey)
                continue;
            int id = (int)action;
            if (RegisterHotKey(window.Handle, id, hotkey.NativeModifiers | MOD_NOREPEAT, hotkey.VirtualKey))
            {
                registered.Add(id);
            }
            else
            {
                taken.Add(action);
                Log.Error($"Hotkey {hotkey} for {action} is taken");
            }
        }
        return taken;
    }

    public void UnregisterAll()
    {
        foreach (int id in registered)
            UnregisterHotKey(window.Handle, id);
        registered.Clear();
    }

    /// <summary>Whether no other program holds the key; ours are expected to be unregistered.</summary>
    public bool IsFree(Hotkey hotkey)
    {
        if (!RegisterHotKey(window.Handle, TestId, hotkey.NativeModifiers | MOD_NOREPEAT, hotkey.VirtualKey))
            return false;
        UnregisterHotKey(window.Handle, TestId);
        return true;
    }

    public void Dispose()
    {
        UnregisterAll();
        window.Dispose();
    }

    nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && Enum.IsDefined((HotkeyAction)(int)wParam))
        {
            handled = true;
            Pressed?.Invoke((HotkeyAction)(int)wParam);
        }
        return 0;
    }
}
