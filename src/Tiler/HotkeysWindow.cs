using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Tiler;

/// <summary>
/// Rebinding the hotkeys: click a box and press the keys. While it's open Tiler's own hotkeys are off,
/// so that pressing one binds it instead of running it.
/// </summary>
internal sealed class HotkeysWindow : Window
{
    static readonly Key[] ModifierOnly =
        [Key.LeftCtrl, Key.RightCtrl, Key.LeftAlt, Key.RightAlt, Key.LeftShift, Key.RightShift, Key.LWin, Key.RWin];

    readonly Settings settings;
    readonly HotkeyManager manager;
    readonly Dictionary<HotkeyAction, (TextBox Box, TextBlock Status)> rows = [];

    public HotkeysWindow(Settings settings, HotkeyManager manager)
    {
        this.settings = settings;
        this.manager = manager;
        Title = "Tiler — горячие клавиши";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        Background = SystemColors.WindowBrush;
        manager.UnregisterAll();

        var grid = new Grid { Margin = new Thickness(20, 16, 20, 16) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 190 });

        AddRow(grid, new TextBlock
        {
            Text = "Щёлкни по полю и нажми сочетание: нужен хотя бы один из Win, Ctrl, Alt, Shift.\nBackspace — убрать сочетание, Esc — отменить.",
            Foreground = SystemColors.GrayTextBrush,
            Margin = new Thickness(0, 0, 0, 12),
        }, span: 3);

        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition());
            var label = new TextBlock { Text = Hotkey.Describe(action), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 16, 3) };
            var box = new TextBox
            {
                IsReadOnly = true,
                IsReadOnlyCaretVisible = false,
                Cursor = Cursors.Arrow,
                TextAlignment = TextAlignment.Center,
                Padding = new Thickness(4),
                Margin = new Thickness(0, 3, 0, 3),
            };
            var status = new TextBlock { Foreground = Brushes.Firebrick, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            box.PreviewKeyDown += (_, e) => OnKey(action, e);
            box.GotKeyboardFocus += (_, _) => Show(action, editing: true);
            box.LostKeyboardFocus += (_, _) => Show(action, editing: false);
            Place(grid, label, row, 0);
            Place(grid, box, row, 1);
            Place(grid, status, row, 2);
            rows[action] = (box, status);
            Show(action, editing: false);
        }

        var reset = new Button { Content = "Сбросить все", Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left };
        reset.Click += (_, _) =>
        {
            settings.Hotkeys = new(Hotkey.Defaults);
            settings.Save();
            foreach (var action in rows.Keys)
                Show(action, editing: false);
        };
        var done = new Button { Content = "Готово", Padding = new Thickness(20, 4, 20, 4), HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        done.Click += (_, _) => Close();
        var footer = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        footer.Children.Add(reset);
        footer.Children.Add(done);
        AddRow(grid, footer, span: 3);

        Content = grid;
        // Nothing focused at first, so no box starts out waiting for keys.
        Loaded += (_, _) => Keyboard.ClearFocus();
    }

    void OnKey(HotkeyAction action, KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        var (box, status) = rows[action];

        if (ModifierOnly.Contains(key))
        {
            box.Text = modifiers == ModifierKeys.None ? "Нажми сочетание…" : Hotkey.Pending(modifiers);
            return;
        }
        if (modifiers == ModifierKeys.None)
        {
            if (key == Key.Escape)
            {
                Keyboard.ClearFocus();
                return;
            }
            if (key is Key.Back or Key.Delete)
            {
                Bind(action, "");
                return;
            }
            status.Text = "нужен модификатор";
            return;
        }

        var hotkey = new Hotkey(modifiers, key);
        // One key, one action: taking it from another action clears that one.
        foreach (var (other, text) in settings.Hotkeys.ToList())
        {
            if (other != action && Hotkey.Parse(text) == hotkey)
                settings.Hotkeys[other] = "";
        }
        Bind(action, hotkey.ToString());
        foreach (var other in rows.Keys)
            Show(other, editing: false);
        Keyboard.ClearFocus();
    }

    void Bind(HotkeyAction action, string text)
    {
        settings.Hotkeys[action] = text;
        settings.Save();
        Show(action, editing: rows[action].Box.IsKeyboardFocused);
    }

    void Show(HotkeyAction action, bool editing)
    {
        var (box, status) = rows[action];
        var hotkey = Hotkey.Parse(settings.Hotkeys.GetValueOrDefault(action));
        box.Text = editing ? "Нажми сочетание…" : hotkey?.ToString() ?? "—";
        box.Foreground = editing || hotkey == null ? SystemColors.GrayTextBrush : SystemColors.WindowTextBrush;
        status.Text = hotkey is { } h && !manager.IsFree(h) ? "занято другой программой" : "";
    }

    static void AddRow(Grid grid, UIElement element, int span)
    {
        int row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition());
        Place(grid, element, row, 0);
        Grid.SetColumnSpan(element, span);
    }

    static void Place(Grid grid, UIElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }
}
