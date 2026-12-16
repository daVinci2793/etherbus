using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EtherBus.Core;

namespace EtherBus.UI;

internal static class UiElementFactory
{
    public static string GetUiVersion() =>
        typeof(MainWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion?.Split('+')[0] ?? "0.0.0";

    public static TextBlock MakeSectionHeader(string text, Brush fg) =>
        new()
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            Margin = new Thickness(2, 4, 0, 6)
        };

    public static Border MakePill(string text, Brush fg, string bgHex) =>
        new()
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgHex)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontWeight = FontWeights.SemiBold,
                Foreground = fg
            }
        };

    public static (string Text, Brush Fg, string BgHex) FormatSlotBadge(
        GamepadSlotStatus? status, Brush statusOk, Brush statusWarn, Brush fgSecondary)
    {
        if (status is null)
        {
            return ("Idle", fgSecondary, "#222632");
        }

        return status.State switch
        {
            GamepadSlotState.Active => (
                status.PacketsPerSecond > 0 ? $"Active · {status.PacketsPerSecond:0} Hz" : "Active",
                statusOk,
                "#142B22"),
            GamepadSlotState.Conflict => ("Conflict", statusWarn, "#332410"),
            GamepadSlotState.Disconnected => ("Disconnected", statusWarn, "#332410"),
            _ => ("Idle", fgSecondary, "#222632")
        };
    }
}
