using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using XingDu.App;
using XingDu.Shared;

namespace XingDu.Views;

public partial class AccountDialog : Window
{
    private readonly AppState _state;

    public AccountDialog(AppState state)
    {
        _state = state;
        InitializeComponent();

        ServerBox.Text = _state.AccountServerUrl;
        AutoHostCheck.IsChecked = _state.AccountAutoHost;
        RefreshView();
    }

    private void RefreshView()
    {
        bool loggedIn = _state.IsAccountLoggedIn;
        LoginPanel.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
        LoggedInPanel.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
        if (!loggedIn)
        {
            ErrorText.Visibility = Visibility.Collapsed;
            return;
        }
        string status = !string.IsNullOrWhiteSpace(_state.AccountErrorText)
            ? _state.AccountErrorText
            : (_state.AccountStatusText ?? "");
        LoggedInDesc.Text = L10n.F("account.logged_in_desc", _state.AccountUsername, _state.AccountServerUrl, status);
    }

    private void SetBusy(bool busy, string message = "")
    {
        LoginBtn.IsEnabled = !busy;
        RegisterBtn.IsEnabled = !busy;
        LogoutBtn.IsEnabled = !busy;
        ServerBox.IsEnabled = !busy;
        UsernameBox.IsEnabled = !busy;
        PasswordBox.IsEnabled = !busy;
        if (busy)
        {
            ErrorText.Text = message;
            ErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyCommonInputs()
    {
        _state.AccountServerUrl = AccountApiClient.NormalizeServerUrl(ServerBox.Text);
        _state.AccountAutoHost = AutoHostCheck.IsChecked == true;
    }

    private async void LoginBtn_Click(object sender, RoutedEventArgs e)
    {
        string username = UsernameBox.Text.Trim();
        string password = PasswordBox.Password;
        if (string.IsNullOrEmpty(username))
        {
            ShowError(L10n.T("account.err_empty_username"));
            return;
        }
        if (string.IsNullOrEmpty(password))
        {
            ShowError(L10n.T("account.err_empty_password"));
            return;
        }
        ApplyCommonInputs();
        SetBusy(true, L10n.T("account.logging_in"));
        var result = await _state.AccountLoginAsync(_state.AccountServerUrl, username, password);
        SetBusy(false);
        if (!result.Ok)
        {
            ShowError(result.Error);
            return;
        }
        RefreshView();
    }

    private async void RegisterBtn_Click(object sender, RoutedEventArgs e)
    {
        string username = UsernameBox.Text.Trim();
        string password = PasswordBox.Password;
        if (string.IsNullOrEmpty(username))
        {
            ShowError(L10n.T("account.err_empty_username"));
            return;
        }
        if (string.IsNullOrEmpty(password))
        {
            ShowError(L10n.T("account.err_empty_password"));
            return;
        }
        ApplyCommonInputs();
        SetBusy(true, L10n.T("account.registering"));
        var result = await _state.AccountRegisterAsync(_state.AccountServerUrl, username, password);
        SetBusy(false);
        if (!result.Ok)
        {
            ShowError(result.Error);
            return;
        }
        RefreshView();
    }

    private async void LogoutBtn_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        await _state.AccountLogoutAsync();
        SetBusy(false);
        RefreshView();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }
}
