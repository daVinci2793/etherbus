using System.Diagnostics;
using System.IO;
using System.Windows;
using EtherBus.Core;
using Microsoft.Win32;

namespace EtherBus.UI;

public partial class MainWindow
{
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
                txtHostIp.Text = cfg.DefaultHostIp;
        }
        finally
        {
            _suppressSettingEvents = false;
        }
    }

    private async void SettingToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingEvents) return;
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
        if (!int.TryParse(txtSunshinePort.Text.Trim(), out var port))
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
        if (selection.ShowDialog(this) != true) return;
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
                if (!_closing) _autoRefreshTimer.Start();
            }
            SetStatus($"Service install canceled or failed: {ex.Message}");
        }
    }

    private async void BtnRestartElevated_Click(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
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
                if (!_closing) _autoRefreshTimer.Start();
            }
            SetStatus($"Elevation canceled or failed: {ex.Message}");
        }
    }
}
