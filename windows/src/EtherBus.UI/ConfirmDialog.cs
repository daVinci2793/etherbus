using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;

namespace EtherBus.UI;

internal sealed class ConfirmDialog : FluentWindow
{
    private ConfirmDialog(
        Window owner,
        string title,
        string message,
        SymbolRegular icon,
        string confirmText,
        ControlAppearance confirmAppearance,
        string cancelText)
    {
        Owner = owner;
        Title = title;
        Width = 440;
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
        var statusWarn = (Brush)owner.FindResource("StatusWarn");
        var statusErr = (Brush)owner.FindResource("StatusErr");

        Background = bgCanvas;
        Foreground = fgPrimary;

        var iconBrush = confirmAppearance == ControlAppearance.Danger
            ? statusErr
            : icon == SymbolRegular.Warning24
                ? statusWarn
                : statusInfo;

        var iconBg = confirmAppearance == ControlAppearance.Danger
            ? new SolidColorBrush(Color.FromRgb(0x2B, 0x14, 0x18))
            : icon == SymbolRegular.Warning24
                ? new SolidColorBrush(Color.FromRgb(0x33, 0x24, 0x10))
                : new SolidColorBrush(Color.FromRgb(0x1B, 0x26, 0x3B));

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

        var body = new StackPanel { Margin = new Thickness(20, 0, 20, 14) };

        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            Background = iconBg,
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new SymbolIcon(icon)
            {
                FontSize = 18,
                Foreground = iconBrush,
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
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 18),
            Child = new System.Windows.Controls.TextBlock
            {
                Text = message,
                FontSize = 13,
                Foreground = fgSecondary,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19
            }
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var btnCancel = new Wpf.Ui.Controls.Button
        {
            Content = cancelText,
            Appearance = ControlAppearance.Secondary,
            Height = 34,
            MinWidth = 88,
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0)
        };
        btnCancel.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(btnCancel);

        var btnConfirm = new Wpf.Ui.Controls.Button
        {
            Content = confirmText,
            Appearance = confirmAppearance,
            Height = 34,
            MinWidth = 96,
            IsDefault = confirmAppearance != ControlAppearance.Danger
        };
        btnConfirm.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(btnConfirm);

        body.Children.Add(buttons);
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        Content = root;
    }

    public static bool Show(
        Window owner,
        string title,
        string message,
        SymbolRegular icon,
        string confirmText,
        ControlAppearance confirmAppearance = ControlAppearance.Primary,
        string cancelText = "Cancel")
    {
        var dialog = new ConfirmDialog(owner, title, message, icon, confirmText, confirmAppearance, cancelText);
        return dialog.ShowDialog() == true;
    }
}
