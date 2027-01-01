using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Control = System.Windows.Controls.Control;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace XingDu.Views;

using XingDu.Shared;

/// <summary>
/// Verification-code entry dialog used by the Remote Assist page for connecting to a partner device
/// and for setting a custom local access code.
/// </summary>
public sealed class RemoteAssistCodeDialog : Window
{
    private readonly TextBox _codeBox;
    private readonly TextBlock _errorText;
    private readonly CheckBox? _rememberBox;
    private readonly Button _okBtn;
    private readonly bool _customPinMode;

    public string ResultCode => _codeBox.Text.Trim();
    public bool ResultSaveDevice => _rememberBox?.IsChecked == true;

    public static RemoteAssistCodeDialog ForPartner(string targetDisplay, string? alias)
        => new(customPinMode: false, targetDisplay, alias, "");

    public static RemoteAssistCodeDialog ForCustomPin(string currentCode)
        => new(customPinMode: true, "", null, currentCode ?? "");

    private RemoteAssistCodeDialog(bool customPinMode, string targetDisplay, string? alias, string initialCode)
    {
        _customPinMode = customPinMode;
        Title = customPinMode ? L10n.T("assist.custom_pin_title") : L10n.T("assist.code_dialog_title");
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI Symbol, Segoe UI Emoji, Segoe UI");
        SetResourceReference(BackgroundProperty, "AppWindowBg");

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        var titleText = new TextBlock
        {
            Text = Title,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10)
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        root.Children.Add(titleText);

        if (!customPinMode)
        {
            var targetRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 10)
            };
            var targetLabel = new TextBlock
            {
                Text = L10n.T("assist.code_dialog_target"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            targetLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            targetRow.Children.Add(targetLabel);

            var targetValue = new TextBlock
            {
                Text = targetDisplay,
                FontFamily = new FontFamily("Consolas, Segoe UI"),
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            targetValue.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            targetRow.Children.Add(targetValue);

            if (!string.IsNullOrWhiteSpace(alias))
            {
                var aliasText = new TextBlock
                {
                    Text = alias,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0)
                };
                aliasText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                targetRow.Children.Add(aliasText);
            }
            root.Children.Add(targetRow);
        }

        var descText = new TextBlock
        {
            Text = customPinMode
                ? L10n.T("assist.custom_pin_desc")
                : L10n.F("assist.code_dialog_desc", targetDisplay),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        descText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        root.Children.Add(descText);

        _codeBox = new TextBox
        {
            Height = 40,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = customPinMode ? 16 : 18,
            FontWeight = FontWeights.SemiBold,
            MaxLength = customPinMode ? 40 : 64,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(10, 4, 10, 4),
            Text = initialCode,
            Margin = new Thickness(0, 0, 0, 8)
        };
        _codeBox.SetResourceReference(FrameworkElement.StyleProperty, "RoundedTextBoxStyle");
        UiAssist.SetPlaceholder(_codeBox, L10n.T(customPinMode ? "assist.custom_pin_ph" : "assist.code_dialog_ph"));
        _codeBox.TextChanged += (_, _) => UpdateOkEnabled();
        _codeBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                TryAccept();
            }
        };
        root.Children.Add(_codeBox);

        _errorText = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(229, 72, 77)),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 8)
        };
        root.Children.Add(_errorText);

        if (!customPinMode)
        {
            _rememberBox = new CheckBox
            {
                Content = L10n.T("assist.code_dialog_remember"),
                IsChecked = true,
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 16)
            };
            _rememberBox.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
            root.Children.Add(_rememberBox);
        }

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var cancelBtn = new Button
        {
            Content = L10n.T("client.pw_prompt_cancel"),
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true,
            Style = (Style)Application.Current.FindResource("SecondaryButtonStyle")
        };

        _okBtn = new Button
        {
            Content = L10n.T(customPinMode ? "assist.custom_pin_save" : "assist.connect"),
            MinWidth = 84,
            Padding = new Thickness(18, 7, 18, 7),
            IsDefault = true,
            Style = (Style)Application.Current.FindResource("PrimaryButtonStyle")
        };
        _okBtn.Click += (_, _) => TryAccept();

        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(_okBtn);
        root.Children.Add(btnRow);

        Content = root;

        Loaded += (_, _) =>
        {
            _codeBox.Focus();
            _codeBox.SelectAll();
            UpdateOkEnabled();
        };
    }

    private void UpdateOkEnabled()
    {
        _okBtn.IsEnabled = !string.IsNullOrWhiteSpace(_codeBox.Text);
    }

    private void TryAccept()
    {
        string code = ResultCode;
        if (_customPinMode)
        {
            if (code.Length < 6 || code.Length > 40)
            {
                _errorText.Text = L10n.T("assist.err_custom_pin_short");
                _errorText.Visibility = Visibility.Visible;
                return;
            }
        }
        else if (string.IsNullOrEmpty(code))
        {
            return;
        }
        DialogResult = true;
    }
}
