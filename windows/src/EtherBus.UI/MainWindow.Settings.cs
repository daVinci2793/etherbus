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
                Text = "No paired hosts yet. Pair an Android host by IP above or from a discovered host card.",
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
            left.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = hostsLabel,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = fgPrimary,
                TextWrapping = TextWrapping.Wrap
            });

            var meta = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 4, 0, 0)
            };
            var fpPill = UiElementFactory.MakePill(
                PairingDisplay.ShortFingerprint(hostEntry.Fingerprint),
                statusOk,
                "#142B22");
            fpPill.Margin = new Thickness(0, 0, 8, 0);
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
            var btnUnpair = new Wpf.Ui.Controls.Button
            {
                Content = "Unpair",
                Icon = new SymbolIcon(SymbolRegular.LockOpen24),
                Appearance = ControlAppearance.Secondary,
                Height = 30,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = $"Revoke this PC on {targetHost} and remove local credentials"
            };
            btnUnpair.Click += async (_, _) => await UnpairHostAsync(targetHost, expectedFp);
            Grid.SetColumn(btnUnpair, 1);
            row.Children.Add(btnUnpair);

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
