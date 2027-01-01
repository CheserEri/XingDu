using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace XingDu.Views;

using XingDu.Shared;

public partial class ShortcutEditDialog : Window
{
    public enum Mode
    {
        ControllerAdd,
        ControllerEdit,
        FunctionEdit
    }

    private readonly Mode _mode;
    private readonly KeyboardShortcutManager _manager;
    private readonly string _actionId;
    private readonly int _controllerIndex;
    private readonly string _initialChord;
    private readonly string _defaultChord;
    private string _currentChord = "";

    public string ResultChord { get; private set; } = "";
    public bool ResultDeleted { get; private set; }

    public ShortcutEditDialog(
        KeyboardShortcutManager manager,
        Mode mode,
        string initialChord = "",
        string defaultChord = "",
        string actionId = "",
        int controllerIndex = -1)
    {
        InitializeComponent();
        _manager = manager;
        _mode = mode;
        _initialChord = (initialChord ?? "").Trim();
        _defaultChord = (defaultChord ?? "").Trim();
        _actionId = actionId;
        _controllerIndex = controllerIndex;
        _currentChord = _initialChord;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int roundPref = Win32Interop.DWMWCP_ROUND;
            Win32Interop.DwmSetWindowAttribute(hwnd, Win32Interop.DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPref, sizeof(int));
        };

        TitleText.Text = mode switch
        {
            Mode.ControllerAdd => L10n.T("kbd.dialog.add_controller"),
            Mode.ControllerEdit => L10n.T("kbd.dialog.edit_controller"),
            _ => L10n.T(FunctionShortcutCatalog.GetTitleKey(actionId))
        };
        Title = TitleText.Text;
        HintText.Text = L10n.T("kbd.dialog.hint");
        PlaceholderText.Text = L10n.T("kbd.dialog.placeholder");
        CancelBtn.Content = L10n.T("kbd.dialog.cancel");
        DeleteBtn.Content = L10n.T("kbd.dialog.delete");
        ResetBtn.Content = L10n.T("kbd.dialog.reset");
        ConfirmBtn.Content = L10n.T(mode == Mode.ControllerAdd ? "kbd.dialog.create" : "kbd.dialog.save");
        DeleteBtn.Visibility = mode == Mode.ControllerEdit ? Visibility.Visible : Visibility.Collapsed;
        ResetBtn.Visibility = mode == Mode.FunctionEdit ? Visibility.Visible : Visibility.Collapsed;

        PreviewKeyDown += OnDialogPreviewKeyDown;
        RenderChord();
        UpdateButtons();

        Loaded += (_, _) =>
        {
            try { Focus(); } catch { }
        };
    }

    private void OnDialogPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System)
        {
            e.Handled = true;
            return;
        }

        if (key == Key.Escape)
        {
            e.Handled = true;
            Cancel();
            return;
        }

        if (key == Key.Back)
        {
            e.Handled = true;
            _currentChord = "";
            SetError("");
            RenderChord();
            UpdateButtons();
            return;
        }

        e.Handled = true;
        if (!KeyChord.TryCapture(key, Keyboard.Modifiers, out var chord, out string captureError))
        {
            SetError(L10n.T(string.IsNullOrEmpty(captureError) ? KeyShortcutErrors.Unsupported : captureError));
            return;
        }

        string canonical = chord.Canonical;
        string? conflict = _manager.FindConflict(
            canonical,
            ignoreActionId: _mode == Mode.FunctionEdit ? _actionId : null,
            ignoreControllerIndex: _mode == Mode.ControllerEdit ? _controllerIndex : null);
        if (conflict != null)
        {
            SetError(L10n.T(conflict));
            return;
        }

        _currentChord = canonical;
        SetError("");
        RenderChord();
        UpdateButtons();
    }

    private void RenderChord()
    {
        ChipsPanel.Children.Clear();
        if (string.IsNullOrEmpty(_currentChord))
        {
            PlaceholderText.Visibility = Visibility.Visible;
            ChipsPanel.Visibility = Visibility.Collapsed;
            return;
        }
        PlaceholderText.Visibility = Visibility.Collapsed;
        ChipsPanel.Visibility = Visibility.Visible;

        foreach (string part in _currentChord.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var chip = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xE8, 0xF3, 0xFF)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(4, 0, 4, 0),
                Child = new TextBlock
                {
                    Text = part,
                    FontSize = 14,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            ChipsPanel.Children.Add(chip);
        }
    }

    private void SetError(string message)
    {
        ErrorText.Text = message ?? "";
        ErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateButtons()
    {
        switch (_mode)
        {
            case Mode.ControllerAdd:
                ConfirmBtn.IsEnabled = !string.IsNullOrEmpty(_currentChord);
                break;
            case Mode.ControllerEdit:
                ResetBtn.IsEnabled = false;
                ConfirmBtn.IsEnabled = !string.IsNullOrEmpty(_currentChord);
                break;
            default:
                ConfirmBtn.IsEnabled = !string.Equals(_currentChord, _initialChord, StringComparison.OrdinalIgnoreCase);
                ResetBtn.IsEnabled = !string.Equals(_currentChord, _defaultChord, StringComparison.OrdinalIgnoreCase);
                break;
        }
    }

    private void ConfirmBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_mode != Mode.FunctionEdit && string.IsNullOrEmpty(_currentChord)) return;
        ResultChord = _currentChord;
        ResultDeleted = false;
        DialogResult = true;
        Close();
    }

    private void ResetBtn_Click(object sender, RoutedEventArgs e)
    {
        ResultChord = _defaultChord;
        ResultDeleted = false;
        DialogResult = true;
        Close();
    }

    private void DeleteBtn_Click(object sender, RoutedEventArgs e)
    {
        ResultChord = "";
        ResultDeleted = true;
        DialogResult = true;
        Close();
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => Cancel();

    private void Cancel()
    {
        ResultChord = "";
        ResultDeleted = false;
        DialogResult = false;
        Close();
    }
}
