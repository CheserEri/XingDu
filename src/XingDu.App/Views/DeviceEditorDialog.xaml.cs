using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace XingDu.Views;

using XingDu.Client;
using XingDu.Shared;

public partial class DeviceEditorDialog : Window
{
    public string ResultAlias { get; private set; } = "";
    public string ResultTarget { get; private set; } = "";
    public ushort ResultPort { get; private set; } = 39481;
    public string ResultPassword { get; private set; } = "";
    public string ResultGroup { get; private set; } = "常用";
    public bool ResultFavorite { get; private set; }
    public string ResultNotes { get; private set; } = "";
    private bool _isPasswordRevealed;
    private bool _syncingPw;
    private bool _isAccountDevice;
    private string _existingTarget = "";
    private ushort _existingPort = 39481;
    private string _existingServerName = "";

    public DeviceEditorDialog(ManagedRemoteDevice? existing = null)
    {
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int roundPref = Win32Interop.DWMWCP_ROUND;
            Win32Interop.DwmSetWindowAttribute(hwnd, Win32Interop.DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPref, sizeof(int));
        };

        foreach (var g in DeviceBookStore.DefaultGroups)
            GroupCombo.Items.Add(L10n.DisplayGroupTag(g));

        if (existing != null)
        {
            DialogHeading.Text = L10n.T("editor.edit_heading");
            Title = L10n.T("editor.edit_heading");
            AliasBox.Text = existing.Alias;
            _isAccountDevice = existing.IsAccountDevice;
            _existingTarget = existing.Target;
            _existingPort = existing.Port;
            _existingServerName = (existing.ReportedDeviceName ?? "").Trim();
            if (_existingServerName.Length == 0)
                _existingServerName = (existing.ServerDeviceName ?? "").Trim();
            if (_isAccountDevice)
            {
                // 账号设备不展示设备码/地址：名称占位并锁定，保存时保留原目标与端口
                TargetBox.Text = existing.Alias;
                TargetBox.IsEnabled = false;
                PortBox.Text = existing.Port.ToString();
                PortBox.IsEnabled = false;
                ResetAliasBtn.Visibility = Visibility.Visible;
            }
            else
            {
                TargetBox.Text = DeviceCodeFormatter.FormatInput(existing.Target);
                PortBox.Text = existing.Port.ToString();
            }
            _syncingPw = true;
            PasswordBox.Text = existing.SavedPassword;
            PasswordSecureBox.Password = existing.SavedPassword;
            _syncingPw = false;
            GroupCombo.Text = L10n.DisplayGroupTag(string.IsNullOrWhiteSpace(existing.GroupTag) ? "常用" : existing.GroupTag);
            NotesBox.Text = existing.Notes;
            FavoriteCheck.IsChecked = existing.IsFavorite;
        }
        else
        {
            GroupCombo.SelectedIndex = 0;
        }

        TargetBox.TextChanged += (_, _) => UpdateSaveEnabled();
        UpdateSaveEnabled();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void UpdateSaveEnabled()
    {
        SaveBtn.IsEnabled = _isAccountDevice || !string.IsNullOrEmpty(DeviceCodeFormatter.SanitizeForUse(TargetBox.Text));
    }

    private void PasswordSecureBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPw) return;
        _syncingPw = true;
        PasswordBox.Text = PasswordSecureBox.Password;
        _syncingPw = false;
    }

    private void PasswordBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_syncingPw) return;
        _syncingPw = true;
        PasswordSecureBox.Password = PasswordBox.Text;
        _syncingPw = false;
    }

    private void ToggleDialogPwEyeBtn_Click(object sender, RoutedEventArgs e)
    {
        _isPasswordRevealed = !_isPasswordRevealed;
        PasswordBox.Visibility = _isPasswordRevealed ? Visibility.Visible : Visibility.Collapsed;
        PasswordSecureBox.Visibility = _isPasswordRevealed ? Visibility.Collapsed : Visibility.Visible;
        ToggleDialogPwEyeBtn.Content = _isPasswordRevealed ? "\uE7B3" : "\uE890";
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ResetAliasBtn_Click(object sender, RoutedEventArgs e)
    {
        // 恢复服务器返回的默认设备名；保存时设备簿会清除自定义别名标记
        AliasBox.Text = string.IsNullOrWhiteSpace(_existingServerName)
            ? L10n.T("account.device_default")
            : _existingServerName;
    }

    private void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        string cleanTarget = DeviceCodeFormatter.SanitizeForUse(TargetBox.Text);
        if (!_isAccountDevice && string.IsNullOrEmpty(cleanTarget)) return;

        ResultAlias = AliasBox.Text.Trim();
        ResultTarget = _isAccountDevice ? _existingTarget : cleanTarget;
        ResultPort = _isAccountDevice
            ? _existingPort
            : (ushort.TryParse(PortBox.Text.Trim(), out ushort p) && p > 0 ? p : (ushort)39481);
        string rawPw = _isPasswordRevealed ? PasswordBox.Text : PasswordSecureBox.Password;
        ResultPassword = rawPw.Trim();
        ResultGroup = L10n.CanonicalGroupTag(GroupCombo.Text);
        ResultFavorite = FavoriteCheck.IsChecked == true;
        ResultNotes = NotesBox.Text.Trim();

        DialogResult = true;
        Close();
    }
}
