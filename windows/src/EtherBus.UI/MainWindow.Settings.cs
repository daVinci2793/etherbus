using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EtherBus.Core;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace EtherBus.UI;

public partial class MainWindow
{
    private void RenderPairedHostsSettings()
    {
        panelPairedHosts.Children.Clear();
        var bgRow = (Brush)FindResource("BgRow");
        var border = (Brush)FindResource("BorderSubtle");
        var fgPrimary = (Brush)FindResource("FgPrimary");
        var fgSecondary = (Brush)FindResource("FgSecondary");
        var statusOk = (Brush)FindResource("StatusOk");
        var statusErr = (Brush)FindResource("StatusErr");

        if (!string.IsNullOrWhiteSpace(_pairedHostsError))
        {
            panelPairedHosts.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x14, 0x18)),
                BorderBrush = statusErr,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 8),
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = $"Could not load paired hosts: {_pairedHostsError}",
                    FontSize = 12,
                    Foreground = statusErr,
                    TextWrapping = TextWrapping.Wrap
                }
            });
            return;
        }

        if (_pairedHosts.Count == 0)
        {
            panelPairedHosts.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "No paired hosts yet. Pair a Linux or Android TV host by IP above or from a discovered host card.",
                FontSize = 12,
                Foreground = fgSecondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 2, 2, 2)
            });
            return;
        }

        for (int i = 0; i < _pairedHosts.Count; i++)
        {
            var hostEntry = _pairedHosts[i];
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };

            string hostsLabel = hostEntry.Hosts.Count > 0
                ? string.Join(", ", hostEntry.Hosts)
                : PairingDisplay.ShortFingerprint(hostEntry.Fingerprint);
            string? nickname = HostNicknamePolicy.LookupByFingerprint(hostEntry.Fingerprint, _currentConfig.HostNicknames);

            var titleRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = nickname ?? hostsLabel,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = fgPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 8, 0)
            });
            if (nickname is not null)
            {
                titleRow.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = hostsLabel,
                    FontSize = 12,
                    Foreground = fgSecondary,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            left.Children.Add(titleRow);

            var meta = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 4, 0, 0)
            };
            var fpPill = UiElementFactory.MakePill(
                PairingDisplay.ShortFingerprint(hostEntry.Fingerprint),
                statusOk,
                "#142B22");
            fpPill.Margin = new Thickness(0, 0, 8, 2);
            fpPill.ToolTip = string.Join("\n", PairingDisplay.FormatFingerprintRows(hostEntry.Fingerprint));
            meta.Children.Add(fpPill);

            meta.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = $"Paired {hostEntry.PairedAt.ToLocalTime():yyyy-MM-dd HH:mm}",
                FontSize = 11.5,
                Foreground = fgSecondary,
                VerticalAlignment = VerticalAlignment.Center
            });
            left.Children.Add(meta);

            Grid.SetColumn(left, 0);
            row.Children.Add(left);

            string targetHost = hostEntry.Hosts.Count > 0 ? hostEntry.Hosts[0] : hostEntry.Fingerprint;
            string expectedFp = hostEntry.Fingerprint;
            string? currentNick = nickname;

            var actions = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            var btnRename = new Wpf.Ui.Controls.Button
            {
                Content = "Rename",
                Icon = new SymbolIcon(SymbolRegular.Edit24),
                Appearance = ControlAppearance.Secondary,
                Height = 30,
                Margin = new Thickness(0, 2, 6, 2),
                ToolTip = $"Set or clear a friendly nickname for {hostsLabel}"
            };
            btnRename.Click += async (_, _) => await RenamePairedHostAsync(expectedFp, hostsLabel, currentNick);
            actions.Children.Add(btnRename);

            if (hostEntry.Hosts.Count > 0)
            {
                var btnMigrate = new Wpf.Ui.Controls.Button
                {
                    Content = "Change IP",
                    Icon = new SymbolIcon(SymbolRegular.ArrowSwap24),
                    Appearance = ControlAppearance.Secondary,
                    Height = 30,
                    Margin = new Thickness(0, 2, 6, 2),
                    ToolTip = $"Verify TLS fingerprint and migrate {targetHost} pairings, favorites, and gamepad slots to a new IP"
                };
                btnMigrate.Click += async (_, _) => await MigratePairedHostAsync(expectedFp, targetHost);
                actions.Children.Add(btnMigrate);
            }

            var btnUnpair = new Wpf.Ui.Controls.Button
            {
                Content = "Unpair",
                Icon = new SymbolIcon(SymbolRegular.LockOpen24),
                Appearance = ControlAppearance.Secondary,
                Height = 30,
                Margin = new Thickness(0, 2, 0, 2),
                ToolTip = $"Revoke this PC on {targetHost} and remove local credentials"
            };
            btnUnpair.Click += async (_, _) => await UnpairHostAsync(targetHost, expectedFp);
            actions.Children.Add(btnUnpair);

            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);

            panelPairedHosts.Children.Add(new Border
            {
                Background = bgRow,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = i == 0 ? new Thickness(0) : new Thickness(0, 6, 0, 0),
                Child = row
            });
        }
    }

    private async Task RenamePairedHostAsync(string fingerprint, string hostSummary, string? currentNickname)
    {
        var (confirmed, newNick) = TextInputDialog.PromptNickname(
            this,
            hostSummary,
            PairingDisplay.ShortFingerprint(fingerprint),
            currentNickname);
        if (!confirmed)
        {
            return;
        }

        var res = await _ipc.SetHostNicknameAsync(fingerprint, string.IsNullOrWhiteSpace(newNick) ? null : newNick);
        if (!res.IsSuccess)
        {
            SetStatus($"Could not update host nickname: {res.ErrorMessage}");
            return;
        }

        _currentConfig = res.Value!;
        SetStatus(string.IsNullOrWhiteSpace(newNick)
            ? $"Cleared nickname for {hostSummary}."
            : $"Renamed {hostSummary} to '{newNick}'.");
        RenderPairedHostsSettings();
        await RefreshSnapshotAsync(preserveEditingFocus: true);
    }

    private async Task MigratePairedHostAsync(string fingerprint, string currentHost)
    {
        var (confirmed, newHost, keepOldAlias) = TextInputDialog.PromptMigrateHost(
            this,
            currentHost,
            PairingDisplay.ShortFingerprint(fingerprint));
        if (!confirmed || string.IsNullOrWhiteSpace(newHost))
        {
            return;
        }

        SetStatus($"Verifying peer fingerprint at {newHost}...");
        var res = await _ipc.MigrateHostAddressAsync(fingerprint, currentHost, newHost, keepOldAlias);
        if (!res.IsSuccess)
        {
            SetStatus($"Migration failed: {res.ErrorMessage}");
            return;
        }

        var m = res.Value!;
        var parts = new List<string>();
        if (m.UpdatedGamepadSlots > 0)
        {
            parts.Add($"{m.UpdatedGamepadSlots} gamepad slot(s)");
        }
        if (m.UpdatedFavorites > 0)
        {
            parts.Add($"{m.UpdatedFavorites} favorite(s)");
        }
        if (m.UpdatedDefaultHost)
        {
            parts.Add("default host");
        }

        string details = parts.Count > 0 ? $" ({string.Join(", ", parts)} updated)" : string.Empty;
        string warning = m.ActiveAttachmentsOnOldHost > 0
            ? $" Note: {m.ActiveAttachmentsOnOldHost} active USB/IP port(s) remain attached on {currentHost} until detached."
            : string.Empty;
        await RefreshSnapshotAsync(preserveEditingFocus: false, verifyPairedHosts: false);
        SetStatus($"Migrated {currentHost} -> {newHost}{details}.{warning}");
    }

    private void BtnCopyVersion_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(txtAboutDetails.Text);
            SetStatus("Copied EtherBus version info to clipboard.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not copy version info: {ex.Message}");
        }
    }

    private async void BtnSettingsPairHost_Click(object sender, RoutedEventArgs e)
    {
        string host = txtPairHostAddress.Text.Trim();
        if (await PairHostAsync(host))
        {
            txtPairHostAddress.Text = string.Empty;
        }
    }

    private void TxtPairHostAddress_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            BtnSettingsPairHost_Click(sender, e);
        }
    }

    private void ApplyConfigToUi(ServiceConfig cfg)
    {
        _currentConfig = cfg;
        _settingsLoaded = true;
        _suppressSettingEvents = true;
        try
        {
            tglAutoConnect.IsChecked = cfg.AutoConnectFavorites;
            tglSunshineHandoff.IsChecked = cfg.SunshineHandoff;
            tglAutoDetachSleep.IsChecked = cfg.AutoDetachOnSleep;
            tglAutoScan.IsChecked = cfg.AutoScanOnStart;
            txtDefaultHostIp.Text = cfg.DefaultHostIp;
            txtSunshinePort.Text = cfg.SunshinePort.ToString();
            if (string.IsNullOrWhiteSpace(txtHostIp.Text) && !string.IsNullOrWhiteSpace(cfg.DefaultHostIp))
            {
                txtHostIp.Text = cfg.DefaultHostIp;
            }
        }
        finally
        {
            _suppressSettingEvents = false;
        }
    }

    private async void SettingToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingEvents)
        {
            return;
        }

        var next = _currentConfig with
        {
            AutoConnectFavorites = tglAutoConnect.IsChecked == true,
            SunshineHandoff = tglSunshineHandoff.IsChecked == true,
            AutoDetachOnSleep = tglAutoDetachSleep.IsChecked == true,
            AutoScanOnStart = tglAutoScan.IsChecked == true
        };
        var res = await _ipc.UpdateConfigAsync(next);
        if (res.IsSuccess)
        {
            _currentConfig = res.Value!;
            SetStatus("Settings saved.");
        }
        else
        {
            SetStatus($"Failed to save settings: {res.ErrorMessage}");
            ApplyConfigToUi(_currentConfig);
        }
    }

    private async void BtnSaveHostSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(txtSunshinePort.Text.Trim(), out int port))
        {
            SetStatus("Sunshine port must be a valid number (1024-65535).");
            return;
        }
        var next = _currentConfig with
        {
            DefaultHostIp = txtDefaultHostIp.Text.Trim(),
            SunshinePort = port
        };
        var res = await _ipc.UpdateConfigAsync(next);
        if (res.IsSuccess)
        {
            ApplyConfigToUi(res.Value!);
            txtHostIp.Text = res.Value!.DefaultHostIp;
            SetStatus("Host and streaming settings saved.");
        }
        else
        {
            SetStatus($"Save failed: {res.ErrorMessage}");
        }
    }

    private async void BtnInstallService_Click(object sender, RoutedEventArgs e)
    {
        var selection = new OpenFileDialog
        {
            Title = "Select the downloaded EtherBus release MSI",
            Filter = "EtherBus Windows installer (*.msi)|*.msi",
            CheckFileExists = true
        };
        if (selection.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            _autoRefreshTimer.Stop();
            await _sidecar.StopAsync();
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                Arguments = $"/i \"{selection.FileName}\" /norestart",
                UseShellExecute = true
            }) ?? throw new InvalidOperationException("Windows Installer did not start.");
            Close();
        }
        catch (Exception ex)
        {
            if (!_closing)
            {
                await ConnectOrStartSidecarAsync();
                if (!_closing)
                {
                    _autoRefreshTimer.Start();
                }
            }
            SetStatus($"Service install canceled or failed: {ex.Message}");
        }
    }

    private async void BtnRestartElevated_Click(object sender, RoutedEventArgs e)
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            return;
        }

        try
        {
            _autoRefreshTimer.Stop();
            await _sidecar.StopAsync();
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas"
            }) ?? throw new InvalidOperationException("Elevated EtherBus process did not start.");
            Close();
        }
        catch (Exception ex)
        {
            if (!_closing)
            {
                await ConnectOrStartSidecarAsync();
                if (!_closing)
                {
                    _autoRefreshTimer.Start();
                }
            }
            SetStatus($"Elevation canceled or failed: {ex.Message}");
        }
    }
}
