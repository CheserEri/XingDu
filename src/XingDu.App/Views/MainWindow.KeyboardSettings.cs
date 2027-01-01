using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using XingDu.Client;
using XingDu.Shared;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MessageBox = System.Windows.MessageBox;
using Orientation = System.Windows.Controls.Orientation;

namespace XingDu.Views;

public partial class MainWindow
{
    private bool _keyboardPageBuilt;

    // ===== 功能快捷键全局热键（老板键） =====
    private const int BossHotkeyId = 0x5844;
    private const int WmHotkey = 0x0312;
    private IntPtr _bossHotkeyHwnd;
    private bool _bossHotkeyRegistered;
    private bool _bossHookAttached;
    private readonly List<Window> _bossHiddenWindows = new();

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private void EnsureKeyboardSettingsPage()
    {
        if (_keyboardPageBuilt) return;
        _keyboardPageBuilt = true;
        RebuildKeyboardSettingsPage();
    }

    private void RebuildKeyboardSettingsPage()
    {
        if (KeyboardSettingsRoot == null) return;
        KeyboardSettingsRoot.Children.Clear();
        var shortcuts = _state.Shortcuts;

        // ===== 卡片一：仅控制端响应的快捷键 =====
        var controllerCard = CreateKeyboardCard(out var controllerBody);
        controllerBody.Children.Add(CreateCardHeader(
            "\uE765",
            L10n.T("kbd.controller.title"),
            L10n.T("kbd.controller.desc"),
            L10n.T("kbd.add"),
            (_, _) => ShowAddControllerShortcutDialog()));
        controllerBody.Children.Add(CreateRowDivider());
        if (shortcuts.ControllerShortcuts.Count == 0)
        {
            controllerBody.Children.Add(new TextBlock
            {
                Text = L10n.T("kbd.empty"),
                FontSize = 13.5,
                Foreground = (Brush)FindResource("TextSecondary"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 24, 0, 26)
            });
        }
        else
        {
            for (int i = 0; i < shortcuts.ControllerShortcuts.Count; i++)
            {
                int index = i;
                controllerBody.Children.Add(CreateShortcutRow(
                    L10n.T("kbd.controller.row_title"),
                    shortcuts.ControllerShortcuts[i],
                    () => ShowEditControllerShortcutDialog(index)));
                controllerBody.Children.Add(CreateRowDivider());
            }
        }
        KeyboardSettingsRoot.Children.Add(controllerCard);

        // ===== 卡片二：功能快捷键 =====
        var functionCard = CreateKeyboardCard(out var functionBody);
        functionCard.Margin = new Thickness(0, 14, 0, 0);
        functionBody.Children.Add(CreateCardHeader(
            "\uE765",
            L10n.T("kbd.function.title"),
            L10n.T("kbd.function.desc"),
            L10n.T("kbd.restore_defaults"),
            (_, _) => RestoreAllFunctionShortcuts()));
        functionBody.Children.Add(CreateRowDivider());
        for (int i = 0; i < FunctionShortcutCatalog.All.Count; i++)
        {
            var def = FunctionShortcutCatalog.All[i];
            string actionId = def.ActionId;
            functionBody.Children.Add(CreateShortcutRow(
                L10n.T(def.TitleKey),
                shortcuts.GetFunctionChord(actionId),
                () => ShowEditFunctionShortcutDialog(actionId)));
            if (i < FunctionShortcutCatalog.All.Count - 1)
                functionBody.Children.Add(CreateRowDivider());
        }
        KeyboardSettingsRoot.Children.Add(functionCard);
    }

    private Border CreateKeyboardCard(out StackPanel body)
    {
        body = new StackPanel();
        return new Border
        {
            Style = (Style)FindResource("CardBorderStyle"),
            Padding = new Thickness(0),
            Child = body
        };
    }

    private Border CreateRowDivider() => new()
    {
        Height = 1,
        Background = (Brush)FindResource("DividerBrush")
    };

    private Grid CreateCardHeader(string glyph, string title, string desc, string buttonText, RoutedEventHandler onClick)
    {
        var grid = new Grid { Margin = new Thickness(20, 16, 20, 16) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6)),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 16,
                Foreground = (Brush)FindResource("TextPrimary"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(iconBox, 0);
        grid.Children.Add(iconBox);

        var texts = new StackPanel { Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimary")
        });
        texts.Children.Add(new TextBlock
        {
            Text = desc,
            FontSize = 12,
            Foreground = (Brush)FindResource("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var btn = new Button
        {
            Content = buttonText,
            Style = (Style)FindResource("SecondaryButtonStyle"),
            FontSize = 12,
            Padding = new Thickness(14, 6, 14, 6),
            MinWidth = 96,
            VerticalAlignment = VerticalAlignment.Top
        };
        btn.Click += onClick;
        Grid.SetColumn(btn, 2);
        grid.Children.Add(btn);
        return grid;
    }

    private Border CreateShortcutRow(string title, string chord, Action onEdit)
    {
        var row = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(20, 11, 14, 11)
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            Foreground = (Brush)FindResource("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var chips = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 14, 0)
        };
        if (!string.IsNullOrWhiteSpace(chord) && KeyChord.TryParse(chord, out var parsed))
        {
            foreach (string part in parsed.DisplayParts)
                chips.Children.Add(CreateKeyChip(part));
        }
        Grid.SetColumn(chips, 1);
        grid.Children.Add(chips);

        var editBtn = new Button
        {
            Content = "\uE70F",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 14,
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
            Cursor = Cursors.Hand,
            ToolTip = L10n.T("detail.menu_edit")
        };
        editBtn.Click += (_, _) => onEdit();
        Grid.SetColumn(editBtn, 2);
        grid.Children.Add(editBtn);

        row.Child = grid;
        var normalBg = Brushes.Transparent;
        var hoverBg = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
        row.MouseEnter += (_, _) => row.Background = hoverBg;
        row.MouseLeave += (_, _) => row.Background = normalBg;
        return row;
    }

    private static Border CreateKeyChip(string text) => new()
    {
        Background = new SolidColorBrush(Color.FromRgb(0xE8, 0xF3, 0xFF)),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(9, 4, 9, 4),
        Margin = new Thickness(4, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    private void ShowAddControllerShortcutDialog()
    {
        var dlg = new ShortcutEditDialog(_state.Shortcuts, ShortcutEditDialog.Mode.ControllerAdd) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.ResultDeleted) return;
        if (!_state.Shortcuts.TryAddControllerChord(dlg.ResultChord, out string error))
            MessageBox.Show(this, L10n.T(error), "星渡", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ShowEditControllerShortcutDialog(int index)
    {
        if (index < 0 || index >= _state.Shortcuts.ControllerShortcuts.Count) return;
        string initial = _state.Shortcuts.ControllerShortcuts[index];
        var dlg = new ShortcutEditDialog(
            _state.Shortcuts,
            ShortcutEditDialog.Mode.ControllerEdit,
            initialChord: initial,
            controllerIndex: index) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (dlg.ResultDeleted)
        {
            _state.Shortcuts.RemoveControllerChord(index);
            return;
        }
        if (!_state.Shortcuts.TryUpdateControllerChord(index, dlg.ResultChord, out string error))
            MessageBox.Show(this, L10n.T(error), "星渡", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ShowEditFunctionShortcutDialog(string actionId)
    {
        string initial = _state.Shortcuts.GetFunctionChord(actionId);
        string defaultChord = _state.Shortcuts.GetDefaultChord(actionId);
        var dlg = new ShortcutEditDialog(
            _state.Shortcuts,
            ShortcutEditDialog.Mode.FunctionEdit,
            initialChord: initial,
            defaultChord: defaultChord,
            actionId: actionId) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (!_state.Shortcuts.TrySetFunctionChord(actionId, dlg.ResultChord, out string error))
            MessageBox.Show(this, L10n.T(error), "星渡", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void RestoreAllFunctionShortcuts()
    {
        _state.Shortcuts.ResetAllFunctionShortcuts();
    }

    private void OpenFileTransferForSession(RemotePeerSession sess)
    {
        var dev = _state.DeviceBook.Devices.FirstOrDefault(d => d.Id == sess.Id)
                  ?? new ManagedRemoteDevice
                  {
                      Id = sess.Id,
                      Alias = sess.Alias,
                      Target = sess.Target,
                      Port = sess.Port
                  };
        if (_fileTransferDialog != null && _fileTransferDialog.IsLoaded && _fileTransferDialog.Session == sess)
        {
            _fileTransferDialog.Activate();
            return;
        }
        _fileTransferDialog = new FileTransferDialog(dev, sess) { Owner = this };
        _fileTransferDialog.Closed += (_, _) => _fileTransferDialog = null;
        _fileTransferDialog.Show();
    }

    private void InitBossHotkeyHook()
    {
        if (_bossHookAttached) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        _bossHotkeyHwnd = hwnd;
        HwndSource.FromHwnd(hwnd)?.AddHook(BossHotkeyWndProc);
        _bossHookAttached = true;
        UpdateBossHotkeyRegistration();
    }

    private IntPtr BossHotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == BossHotkeyId)
        {
            handled = true;
            Dispatcher.BeginInvoke(new Action(ToggleBossWindows));
        }
        return IntPtr.Zero;
    }

    private void UpdateBossHotkeyRegistration()
    {
        if (_bossHotkeyHwnd == IntPtr.Zero) return;
        if (_bossHotkeyRegistered)
        {
            UnregisterHotKey(_bossHotkeyHwnd, BossHotkeyId);
            _bossHotkeyRegistered = false;
        }
        string text = _state.Shortcuts.GetFunctionChord(FunctionShortcutCatalog.BossKey);
        if (!KeyChord.TryParse(text, out var chord) || chord.IsEmpty) return;
        uint mods = 0;
        if ((chord.Modifiers & ShortcutModifiers.Alt) != 0) mods |= 1;
        if ((chord.Modifiers & ShortcutModifiers.Ctrl) != 0) mods |= 2;
        if ((chord.Modifiers & ShortcutModifiers.Shift) != 0) mods |= 4;
        if ((chord.Modifiers & ShortcutModifiers.Win) != 0) mods |= 8;
        if (mods == 0) return;
        _bossHotkeyRegistered = RegisterHotKey(_bossHotkeyHwnd, BossHotkeyId, mods, (uint)chord.VirtualKey);
    }

    private void ToggleBossWindows()
    {
        if (_bossHiddenWindows.Count > 0)
        {
            var restore = _bossHiddenWindows.ToList();
            _bossHiddenWindows.Clear();
            foreach (var w in restore)
            {
                try
                {
                    w.Show();
                }
                catch { }
            }
            try
            {
                if (!IsVisible) Show();
                Activate();
            }
            catch { }
            return;
        }

        var wins = Application.Current?.Windows.OfType<Window>()
            .Where(w => w.IsVisible && (w is MainWindow || w is ProxyWindow))
            .ToList() ?? new List<Window>();
        if (wins.Count == 0)
        {
            try { Show(); Activate(); } catch { }
            return;
        }
        foreach (var w in wins)
        {
            _bossHiddenWindows.Add(w);
            try { w.Hide(); } catch { }
        }
    }
}
