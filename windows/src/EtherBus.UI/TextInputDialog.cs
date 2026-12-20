using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Wpf.Ui.Controls;

namespace EtherBus.UI;

internal sealed class TextInputDialog : FluentWindow
{
    private readonly Wpf.Ui.Controls.TextBox _input;
    private readonly CheckBox? _optionCheck;

    private TextInputDialog(
        Window owner,
        string title,
        string description,
        string placeholder,
        string initialValue,
        int maxLength,
        SymbolRegular icon,
        string confirmText,
        string? checkboxText = null)
    {
        Owner = owner;
        Title = title;
        Width = 460;
        MinHeight = 0;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowBackdropType = WindowBackdropType.Mica;
        WindowCornerPreference = WindowCornerPreference.Round;
        ExtendsContentIntoTitleBar = true;

        var bgCanvas = (Brush)owner.FindResource("BgCanvas");
        var bgPanel = (Brush)owner.FindResource("BgPanel");
        var borderSubtle = (Brush)owner.FindResource("BorderSubtle");
        var fgPrimary = (Brush)owner.FindResource("FgPrimary");
        var fgSecondary = (Brush)owner.FindResource("FgSecondary");
        var statusInfo = (Brush)owner.FindResource("StatusInfo");

        Background = bgCanvas;
        Foreground = fgPrimary;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleBar = new TitleBar
        {
            ShowMaximize = false,
            ShowMinimize = false,
            ShowClose = true,
            Padding = new Thickness(0)
        };
        Grid.SetRow(titleBar, 0);
        root.Children.Add(titleBar);

        var body = new StackPanel { Margin = new Thickness(20, 0, 20, 18) };

        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x26, 0x3B)),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new SymbolIcon(icon)
            {
                FontSize = 18,
                Foreground = statusInfo,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        });
        header.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = title,
            FontSize = 16.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = fgPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(header);

        body.Children.Add(new Border
        {
            Background = bgPanel,
            BorderBrush = borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 14),
            Child = new System.Windows.Controls.TextBlock
            {
                Text = description,
                FontSize = 12.5,
                Foreground = fgSecondary,
                TextWrapping = TextWrapping.Wrap
            }
        });

        _input = new Wpf.Ui.Controls.TextBox
        {
            Text = initialValue,
            PlaceholderText = placeholder,
            MaxLength = maxLength,
            Height = 36,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, checkboxText is null ? 18 : 10)
        };
        System.Windows.Automation.AutomationProperties.SetName(_input, title);
        _input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                DialogResult = true;
                Close();
            }
            else if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
            }
        };
        body.Children.Add(_input);

        if (!string.IsNullOrWhiteSpace(checkboxText))
        {
            _optionCheck = new CheckBox
            {
                Content = checkboxText,
                IsChecked = false,
                FontSize = 12.5,
                Foreground = fgSecondary,
                Margin = new Thickness(2, 0, 0, 16)
            };
            body.Children.Add(_optionCheck);
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var btnCancel = new Wpf.Ui.Controls.Button
        {
            Content = "Cancel",
            Appearance = ControlAppearance.Secondary,
            Height = 34,
            MinWidth = 84,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        btnCancel.Click += (_, _) =>
        {
            DialogResult = false;
            Close();
        };

        var btnConfirm = new Wpf.Ui.Controls.Button
        {
            Content = confirmText,
            Appearance = ControlAppearance.Primary,
            Height = 34,
            MinWidth = 96,
            IsDefault = true
        };
        btnConfirm.Click += (_, _) =>
        {
            DialogResult = true;
            Close();
        };

        actions.Children.Add(btnCancel);
        actions.Children.Add(btnConfirm);
        body.Children.Add(actions);

        Grid.SetRow(body, 1);
        root.Children.Add(body);
        Content = root;

        Loaded += (_, _) =>
        {
            _input.Focus();
            _input.SelectAll();
        };
    }

    public static (bool Confirmed, string Value) PromptNickname(
        Window owner,
        string hostSummary,
        string shortFingerprint,
        string? currentNickname)
    {
        var dlg = new TextInputDialog(
            owner,
            title: "Host Nickname",
            description: $"Assign a friendly name for {hostSummary} ({shortFingerprint}). The name follows this host's verified fingerprint across IP changes. Leave blank to clear.",
            placeholder: "e.g. Living Room Pi",
            initialValue: currentNickname ?? string.Empty,
            maxLength: EtherBus.Core.HostNicknamePolicy.MaxLength,
            icon: SymbolRegular.Edit24,
            confirmText: "Save");

        bool ok = dlg.ShowDialog() == true;
        return (ok, dlg._input.Text.Trim());
    }

    public static (bool Confirmed, string NewHost, bool KeepOldAlias) PromptMigrateHost(
        Window owner,
        string currentHost,
        string shortFingerprint)
    {
        var dlg = new TextInputDialog(
            owner,
            title: "Migrate Host IP",
            description: $"Move paired peer {currentHost} ({shortFingerprint}) to a new IP or hostname. EtherBus verifies this peer's TLS fingerprint and credential at the new address before updating pairings, favorites, default host, and gamepad slots.",
            placeholder: "New IP or hostname (e.g. 198.51.100.10)",
            initialValue: string.Empty,
            maxLength: 253,
            icon: SymbolRegular.ArrowSwap24,
            confirmText: "Verify & Migrate",
            checkboxText: $"Keep {currentHost} as an alternate alias");

        bool ok = dlg.ShowDialog() == true;
        return (ok, dlg._input.Text.Trim(), dlg._optionCheck?.IsChecked == true);
    }
}
