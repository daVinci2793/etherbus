using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EtherBus.Core;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace EtherBus.UI;

public partial class MainWindow : FluentWindow
{
    private readonly EtherBusIpcClient _ipc = new();
    private readonly SidecarManager _sidecar;
    private readonly CancellationTokenSource _windowLifetime = new();
    private bool _closing;
    private bool _readyToClose;
    private volatile bool _isSessionLocked;
    private ServiceSnapshot? _lastSnapshot;
    private ServiceHealth? _lastHealth;
    private DriverStatus? _lastDriverStatus;
    private (int Pid, long Version, string PairedSignature)? _renderedSnapshot;
    private IReadOnlyList<PairedHost> _pairedHosts = [];
    private string? _pairedHostsError;
    private string? _renderedSettingsPairedSignature;
    private bool _pairingOperationActive;
    private readonly Dictionary<string, System.Windows.Controls.TextBlock> _hostLatencyLabels = new(StringComparer.OrdinalIgnoreCase);
    private ServiceConfig _currentConfig = new();
    private bool _settingsLoaded;
    private List<GamepadSlotConfig> _editableSlots = [];
    private IReadOnlyList<GamepadSlotConfig> _committedSlots = [];
    private IReadOnlyList<GamepadSlotStatus> _lastGamepadStatuses = [];
    private bool _gamepadBackendReady;
    private bool _gamepadBackendSupportsRumble;
    private bool _suppressSettingEvents;
    private bool _isAutoPolling;
    private readonly System.Windows.Threading.DispatcherTimer _autoRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private readonly System.Windows.Threading.DispatcherTimer _gamepadTesterTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private bool _isTesterPolling;
    private readonly HashSet<int> _expandedTesterSlots = [];
    private readonly Dictionary<int, GamepadTesterPanel> _slotTesterPanels = new();
    private int _autoRefreshTickCount;
    private readonly Dictionary<int, (Border Pill, System.Windows.Controls.TextBlock Label)> _slotStatusPills = new();

    public MainWindow()
    {
        InitializeComponent();
        _sidecar = new SidecarManager(_ipc, SetStatus);
        _sidecar.BindOwnedSidecar();
        string uiVer = UiElementFactory.GetUiVersion();
        txtVersion.Text = $"v{uiVer}";
        txtVersion.ToolTip = $"EtherBus UI v{uiVer}";
        ApplicationAccentColorManager.Apply(
            Color.FromRgb(0x3B, 0x82, 0xF6),
            ApplicationTheme.Dark);

        _autoRefreshTimer.Tick += async (_, _) => await AutoRefreshTickAsync();
        _gamepadTesterTimer.Tick += async (_, _) => await PollGamepadTesterTickAsync();
        _diagnosticsRefreshTimer.Tick += async (_, _) => await OnDiagnosticsAutoRefreshTickAsync();
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSystemSessionSwitch;
        StateChanged += (_, _) =>
        {
            UpdateGamepadTesterPolling();
            UpdateDiagnosticsPolling();
        };
        Closing += async (_, e) =>
        {
            if (_readyToClose)
            {
                return;
            }

            e.Cancel = true;
            if (_closing)
            {
                return;
            }

            _closing = true;
            _autoRefreshTimer.Stop();
            _gamepadTesterTimer.Stop();
            _diagnosticsRefreshTimer.Stop();
            CancelInFlightDiagnosticsPoll();
            await _windowLifetime.CancelAsync();
            await _sidecar.StopAsync();
            _readyToClose = true;
            // Cleanup can complete synchronously; let the canceled Closing event return first.
            _ = Dispatcher.BeginInvoke(new Action(Close));
        };
        Closed += (_, _) =>
        {
            Microsoft.Win32.SystemEvents.SessionSwitch -= OnSystemSessionSwitch;
            _diagnosticsPollCts?.Dispose();
            _windowLifetime.Dispose();
        };
        Loaded += async (_, _) =>
        {
            await ConnectOrStartSidecarAsync();
            if (!_closing)
            {
                _autoRefreshTimer.Start();
            }
        };
    }

    private async Task ConnectOrStartSidecarAsync()
    {
        var health = await _sidecar.EnsureConnectedAsync(_windowLifetime.Token);
        if (_closing)
        {
            return;
        }

        UpdateServiceBadge(health);
        if (health.IsSuccess)
        {
            await RefreshSnapshotAsync();
        }
        else
        {
            RenderOfflineCard();
        }
    }

    private void OnSystemSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason is not (Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.SessionUnlock))
        {
            return;
        }

        bool locked = e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock;
        _isSessionLocked = locked;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_closing)
            {
                return;
            }

            if (locked)
            {
                CancelInFlightDiagnosticsPoll();
            }

            UpdateGamepadTesterPolling();
            UpdateDiagnosticsPolling();
        });
    }

    private async Task AutoRefreshTickAsync()
    {
        if (_isAutoPolling || _isSessionLocked || WindowState == WindowState.Minimized)
        {
            return;
        }

        _isAutoPolling = true;
        _autoRefreshTickCount++;
        try
        {
            if (viewDevices.Visibility == Visibility.Visible)
            {
                // Re-query active host every 3s (every other 1.5s tick) so hotplug changes show even when unfocused
                if (_autoRefreshTickCount % 2 == 0)
                {
                    string ip = txtHostIp.Text.Trim();
                    if (!string.IsNullOrWhiteSpace(ip) && DeviceLifecycleEngine.ValidateHostAddress(ip).IsSuccess)
                    {
                        await _ipc.QueryHostAsync(ip);
                    }
                }
                await RefreshSnapshotAsync(preserveEditingFocus: true, verifyPairedHosts: _autoRefreshTickCount % 6 == 0);
            }
            else if (viewSettings.Visibility == Visibility.Visible)
            {
                if (_autoRefreshTickCount % 6 == 0)
                {
                    await RefreshSnapshotAsync(preserveEditingFocus: true, verifyPairedHosts: true);
                }
            }
            else if (viewGamepads.Visibility == Visibility.Visible)
            {
                await RefreshGamepadStatusBadgesOnlyAsync();
            }
        }
        finally
        {
            _isAutoPolling = false;
        }
    }

    private void UpdateServiceBadge(Result<ServiceHealth> health)
    {
        _lastHealth = health.IsSuccess ? health.Value : null;
        string uiVer = UiElementFactory.GetUiVersion();
        if (health.IsSuccess)
        {
            var h = health.Value!;
            txtVersion.Text = string.Equals(uiVer, h.Version, StringComparison.OrdinalIgnoreCase)
                ? $"v{uiVer}"
                : $"v{uiVer} (svc v{h.Version})";
            txtVersion.ToolTip = $"EtherBus UI v{uiVer} · Service v{h.Version} (PID {h.Pid})";
            txtAboutSubtitle.Text = $"EtherBus v{uiVer} · Service v{h.Version} · .NET {Environment.Version.Major}.{Environment.Version.Minor}";
            txtAboutDetails.Text = $"UI Version: {uiVer}\nService Version: {h.Version} ({(h.IsWindowsService ? "Windows Service" : "App-Only Sidecar")})\nRuntime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})\nLicense: GNU GPL v3.0";
            if (h.IsWindowsService)
            {
                txtServiceBadge.Text = "Windows Service";
                txtServiceBadge.Foreground = (Brush)FindResource("StatusOk");
                badgeService.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x2B, 0x22));
                badgeService.ToolTip = $"Connected to Windows Service (PID {h.Pid}, {h.ServiceAccount})";
                txtServiceModeTitle.Text = "Windows Service (Active)";
                txtServiceDetails.Text = $"Running in Session 0 as {h.ServiceAccount} (PID {h.Pid}). Continues managing devices after closing this window.";
            }
            else if (h.IsElevated)
            {
                txtServiceBadge.Text = "App-Only (Admin)";
                txtServiceBadge.Foreground = (Brush)FindResource("StatusOk");
                badgeService.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x2B, 0x22));
                badgeService.ToolTip = $"Running elevated in App-Only portable mode (PID {h.Pid}); exits when you close EtherBus";
                txtServiceModeTitle.Text = "App-Only Mode (Elevated)";
                txtServiceDetails.Text = $"Running elevated as {h.ServiceAccount} (PID {h.Pid}). Exits automatically when you close this window.";
            }
            else
            {
                txtServiceBadge.Text = "App-Only";
                txtServiceBadge.Foreground = (Brush)FindResource("StatusInfo");
                badgeService.Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x26, 0x3B));
                badgeService.ToolTip = $"Running in App-Only portable mode (PID {h.Pid}); exits automatically when you close EtherBus";
                txtServiceModeTitle.Text = "App-Only Mode";
                txtServiceDetails.Text = $"Running as a local portable engine (PID {h.Pid}). Install the Windows Service to run automatically from boot.";
            }
            if (!string.IsNullOrEmpty(h.ConfigurationError))
            {
                txtServiceBadge.Text = "Configuration issue";
                txtServiceBadge.Foreground = (Brush)FindResource("StatusWarn");
                badgeService.Background = new SolidColorBrush(Color.FromRgb(0x33, 0x24, 0x10));
                badgeService.ToolTip = h.ConfigurationError;
                txtServiceDetails.Text = h.ConfigurationError;
            }
        }
        else
        {
            txtServiceBadge.Text = "Offline";
            txtServiceBadge.Foreground = (Brush)FindResource("StatusWarn");
            badgeService.Background = new SolidColorBrush(Color.FromRgb(0x33, 0x24, 0x10));
            txtServiceModeTitle.Text = "Background Engine Offline";
            txtServiceDetails.Text = health.ErrorMessage;
            txtAboutSubtitle.Text = $"EtherBus v{uiVer} · Service offline";
            txtAboutDetails.Text = $"UI Version: {uiVer}\nService Version: Offline\nRuntime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})\nLicense: GNU GPL v3.0";
        }
    }

    private async Task RefreshSnapshotAsync(bool preserveEditingFocus = false, bool verifyPairedHosts = false)
    {
        if (_closing)
        {
            return;
        }

        var ct = _windowLifetime.Token;

        var health = await _ipc.GetHealthAsync(ct);
        if (_closing)
        {
            return;
        }

        UpdateServiceBadge(health);
        if (!health.IsSuccess)
        {
            RenderOfflineCard();
            return;
        }

        var snap = await _ipc.GetSnapshotAsync(ct);
        if (_closing)
        {
            return;
        }

        if (!snap.IsSuccess)
        {
            SetStatus($"Snapshot failed: {snap.ErrorMessage}");
            return;
        }

        var pairedRes = verifyPairedHosts
            ? await _ipc.VerifyPairedHostsAsync(ct)
            : await _ipc.ListPairedHostsAsync(ct);
        if (_closing)
        {
            return;
        }

        if (pairedRes.IsSuccess)
        {
            _pairedHosts = pairedRes.Value!;
            _pairedHostsError = null;
        }
        else
        {
            _pairedHostsError = pairedRes.ErrorMessage;
        }
        _lastSnapshot = snap.Value!;
        bool pendingSettings = preserveEditingFocus && _settingsLoaded &&
            (txtDefaultHostIp.Text != _currentConfig.DefaultHostIp || txtSunshinePort.Text != _currentConfig.SunshinePort.ToString());
        if (_lastSnapshot.Config is not null && (!_settingsLoaded || !SnapshotContent.SettingsEqual(_currentConfig, _lastSnapshot.Config))
            && !pendingSettings
            && (!preserveEditingFocus || !viewSettings.IsKeyboardFocusWithin))
        {
            ApplyConfigToUi(_lastSnapshot.Config);
        }

        string pairedSignature = ComputePairedHostsSignature(_pairedHosts, _pairedHostsError, _lastSnapshot.Config?.HostNicknames ?? _currentConfig.HostNicknames);

        var identity = (_lastSnapshot.ServicePid, _lastSnapshot.Version, pairedSignature);
        if (_renderedSnapshot != identity && !(preserveEditingFocus && panelCards.IsKeyboardFocusWithin))
        {
            RenderSnapshot(_lastSnapshot);
            _renderedSnapshot = identity;
        }
        if (_renderedSettingsPairedSignature != pairedSignature)
        {
            RenderPairedHostsSettings();
            _renderedSettingsPairedSignature = pairedSignature;
        }
        foreach (var host in _lastSnapshot.DiscoveredHosts)
        {
            if (_hostLatencyLabels.TryGetValue(host.ServerIp, out var label))
            {
                label.Text = $"{host.LatencyMs:F1} ms";
            }
        }

        var drv = await _ipc.GetDriverStatusAsync(ct);
        if (_closing)
        {
            return;
        }

        if (drv.IsSuccess)
        {
            _lastDriverStatus = drv.Value!;
            txtDriverTitle.Text = drv.Value!.IsReady ? "USB/IP Driver · Ready" : "USB/IP Driver · Missing";
            txtDriverDetails.Text = drv.Value.Summary;
            txtDriverDetails.ToolTip = $"{drv.Value.Summary} ({drv.Value.BinaryPath ?? "not found"})";
        }

        var gp = await _ipc.GetGamepadSlotsAsync(ct);
        if (_closing)
        {
            return;
        }

        if (gp.IsSuccess)
        {
            txtGamepadDriverTitle.Text = gp.Value!.BackendReady
                ? "Virtual Gamepad Driver · Ready"
                : "Virtual Gamepad Driver · Setup Required";
            txtGamepadDriverDetails.Text = gp.Value.BackendReady
                ? $"{gp.Value.BackendName} input is available. Rumble: {(gp.Value.SupportsRumble ? "supported" : "unavailable")}."
                : gp.Value.BackendStatus;
            txtGamepadDriverDetails.ToolTip = $"{gp.Value.BackendName}: {gp.Value.BackendStatus}";
            UpdateGamepadControlStatus(gp.Value);
        }

        string baseStatus = $"Synced snapshot v{_lastSnapshot.Version} ({_lastSnapshot.AttachedDevices.Count} attached, {_lastSnapshot.DiscoveredHosts.Count} host(s)).";
        SetStatus(string.IsNullOrWhiteSpace(_lastSnapshot.PortEnumerationError)
            ? baseStatus
            : $"{baseStatus} USB/IP port warning: {_lastSnapshot.PortEnumerationError}");
    }

    private static string ComputePairedHostsSignature(
        IReadOnlyList<PairedHost> hosts,
        string? error,
        IReadOnlyDictionary<string, string>? nicknames)
    {
        string hostsPart = string.Join("|", hosts
            .OrderBy(static h => h.Fingerprint, StringComparer.OrdinalIgnoreCase)
            .Select(static h =>
                $"{h.Fingerprint}:{h.PairedAt.UtcTicks}:{string.Join(",", h.Hosts.OrderBy(static host => host, StringComparer.OrdinalIgnoreCase))}"));
        string nickPart = nicknames is null || nicknames.Count == 0
            ? string.Empty
            : string.Join("|", nicknames
                .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(static kv => $"{kv.Key.ToLowerInvariant()}={kv.Value}"));
        return $"{error ?? ""}|{hostsPart}##{nickPart}";
    }

    private void SetStatus(string text) => txtStatus.Text = text;

    private void SetActiveView(UIElement activeView, Wpf.Ui.Controls.Button activeNav)
    {
        viewDevices.Visibility = ReferenceEquals(activeView, viewDevices) ? Visibility.Visible : Visibility.Collapsed;
        viewGamepads.Visibility = ReferenceEquals(activeView, viewGamepads) ? Visibility.Visible : Visibility.Collapsed;
        viewDiagnostics.Visibility = ReferenceEquals(activeView, viewDiagnostics) ? Visibility.Visible : Visibility.Collapsed;
        viewSettings.Visibility = ReferenceEquals(activeView, viewSettings) ? Visibility.Visible : Visibility.Collapsed;

        navDevices.Appearance = ReferenceEquals(activeNav, navDevices) ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        navGamepads.Appearance = ReferenceEquals(activeNav, navGamepads) ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        navDiagnostics.Appearance = ReferenceEquals(activeNav, navDiagnostics) ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        navSettings.Appearance = ReferenceEquals(activeNav, navSettings) ? ControlAppearance.Secondary : ControlAppearance.Transparent;

        UpdateGamepadTesterPolling();
        UpdateDiagnosticsPolling();
    }

    private void NavDevices_Click(object sender, RoutedEventArgs e)
    {
        SetActiveView(viewDevices, navDevices);
    }

    private async void NavGamepads_Click(object sender, RoutedEventArgs e)
    {
        SetActiveView(viewGamepads, navGamepads);
        await RefreshGamepadSlotsAsync();
        UpdateGamepadTesterPolling();
    }

    private async void NavDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        SetActiveView(viewDiagnostics, navDiagnostics);
        await RefreshDiagnosticsAsync(forceProbe: false);
        UpdateDiagnosticsPolling();
    }

    private async void NavSettings_Click(object sender, RoutedEventArgs e)
    {
        SetActiveView(viewSettings, navSettings);
        await RefreshSnapshotAsync(preserveEditingFocus: true, verifyPairedHosts: true);
    }
}
