using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EtherBus.Core;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace EtherBus.UI;

public partial class MainWindow : FluentWindow
{
    private readonly EtherBusIpcClient _ipc = new();
    private ServiceSnapshot? _lastSnapshot;

    public MainWindow()
    {
        InitializeComponent();
        ApplicationAccentColorManager.Apply(
            Color.FromRgb(0x3B, 0x82, 0xF6),
            ApplicationTheme.Dark);

        Loaded += async (_, _) => await ConnectOrStartSidecarAsync();
    }

    private async Task ConnectOrStartSidecarAsync()
    {
        var health = await _ipc.GetHealthAsync();
        if (!health.IsSuccess)
        {
            TryStartEphemeralSidecar();
            await Task.Delay(700);
            health = await _ipc.GetHealthAsync();
        }

        UpdateServiceBadge(health);
        if (health.IsSuccess)
            await RefreshSnapshotAsync();
        else
            RenderOfflineCard();
    }

    private void TryStartEphemeralSidecar()
    {
        var svcExe = ResolveServiceExe();
        if (svcExe is null) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = svcExe,
                Arguments = $"--ephemeral --parent-pid {Environment.ProcessId}",
                WorkingDirectory = Path.GetDirectoryName(svcExe)!,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            SetStatus("Started ephemeral EtherBus.Service sidecar.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not launch sidecar: {ex.Message}");
        }
    }

    private static string? ResolveServiceExe()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "EtherBus.Service.exe"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\EtherBus.Service\bin\Release\net10.0\EtherBus.Service.exe")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\EtherBus.Service\bin\Debug\net10.0\EtherBus.Service.exe")),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus", "EtherBus.Service.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private void UpdateServiceBadge(Result<ServiceHealth> health)
    {
        if (health.IsSuccess)
        {
            var h = health.Value!;
            txtServiceBadge.Text = h.IsElevated ? $"Service · PID {h.Pid}" : $"Sidecar · PID {h.Pid}";
            txtServiceBadge.Foreground = (Brush)FindResource("StatusOk");
            badgeService.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x2B, 0x22));
            txtServiceDetails.Text = $"Connected to EtherBus.Service v{h.Version} (PID {h.Pid}, Account: {h.ServiceAccount}, Elevated: {h.IsElevated}).";
        }
        else
        {
            txtServiceBadge.Text = "Daemon Offline";
            txtServiceBadge.Foreground = (Brush)FindResource("StatusWarn");
            badgeService.Background = new SolidColorBrush(Color.FromRgb(0x33, 0x24, 0x10));
            txtServiceDetails.Text = $"EtherBus.Service is not reachable on \\\\.\\pipe\\{IpcConstants.PipeName} ({health.ErrorMessage}).";
        }
    }

    private async Task RefreshSnapshotAsync()
    {
        var health = await _ipc.GetHealthAsync();
        UpdateServiceBadge(health);
        if (!health.IsSuccess)
        {
            RenderOfflineCard();
            return;
        }

        var snap = await _ipc.GetSnapshotAsync();
        if (!snap.IsSuccess)
        {
            SetStatus($"Snapshot failed: {snap.ErrorMessage}");
            return;
        }

        _lastSnapshot = snap.Value!;
        RenderSnapshot(_lastSnapshot);
        SetStatus($"Synced snapshot v{_lastSnapshot.Version} ({_lastSnapshot.AttachedDevices.Count} attached, {_lastSnapshot.DiscoveredHosts.Count} host(s)).");
    }

    private void RenderOfflineCard()
    {
        panelCards.Children.Clear();
        panelCards.Children.Add(new Border
        {
            Background = (Brush)FindResource("BgPanel"),
            BorderBrush = (Brush)FindResource("BorderSubtle"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(20),
            Child = new System.Windows.Controls.TextBlock
            {
                Text = "EtherBus.Service is offline. Open Daemon & Service to start an ephemeral sidecar or install the Windows Service.",
                Foreground = (Brush)FindResource("FgSecondary"),
                TextWrapping = TextWrapping.Wrap
            }
        });
    }

    private void RenderSnapshot(ServiceSnapshot snap)
    {
        panelCards.Children.Clear();
        var bgPanel = (Brush)FindResource("BgPanel");
        var bgRow = (Brush)FindResource("BgRow");
        var border = (Brush)FindResource("BorderSubtle");
        var fgPrimary = (Brush)FindResource("FgPrimary");
        var fgSecondary = (Brush)FindResource("FgSecondary");
        var statusOk = (Brush)FindResource("StatusOk");
        var statusWarn = (Brush)FindResource("StatusWarn");

        if (snap.AttachedDevices.Count > 0)
        {
            panelCards.Children.Add(MakeSectionHeader($"ATTACHED ON THIS PC ({snap.AttachedDevices.Count})", statusOk));
            foreach (var dev in snap.AttachedDevices)
            {
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new System.Windows.Controls.TextBlock { Text = dev.Description, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary, VerticalAlignment = VerticalAlignment.Center });
                info.Children.Add(MakePill($"PORT {dev.Port}", statusOk, "#142B22"));
                info.Children.Add(MakePill($"{dev.ServerIp} · {dev.BusId}", fgSecondary, "#222632"));
                Grid.SetColumn(info, 0);
                row.Children.Add(info);

                var btnDetach = new Wpf.Ui.Controls.Button { Content = "Detach", Appearance = ControlAppearance.Secondary, Height = 30 };
                var port = dev.Port;
                btnDetach.Click += async (_, _) =>
                {
                    var res = await _ipc.DetachPortAsync(port);
                    SetStatus(res.IsSuccess ? $"Detached port {port}." : $"Detach failed: {res.ErrorMessage}");
                    await RefreshSnapshotAsync();
                };
                Grid.SetColumn(btnDetach, 1);
                row.Children.Add(btnDetach);

                panelCards.Children.Add(new Border
                {
                    Background = bgPanel,
                    BorderBrush = statusOk,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(14, 10, 14, 10),
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = row
                });
            }
        }

        if (snap.DiscoveredHosts.Count == 0)
        {
            panelCards.Children.Add(new Border
            {
                Background = bgPanel,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(24),
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = "No remote USB/IP hosts queried yet. Enter a host IP above (for example 10.10.30.175) and click Query Host.",
                    Foreground = fgSecondary,
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            });
            return;
        }

        panelCards.Children.Add(MakeSectionHeader($"REMOTE HOSTS ({snap.DiscoveredHosts.Count})", fgSecondary));
        foreach (var host in snap.DiscoveredHosts)
        {
            var hostStack = new StackPanel();
            var hdr = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            hdr.Children.Add(new System.Windows.Controls.TextBlock { Text = host.ServerIp, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary, VerticalAlignment = VerticalAlignment.Center });
            hdr.Children.Add(MakePill($"{host.LatencyMs:F1} ms", statusOk, "#142B22"));
            hdr.Children.Add(MakePill($"{host.Devices.Count} device{(host.Devices.Count == 1 ? "" : "s")}", fgSecondary, "#222632"));
            hostStack.Children.Add(hdr);
            hostStack.Children.Add(new Separator { Background = border, Margin = new Thickness(0, 10, 0, 6) });

            foreach (var dev in host.Devices)
            {
                bool isFav = snap.Favorites.Any(f =>
                    string.Equals(f.ServerIp, host.ServerIp, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(f.BusId, dev.BusId, StringComparison.OrdinalIgnoreCase));

                var rowGrid = new Grid();
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(new System.Windows.Controls.TextBlock { Text = dev.Description, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary });
                var meta = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
                var busPill = MakePill($"BUS {dev.BusId}", fgSecondary, "#222632");
                busPill.Margin = new Thickness(0, 0, 6, 0);
                meta.Children.Add(busPill);
                if (!string.IsNullOrEmpty(dev.HardwareId))
                    meta.Children.Add(new System.Windows.Controls.TextBlock { Text = dev.HardwareId, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11.5, Foreground = fgSecondary, VerticalAlignment = VerticalAlignment.Center });
                left.Children.Add(meta);
                Grid.SetColumn(left, 0);
                rowGrid.Children.Add(left);

                var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var btnFav = new Wpf.Ui.Controls.Button
                {
                    Icon = new SymbolIcon(SymbolRegular.Star20) { Filled = isFav },
                    Appearance = ControlAppearance.Transparent,
                    Foreground = isFav ? statusWarn : fgSecondary,
                    ToolTip = isFav ? "Remove from Favorites" : "Save as Favorite (auto-attach during stream)",
                    Height = 30,
                    Width = 34,
                    Padding = new Thickness(0),
                    Margin = new Thickness(0, 0, 6, 0)
                };
                btnFav.Click += async (_, _) =>
                {
                    if (isFav)
                        await _ipc.RemoveFavoriteAsync(host.ServerIp, dev.BusId);
                    else
                        await _ipc.SaveFavoriteAsync(new SavedFavorite(host.ServerIp, dev.BusId, dev.Description, dev.HardwareId, FavoriteAttachPolicy.OnlyDuringStream));
                    await RefreshSnapshotAsync();
                };
                right.Children.Add(btnFav);

                var btnAttach = new Wpf.Ui.Controls.Button
                {
                    Content = "Attach",
                    Appearance = ControlAppearance.Primary,
                    Height = 30,
                    MinWidth = 76
                };
                btnAttach.Click += async (_, _) =>
                {
                    var res = await _ipc.AttachDeviceAsync(host.ServerIp, dev.BusId, dev.Description);
                    SetStatus(res.IsSuccess ? $"Attached {dev.Description} ({dev.BusId})." : $"Attach failed: {res.ErrorMessage}");
                    await RefreshSnapshotAsync();
                };
                right.Children.Add(btnAttach);

                Grid.SetColumn(right, 1);
                rowGrid.Children.Add(right);

                hostStack.Children.Add(new Border
                {
                    Background = bgRow,
                    BorderBrush = border,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 4, 0, 0),
                    Child = rowGrid
                });
            }

            panelCards.Children.Add(new Border
            {
                Background = bgPanel,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 12),
                Child = hostStack
            });
        }
    }

    private static System.Windows.Controls.TextBlock MakeSectionHeader(string text, Brush fg) =>
        new() { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = fg, Margin = new Thickness(2, 4, 0, 6) };

    private static Border MakePill(string text, Brush fg, string bgHex) =>
        new()
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgHex)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new System.Windows.Controls.TextBlock
            {
                Text = text,
                FontSize = 11,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontWeight = FontWeights.SemiBold,
                Foreground = fg
            }
        };

    private void SetStatus(string text) => txtStatus.Text = text;

    private async void BtnQueryHost_Click(object sender, RoutedEventArgs e)
    {
        var ip = txtHostIp.Text.Trim();
        SetStatus($"Querying {ip} via EtherBus.Service...");
        var res = await _ipc.QueryHostAsync(ip);
        if (!res.IsSuccess)
        {
            SetStatus($"Query failed: {res.ErrorMessage}");
            return;
        }
        await RefreshSnapshotAsync();
    }

    private void TxtHostIp_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) BtnQueryHost_Click(sender, e);
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshSnapshotAsync();

    private async void BtnStartSidecar_Click(object sender, RoutedEventArgs e)
    {
        TryStartEphemeralSidecar();
        await Task.Delay(700);
        await RefreshSnapshotAsync();
    }

    private void NavDevices_Click(object sender, RoutedEventArgs e)
    {
        viewDevices.Visibility = Visibility.Visible;
        viewService.Visibility = Visibility.Collapsed;
        navDevices.Appearance = ControlAppearance.Secondary;
        navService.Appearance = ControlAppearance.Transparent;
    }

    private void NavService_Click(object sender, RoutedEventArgs e)
    {
        viewDevices.Visibility = Visibility.Collapsed;
        viewService.Visibility = Visibility.Visible;
        navDevices.Appearance = ControlAppearance.Transparent;
        navService.Appearance = ControlAppearance.Secondary;
    }
}
