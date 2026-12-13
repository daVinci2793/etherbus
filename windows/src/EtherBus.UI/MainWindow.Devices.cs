using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EtherBus.Core;
using Wpf.Ui.Controls;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace EtherBus.UI;

public partial class MainWindow
{
    private void RenderOfflineCard()
    {
        _renderedSnapshot = null;
        _hostLatencyLabels.Clear();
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
        _hostLatencyLabels.Clear();
        panelCards.Children.Clear();
        var bgPanel = (Brush)FindResource("BgPanel");
        var bgRow = (Brush)FindResource("BgRow");
        var border = (Brush)FindResource("BorderSubtle");
        var fgPrimary = (Brush)FindResource("FgPrimary");
        var fgSecondary = (Brush)FindResource("FgSecondary");
        var statusOk = (Brush)FindResource("StatusOk");
        var statusWarn = (Brush)FindResource("StatusWarn");

        if (!string.IsNullOrWhiteSpace(snap.PortEnumerationError))
        {
            var warnContent = new StackPanel();
            warnContent.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "USB/IP port status unavailable",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = statusWarn
            });
            warnContent.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = snap.PortEnumerationError,
                FontSize = 12,
                Foreground = fgSecondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });
            panelCards.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x1F, 0x0D)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x92, 0x40, 0x0E)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 0, 12),
                Child = warnContent
            });
        }

        if (snap.AttachedDevices.Count > 0)
        {
            panelCards.Children.Add(UiElementFactory.MakeSectionHeader($"ATTACHED ON THIS PC ({snap.AttachedDevices.Count})", statusOk));
            foreach (var dev in snap.AttachedDevices)
            {
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var displayName = dev.Description;
                if (displayName.Contains("unknown", StringComparison.OrdinalIgnoreCase))
                {
                    var betterName = snap.DiscoveredHosts
                        .SelectMany(h => h.Devices)
                        .FirstOrDefault(d =>
                            string.Equals(d.ServerIp, dev.ServerIp, StringComparison.OrdinalIgnoreCase) &&
                            (string.Equals(d.BusId, dev.BusId, StringComparison.OrdinalIgnoreCase) ||
                             (!string.IsNullOrEmpty(dev.HardwareId) && string.Equals(d.HardwareId, dev.HardwareId, StringComparison.OrdinalIgnoreCase))))
                        ?.Description
                        ?? snap.Favorites.FirstOrDefault(f =>
                            !string.IsNullOrEmpty(dev.HardwareId) &&
                            string.Equals(f.HardwareId, dev.HardwareId, StringComparison.OrdinalIgnoreCase))
                        ?.Description;
                    if (!string.IsNullOrWhiteSpace(betterName))
                        displayName = betterName;
                }

                var info = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new System.Windows.Controls.TextBlock { Text = displayName, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary, VerticalAlignment = VerticalAlignment.Center });
                info.Children.Add(UiElementFactory.MakePill($"PORT {dev.Port}", statusOk, "#142B22"));
                info.Children.Add(UiElementFactory.MakePill($"{dev.ServerIp} · {dev.BusId}", fgSecondary, "#222632"));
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
                Margin = new Thickness(0, 0, 0, 12),
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = "No remote USB/IP hosts queried yet. Scan the LAN or enter a host IP above and click Query Host.",
                    Foreground = fgSecondary,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }
        else
        {
            panelCards.Children.Add(UiElementFactory.MakeSectionHeader($"REMOTE HOSTS ({snap.DiscoveredHosts.Count})", fgSecondary));
            foreach (var host in snap.DiscoveredHosts)
            {
                var hostStack = new StackPanel();
                var hdr = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                hdr.Children.Add(new System.Windows.Controls.TextBlock { Text = host.ServerIp, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary, VerticalAlignment = VerticalAlignment.Center });
                var latencyPill = UiElementFactory.MakePill($"{host.LatencyMs:F1} ms", statusOk, "#142B22");
                _hostLatencyLabels[host.ServerIp] = (System.Windows.Controls.TextBlock)latencyPill.Child;
                hdr.Children.Add(latencyPill);
                hdr.Children.Add(UiElementFactory.MakePill($"{host.Devices.Count} device{(host.Devices.Count == 1 ? "" : "s")}", fgSecondary, "#222632"));
                hostStack.Children.Add(hdr);
                hostStack.Children.Add(new Separator { Background = border, Margin = new Thickness(0, 10, 0, 6) });

                foreach (var dev in host.Devices)
                {
                    bool isFav = snap.Favorites.Any(f =>
                        string.Equals(f.ServerIp, host.ServerIp, StringComparison.OrdinalIgnoreCase) &&
                        (string.Equals(f.BusId, dev.BusId, StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrEmpty(dev.HardwareId) &&
                          string.Equals(f.HardwareId, dev.HardwareId, StringComparison.OrdinalIgnoreCase))));

                    bool isAttached = snap.AttachedDevices.Any(a =>
                        string.Equals(a.ServerIp, host.ServerIp, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(a.BusId, dev.BusId, StringComparison.OrdinalIgnoreCase));

                    var rowGrid = new Grid();
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                    left.Children.Add(new System.Windows.Controls.TextBlock { Text = dev.Description, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary });
                    var meta = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
                    var busPill = UiElementFactory.MakePill($"BUS {dev.BusId}", fgSecondary, "#222632");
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
                            await _ipc.RemoveFavoriteAsync(host.ServerIp, dev.BusId, dev.HardwareId);
                        else
                        {
                            var saved = await _ipc.SaveFavoriteAsync(new SavedFavorite(host.ServerIp, dev.BusId, dev.Description, dev.HardwareId, dev.HostPolicy ?? FavoriteAttachPolicy.OnlyDuringStream));
                            SetStatus(!saved.IsSuccess ? saved.ErrorMessage : saved.Value!.RemotePolicyError is { } error
                                ? $"Favorite saved locally. Host policy: {error}" : "Favorite and host policy saved.");
                        }
                        await RefreshSnapshotAsync();
                    };
                    right.Children.Add(btnFav);

                    var btnAttach = new Wpf.Ui.Controls.Button
                    {
                        Content = isAttached ? "Attached" : "Attach",
                        Appearance = isAttached ? ControlAppearance.Secondary : ControlAppearance.Primary,
                        IsEnabled = !isAttached,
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

        if (snap.Favorites.Count > 0)
        {
            var statusInfo = (Brush)FindResource("StatusInfo");
            panelCards.Children.Add(UiElementFactory.MakeSectionHeader($"SAVED FAVORITES ({snap.Favorites.Count})", statusWarn));
            foreach (var fav in snap.Favorites)
            {
                var fGrid = new Grid();
                fGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                fGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var fLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                fLeft.Children.Add(new System.Windows.Controls.TextBlock { Text = fav.Description, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary });
                var fMeta = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
                var addrPill = UiElementFactory.MakePill($"{fav.ServerIp} · {fav.BusId}", fgSecondary, "#222632");
                addrPill.Margin = new Thickness(0, 0, 6, 0);
                fMeta.Children.Add(addrPill);
                if (!string.IsNullOrEmpty(fav.HardwareId))
                    fMeta.Children.Add(new System.Windows.Controls.TextBlock { Text = fav.HardwareId, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11.5, Foreground = fgSecondary, VerticalAlignment = VerticalAlignment.Center });
                var boundSlot = snap.Config?.GamepadSlots?.FirstOrDefault(s =>
                    !string.IsNullOrEmpty(s.BoundHardwareId) &&
                    string.Equals(s.BoundHardwareId, fav.HardwareId, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(s.BoundHostIp) || string.Equals(s.BoundHostIp, fav.ServerIp, StringComparison.OrdinalIgnoreCase)));
                if (boundSlot is not null)
                {
                    var slotPill = UiElementFactory.MakePill($"Virtual Slot {boundSlot.SlotIndex}", statusInfo, "#1B2A44");
                    slotPill.Margin = new Thickness(8, 0, 0, 0);
                    fMeta.Children.Add(slotPill);
                }
                fLeft.Children.Add(fMeta);
                Grid.SetColumn(fLeft, 0);
                fGrid.Children.Add(fLeft);

                var fRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var policyLabel = fav.Policy switch
                {
                    FavoriteAttachPolicy.OnlyDuringStream => "Stream Only",
                    FavoriteAttachPolicy.Always => "Always",
                    _ => "Manual"
                };
                var btnPolicy = new Wpf.Ui.Controls.Button
                {
                    Content = policyLabel,
                    Appearance = ControlAppearance.Secondary,
                    Foreground = statusInfo,
                    Height = 30,
                    Padding = new Thickness(10, 0, 10, 0),
                    Margin = new Thickness(0, 0, 6, 0),
                    ToolTip = "Click to cycle attach policy: Stream Only -> Always -> Manual"
                };
                var capturedFav = fav;
                btnPolicy.Click += async (_, _) =>
                {
                    var nextPolicy = capturedFav.Policy switch
                    {
                        FavoriteAttachPolicy.OnlyDuringStream => FavoriteAttachPolicy.Always,
                        FavoriteAttachPolicy.Always => FavoriteAttachPolicy.Manual,
                        _ => FavoriteAttachPolicy.OnlyDuringStream
                    };
                    var res = await _ipc.SaveFavoriteAsync(capturedFav with { Policy = nextPolicy });
                    SetStatus(!res.IsSuccess ? $"Policy update failed: {res.ErrorMessage}" :
                        res.Value!.RemotePolicyError is { } error ? $"Policy saved locally. Host policy: {error}" :
                        $"Updated '{capturedFav.Description}' policy to {nextPolicy}.");
                    await RefreshSnapshotAsync();
                };
                fRight.Children.Add(btnPolicy);

                var btnRemoveFav = new Wpf.Ui.Controls.Button
                {
                    Icon = new SymbolIcon(SymbolRegular.Delete20),
                    Appearance = ControlAppearance.Transparent,
                    ToolTip = "Remove from Favorites",
                    Height = 30,
                    Width = 34,
                    Padding = new Thickness(0)
                };
                btnRemoveFav.Click += async (_, _) =>
                {
                    await _ipc.RemoveFavoriteAsync(capturedFav.ServerIp, capturedFav.BusId, capturedFav.HardwareId);
                    await RefreshSnapshotAsync();
                };
                fRight.Children.Add(btnRemoveFav);

                Grid.SetColumn(fRight, 1);
                fGrid.Children.Add(fRight);

                panelCards.Children.Add(new Border
                {
                    Background = bgPanel,
                    BorderBrush = border,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = fGrid
                });
            }
        }
    }

    private async void BtnScanLan_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("Scanning LAN for USB/IP hosts...");
        var res = await _ipc.ScanLanAsync();
        if (!res.IsSuccess)
        {
            SetStatus($"LAN scan failed: {res.ErrorMessage}");
            return;
        }
        SetStatus($"LAN scan found {res.Value!.DiscoveredHosts.Count} host(s) in {res.Value.DurationMs:F0} ms.");
        await RefreshSnapshotAsync();
    }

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

    private async void BtnPairHost_Click(object sender, RoutedEventArgs e)
    {
        var host = txtHostIp.Text.Trim();
        SetStatus("Reading the host's TLS fingerprint...");
        var identity = await _ipc.InspectControlIdentityAsync(host, _windowLifetime.Token);
        if (!identity.IsSuccess) { SetStatus(identity.ErrorMessage); return; }
        var fingerprint = identity.Value!.Fingerprint;
        var formatted = string.Join(" ", fingerprint.Chunk(8).Select(chars => new string(chars)));
        if (System.Windows.MessageBox.Show(this,
            $"On Android, open Settings > Pair a PC.\n\nCompare the ENTIRE fingerprint:\n\n{formatted}\n\nDoes it match the Android screen? Continue only on a trusted connection.",
            "Confirm host identity", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            SetStatus("Pairing cancelled.");
            return;
        }
        var code = PromptPairingCode();
        if (code is null) return;
        var paired = await _ipc.PairHostAsync(new(host, fingerprint, code), _windowLifetime.Token);
        SetStatus(paired.IsSuccess ? "Host paired. Gamepad leases will synchronize automatically." : paired.ErrorMessage);
    }

    private string? PromptPairingCode()
    {
        var input = new System.Windows.Controls.PasswordBox { MaxLength = 6, Margin = new Thickness(0, 12, 0, 12) };
        var error = new System.Windows.Controls.TextBlock();
        var confirm = new System.Windows.Controls.Button { Content = "Pair", IsDefault = true, MinWidth = 90 };
        var cancel = new System.Windows.Controls.Button { Content = "Cancel", IsCancel = true, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "Enter the six-digit code shown on Android." });
        panel.Children.Add(input);
        panel.Children.Add(error);
        panel.Children.Add(buttons);
        var dialog = new Window
        {
            Owner = this,
            Title = "Pair host",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel,
            Background = (Brush)FindResource("BgPanel"),
            Foreground = (Brush)FindResource("FgPrimary")
        };
        confirm.Click += (_, _) =>
        {
            if (Regex.IsMatch(input.Password, "^[0-9]{6}$")) dialog.DialogResult = true;
            else error.Text = "Enter exactly six digits.";
        };
        dialog.Loaded += (_, _) => input.Focus();
        return dialog.ShowDialog() == true ? input.Password : null;
    }

    private async void BtnForgetHost_Click(object sender, RoutedEventArgs e)
    {
        var host = txtHostIp.Text.Trim();
        if (System.Windows.MessageBox.Show(this, "Revoke this PC on the host and remove its local pairing?",
            "Unpair host", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var result = await _ipc.ForgetHostAsync(new(host), _windowLifetime.Token);
        if (!result.IsSuccess && System.Windows.MessageBox.Show(this,
            $"{result.ErrorMessage}\n\nRevoke this PC in Android Settings. Remove only the local credentials now?",
            "Host could not be unpaired", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            result = await _ipc.ForgetHostAsync(new(host, LocalOnly: true), _windowLifetime.Token);
        SetStatus(result.IsSuccess ? "Local pairing removed." : result.ErrorMessage);
    }

    private void TxtHostIp_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) BtnQueryHost_Click(sender, e);
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshSnapshotAsync();
}
