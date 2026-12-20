using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EtherBus.Core;
using Wpf.Ui.Controls;

namespace EtherBus.UI;

public partial class MainWindow
{
    private sealed record PairedHostMetricsQueryResult(
        PairedHost Peer,
        string QueriedHost,
        bool Reachable,
        double? RttMs,
        RemoteHostMetricsSummary? Summary,
        string? ErrorCode,
        string? ErrorMessage);

    private static readonly TimeSpan DiagnosticsTimedAutoRefreshLimit = TimeSpan.FromMinutes(15);

    private readonly System.Windows.Threading.DispatcherTimer _diagnosticsRefreshTimer = new()
    {
        Interval = DiagnosticsPeerProbeScheduler.BaseInterval
    };
    private readonly Stopwatch _diagnosticsClock = Stopwatch.StartNew();
    private Dictionary<string, PeerProbeState> _peerProbeStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PairedHostMetricsQueryResult> _cachedPeerResults = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _diagnosticsPollCts;
    private TimeSpan? _diagnosticsAutoRefreshStartedAt;
    private bool _suppressDiagnosticsComboChange;
    private bool _isDiagnosticsRefreshing;
    private bool _pendingAutoDiagnosticsRefresh;
    private bool _pendingManualDiagnosticsRefresh;
    private int _diagnosticsRefreshGen;
    private LocalMetricsSnapshot? _lastLocalMetrics;
    private List<RemoteHostDiagnosticsEntry> _lastRemoteDiagnostics = [];

    private int DiagnosticsRefreshModeIndex => cboDiagnosticsRefresh?.SelectedIndex ?? 0;

    private void CancelInFlightDiagnosticsPoll()
    {
        _pendingAutoDiagnosticsRefresh = false;
        _pendingManualDiagnosticsRefresh = false;
        _diagnosticsRefreshGen++;
        var cts = _diagnosticsPollCts;
        _diagnosticsPollCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void UpdateDiagnosticsPolling()
    {
        bool autoEnabled = DiagnosticsRefreshModeIndex is 1 or 2;
        bool visibleAndActive = !_closing
            && !_isSessionLocked
            && WindowState != WindowState.Minimized
            && viewDiagnostics.Visibility == Visibility.Visible;
        bool shouldRun = visibleAndActive && autoEnabled;

        if (shouldRun && !_diagnosticsRefreshTimer.IsEnabled)
        {
            _diagnosticsAutoRefreshStartedAt ??= _diagnosticsClock.Elapsed;
            _diagnosticsRefreshTimer.Start();
        }
        else if (!shouldRun && _diagnosticsRefreshTimer.IsEnabled)
        {
            _diagnosticsRefreshTimer.Stop();
        }

        if (!autoEnabled)
        {
            _diagnosticsAutoRefreshStartedAt = null;
        }

        if (!visibleAndActive)
        {
            CancelInFlightDiagnosticsPoll();
        }
    }

    private void CboDiagnosticsRefresh_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDiagnosticsComboChange || !IsLoaded)
        {
            return;
        }

        _diagnosticsAutoRefreshStartedAt = DiagnosticsRefreshModeIndex is 1 or 2 ? _diagnosticsClock.Elapsed : null;
        UpdateDiagnosticsPolling();
        if (DiagnosticsRefreshModeIndex is 1 or 2 && viewDiagnostics.Visibility == Visibility.Visible)
        {
            _ = RefreshDiagnosticsAsync(forceProbe: false);
        }
        else if (viewDiagnostics.Visibility == Visibility.Visible)
        {
            RenderCachedRemoteDiagnostics();
        }
    }

    private async Task OnDiagnosticsAutoRefreshTickAsync()
    {
        if (DiagnosticsRefreshModeIndex == 1 &&
            _diagnosticsAutoRefreshStartedAt is TimeSpan started &&
            (_diagnosticsClock.Elapsed - started) >= DiagnosticsTimedAutoRefreshLimit)
        {
            _suppressDiagnosticsComboChange = true;
            try
            {
                cboDiagnosticsRefresh.SelectedIndex = 0;
            }
            finally
            {
                _suppressDiagnosticsComboChange = false;
            }

            _diagnosticsAutoRefreshStartedAt = null;
            UpdateDiagnosticsPolling();
            RenderCachedRemoteDiagnostics();
            SetStatus("Diagnostics auto-refresh paused after 15 min. Click Refresh or re-enable.");
            return;
        }

        await RefreshDiagnosticsAsync(forceProbe: false);
    }

    private void RenderCachedRemoteDiagnostics()
    {
        if (_cachedPeerResults.Count == 0 && (_lastSnapshot?.DiscoveredHosts.Count ?? 0) == 0)
        {
            return;
        }

        var pairedTargets = _pairedHosts
            .Where(p => p.Hosts.Count > 0 && _cachedPeerResults.ContainsKey(p.Fingerprint))
            .Select(p => _cachedPeerResults[p.Fingerprint] with { Peer = p })
            .ToArray();

        var pairedAddresses = _pairedHosts
            .SelectMany(p => p.Hosts)
            .Select(h => HostNicknamePolicy.CanonicalizeHostAddress(h) is { IsSuccess: true } c ? c.Value! : h.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var unpairedDiscovered = (_lastSnapshot?.DiscoveredHosts ?? [])
            .Where(h =>
            {
                string canon = HostNicknamePolicy.CanonicalizeHostAddress(h.ServerIp) is { IsSuccess: true } c ? c.Value! : h.ServerIp.Trim();
                return !pairedAddresses.Contains(canon);
            })
            .ToList();

        RenderRemoteDiagnostics(pairedTargets, unpairedDiscovered, _diagnosticsClock.Elapsed);
    }

    private async void BtnRefreshDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        await RefreshDiagnosticsAsync(forceProbe: true);
    }

    private void BtnCopyRedactedDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var input = new DiagnosticsReportInput(
            UiVersion: UiElementFactory.GetUiVersion(),
            Health: _lastHealth,
            DriverStatus: _lastDriverStatus,
            Snapshot: _lastSnapshot,
            LocalMetrics: _lastLocalMetrics,
            RemoteHosts: _lastRemoteDiagnostics,
            GeneratedAtUtc: DateTimeOffset.UtcNow);

        string report = DiagnosticsReportFormatter.Format(input);
        try
        {
            Clipboard.SetText(report);
            SetStatus("Copied redacted diagnostics report to clipboard (no IPs, nicknames, or fingerprints).");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not copy diagnostics report: {ex.Message}");
        }
    }

    private async Task RefreshDiagnosticsAsync(bool forceProbe)
    {
        if (_closing)
        {
            return;
        }

        if (_isDiagnosticsRefreshing)
        {
            if (forceProbe)
            {
                _pendingManualDiagnosticsRefresh = true;
            }
            else
            {
                _pendingAutoDiagnosticsRefresh = true;
            }
            return;
        }

        _isDiagnosticsRefreshing = true;
        int myGen = ++_diagnosticsRefreshGen;
        _diagnosticsPollCts?.Dispose();
        _diagnosticsPollCts = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        var ct = _diagnosticsPollCts.Token;
        try
        {
            var localRes = await _ipc.GetMetricsAsync(ct);
            if (_closing || myGen != _diagnosticsRefreshGen || viewDiagnostics.Visibility != Visibility.Visible)
            {
                return;
            }

            if (localRes.IsSuccess)
            {
                _lastLocalMetrics = localRes.Value!;
                RenderLocalDiagnostics(localRes.Value!);
            }
            else
            {
                _lastLocalMetrics = null;
                RenderLocalDiagnosticsUnavailable(localRes.ErrorMessage);
            }

            // Build deduplicated target list: one card per paired fingerprint, plus unpaired discovered hosts.
            var pairedTargets = _pairedHosts
                .Where(p => p.Hosts.Count > 0)
                .ToList();

            var activeSignatures = pairedTargets
                .Select(p => (p.Fingerprint, DiagnosticsPeerProbeScheduler.BuildPeerSignature(p)))
                .ToList();
            _peerProbeStates = DiagnosticsPeerProbeScheduler.PruneAndSync(_peerProbeStates, activeSignatures);
            var activeFpSet = activeSignatures.Select(static s => s.Fingerprint).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string staleFp in _cachedPeerResults.Keys.Where(k => !activeFpSet.Contains(k)).ToList())
            {
                _cachedPeerResults.Remove(staleFp);
            }

            var pairedAddresses = pairedTargets
                .SelectMany(p => p.Hosts)
                .Select(h => HostNicknamePolicy.CanonicalizeHostAddress(h) is { IsSuccess: true } c ? c.Value! : h.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var unpairedDiscovered = (_lastSnapshot?.DiscoveredHosts ?? [])
                .Where(h =>
                {
                    string canon = HostNicknamePolicy.CanonicalizeHostAddress(h.ServerIp) is { IsSuccess: true } c ? c.Value! : h.ServerIp.Trim();
                    return !pairedAddresses.Contains(canon);
                })
                .ToList();

            var queriedPaired = new PairedHostMetricsQueryResult[pairedTargets.Count];
            var now = _diagnosticsClock.Elapsed;

            // Bound concurrency to 2 slots and use a 5.5s probe timeout (> RemoteControlClient's 5s timeout)
            // while skipping peers currently in exponential backoff so sleeping peers never delay healthy cards.
            using (var gate = new SemaphoreSlim(2, 2))
            {
                await Task.WhenAll(pairedTargets.Select(async (peer, idx) =>
                {
                    string peerSig = DiagnosticsPeerProbeScheduler.BuildPeerSignature(peer);
                    _peerProbeStates.TryGetValue(peer.Fingerprint, out var probeState);

                    if (!forceProbe && probeState is not null && !probeState.IsEligible(now, forceProbe: false) &&
                        _cachedPeerResults.TryGetValue(peer.Fingerprint, out var cached))
                    {
                        queriedPaired[idx] = cached with { Peer = peer };
                        return;
                    }

                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        string primaryHost = peer.Hosts[0];
                        RemoteHostMetricsSummary? summary = null;
                        double? rttMs = null;
                        string? lastErrCode = null;
                        string? lastErr = null;
                        string usedHost = primaryHost;

                        foreach (string alias in peer.Hosts)
                        {
                            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            probeCts.CancelAfter(TimeSpan.FromMilliseconds(5500));
                            var sw = Stopwatch.StartNew();
                            var res = await _ipc.QueryRemoteMetricsAsync(alias, probeCts.Token).ConfigureAwait(false);
                            sw.Stop();
                            usedHost = alias;
                            if (res.IsSuccess)
                            {
                                summary = res.Value!;
                                rttMs = sw.Elapsed.TotalMilliseconds;
                                lastErrCode = null;
                                lastErr = null;
                                break;
                            }

                            if (ct.IsCancellationRequested)
                            {
                                return;
                            }

                            if (probeCts.IsCancellationRequested)
                            {
                                lastErrCode = "CONTROL_TIMEOUT";
                                lastErr = "Timed out querying remote metrics.";
                                continue;
                            }

                            lastErrCode = res.ErrorCode;
                            lastErr = res.ErrorMessage;
                            if (res.ErrorCode is not ("CONTROL_TIMEOUT" or "CONTROL_UNAVAILABLE" or "HOST_IDENTITY_CHANGED"))
                            {
                                break;
                            }
                        }

                        var result = new PairedHostMetricsQueryResult(peer, usedHost, summary is not null, rttMs, summary, lastErrCode, lastErr);
                        queriedPaired[idx] = result;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        queriedPaired[idx] = new PairedHostMetricsQueryResult(peer, peer.Hosts[0], false, null, null, "CONTROL_TIMEOUT", "Timed out querying remote metrics.");
                    }
                    finally
                    {
                        gate.Release();
                    }
                }));
            }

            if (_closing || myGen != _diagnosticsRefreshGen || viewDiagnostics.Visibility != Visibility.Visible)
            {
                return;
            }

            var postNow = _diagnosticsClock.Elapsed;
            foreach (var item in queriedPaired)
            {
                if (item is null)
                {
                    continue;
                }

                string peerSig = DiagnosticsPeerProbeScheduler.BuildPeerSignature(item.Peer);
                _peerProbeStates.TryGetValue(item.Peer.Fingerprint, out var priorState);
                bool wasSkippedByBackoff = !forceProbe && priorState is not null && !priorState.IsEligible(now, forceProbe: false);
                if (!wasSkippedByBackoff)
                {
                    _peerProbeStates[item.Peer.Fingerprint] = item.Reachable
                        ? DiagnosticsPeerProbeScheduler.RecordSuccess(peerSig)
                        : DiagnosticsPeerProbeScheduler.RecordFailure(priorState, postNow, item.ErrorCode, peerSig, Random.Shared.NextDouble());
                }
                _cachedPeerResults[item.Peer.Fingerprint] = item;
            }

            var reportEntries = new List<RemoteHostDiagnosticsEntry>(queriedPaired.Length + unpairedDiscovered.Count);
            foreach (var item in queriedPaired)
            {
                if (item is null)
                {
                    continue;
                }
                reportEntries.Add(new RemoteHostDiagnosticsEntry(
                    Paired: true,
                    Reachable: item.Reachable,
                    ControlRpcRttMs: item.RttMs,
                    Summary: item.Summary));
            }
            foreach (var _ in unpairedDiscovered)
            {
                reportEntries.Add(new RemoteHostDiagnosticsEntry(
                    Paired: false,
                    Reachable: false,
                    ControlRpcRttMs: null,
                    Summary: null));
            }

            _lastRemoteDiagnostics = reportEntries;
            RenderRemoteDiagnostics(queriedPaired, unpairedDiscovered, postNow);
        }
        catch (OperationCanceledException) when (_closing || ct.IsCancellationRequested)
        {
            // Window closed, session locked, or user navigated away while a diagnostics poll was in flight.
        }
        finally
        {
            _isDiagnosticsRefreshing = false;
            bool runManual = _pendingManualDiagnosticsRefresh;
            bool runAuto = _pendingAutoDiagnosticsRefresh;
            _pendingManualDiagnosticsRefresh = false;
            _pendingAutoDiagnosticsRefresh = false;
            if ((runManual || runAuto) &&
                !_closing &&
                !_isSessionLocked &&
                WindowState != WindowState.Minimized &&
                viewDiagnostics.Visibility == Visibility.Visible)
            {
                _ = RefreshDiagnosticsAsync(forceProbe: runManual);
            }
        }
    }

    private void RenderLocalDiagnosticsUnavailable(string error)
    {
        panelLocalMetricsGrid.Children.Clear();
        txtDiagnosticsCapturedAt.Text = "Service offline";
        panelLocalMetricsGrid.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = $"Local telemetry unavailable: {error}",
            FontSize = 12,
            Foreground = (Brush)FindResource("StatusWarn"),
            TextWrapping = TextWrapping.Wrap
        });
    }

    private void RenderLocalDiagnostics(LocalMetricsSnapshot metrics)
    {
        panelLocalMetricsGrid.Children.Clear();
        txtDiagnosticsCapturedAt.Text = $"Captured {metrics.CapturedAtUtc.ToLocalTime():HH:mm:ss}";

        long gpAccepted = SumCounter(metrics, "etherbus.gamepad.packets", "outcome", "accepted");
        long gpRejected = SumCounterExcluding(metrics, "etherbus.gamepad.packets", "outcome", "accepted", "redundant_disconnect");
        long gpDeadman = SumCounterAll(metrics, "etherbus.gamepad.deadman_triggers");
        long rumbleTotal = SumCounterAll(metrics, "etherbus.gamepad.rumble_packets");
        long tlsOk = SumCounter(metrics, "etherbus.control.tls.requests", "outcome", "ok");
        long tlsErr = SumCounterExcluding(metrics, "etherbus.control.tls.requests", "outcome", "ok");
        double mountedSlots = FindGauge(metrics, "etherbus.gamepad.slots_mounted") ?? 0;

        string ipcLatencyText = FormatLocalIpcHistogramSummary(metrics);

        panelLocalMetricsGrid.Children.Add(MakeStatTile("Service Uptime", FormatUptime(metrics.UptimeSeconds)));
        panelLocalMetricsGrid.Children.Add(MakeStatTile("OTLP Export", metrics.OtlpExportActive ? "Active" : "Disabled"));
        panelLocalMetricsGrid.Children.Add(MakeStatTile("Mounted Gamepad Slots", mountedSlots.ToString("0", CultureInfo.InvariantCulture)));
        panelLocalMetricsGrid.Children.Add(MakeStatTile("Local IPC Latency", ipcLatencyText, "Measured across local-only named-pipe calls (avg / p95), excluding remote network RPCs"));
        panelLocalMetricsGrid.Children.Add(MakeStatTile("Gamepad Frames (OK / Rej)", $"{gpAccepted:N0} / {gpRejected:N0}"));
        panelLocalMetricsGrid.Children.Add(MakeStatTile("Rumble / Dead-Man", $"{rumbleTotal:N0} / {gpDeadman:N0}"));
        panelLocalMetricsGrid.Children.Add(MakeStatTile("TLS Control RPCs (OK / Err)", $"{tlsOk:N0} / {tlsErr:N0}"));
        panelLocalMetricsGrid.Children.Add(MakeStatTile("Attached USB/IP Ports", (_lastSnapshot?.AttachedDevices.Count ?? 0).ToString(CultureInfo.InvariantCulture)));
    }

    private void RenderRemoteDiagnostics(
        PairedHostMetricsQueryResult[] pairedResults,
        List<DiscoveredHost> unpairedHosts,
        TimeSpan now)
    {
        panelDiagnosticsHosts.Children.Clear();
        var bgPanel = (Brush)FindResource("BgPanel");
        var border = (Brush)FindResource("BorderSubtle");
        var fgPrimary = (Brush)FindResource("FgPrimary");
        var fgSecondary = (Brush)FindResource("FgSecondary");
        var statusOk = (Brush)FindResource("StatusOk");
        var statusWarn = (Brush)FindResource("StatusWarn");

        if (pairedResults.Length == 0 && unpairedHosts.Count == 0)
        {
            panelDiagnosticsHosts.Children.Add(new Border
            {
                Background = bgPanel,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(18),
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = "No paired or discovered remote hosts yet. Pair a host in Devices or Settings to inspect live remote telemetry.",
                    FontSize = 12.5,
                    Foreground = fgSecondary,
                    TextWrapping = TextWrapping.Wrap
                }
            });
            return;
        }

        foreach (var item in pairedResults)
        {
            if (item is null)
            {
                continue;
            }

            string? nickname = HostNicknamePolicy.LookupByFingerprint(item.Peer.Fingerprint, _currentConfig.HostNicknames);
            var cardStack = new StackPanel();

            var hdr = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
            hdr.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = nickname ?? item.QueriedHost,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = fgPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 4)
            });

            if (nickname is not null)
            {
                var ipPill = UiElementFactory.MakePill(item.QueriedHost, fgSecondary, "#222632");
                ipPill.Margin = new Thickness(0, 0, 6, 4);
                hdr.Children.Add(ipPill);
            }

            if (item.Reachable && item.Summary is not null)
            {
                string platform = DiagnosticsReportFormatter.NormalizePlatform(item.Summary.Platform);
                var platPill = UiElementFactory.MakePill(platform, fgSecondary, "#222632");
                platPill.Margin = new Thickness(0, 0, 6, 4);
                hdr.Children.Add(platPill);

                var okPill = UiElementFactory.MakePill("Online", statusOk, "#142B22");
                okPill.Margin = new Thickness(0, 0, 6, 4);
                hdr.Children.Add(okPill);

                if (item.RttMs is double rtt)
                {
                    var rttPill = UiElementFactory.MakePill($"Control RPC {rtt:0.0} ms", statusOk, "#142B22");
                    rttPill.Margin = new Thickness(0, 0, 6, 4);
                    rttPill.ToolTip = "Round-trip latency of the authenticated TLS METRICS request.";
                    hdr.Children.Add(rttPill);
                }
            }
            else
            {
                string badgeText = "Unavailable";
                if (DiagnosticsRefreshModeIndex is 1 or 2 &&
                    _peerProbeStates.TryGetValue(item.Peer.Fingerprint, out var probeState))
                {
                    if (probeState.IsPausedUntilManualRefresh)
                    {
                        badgeText = "Unavailable · Click Refresh";
                    }
                    else if (probeState.RemainingBackoff(now) is TimeSpan rem && rem > TimeSpan.Zero)
                    {
                        badgeText = $"Unavailable · Retry in {(int)Math.Ceiling(rem.TotalSeconds)}s";
                    }
                }

                var warnPill = UiElementFactory.MakePill(badgeText, statusWarn, "#332410");
                warnPill.Margin = new Thickness(0, 0, 6, 4);
                hdr.Children.Add(warnPill);
            }

            cardStack.Children.Add(hdr);

            if (item.Reachable && item.Summary is not null)
            {
                var s = item.Summary;
                var tiles = new WrapPanel { Orientation = Orientation.Horizontal };
                tiles.Children.Add(MakeStatTile("Remote Uptime", FormatUptime(s.UptimeSeconds)));
                tiles.Children.Add(MakeStatTile("Active USB/IP Sessions", s.ActiveSessions.ToString(CultureInfo.InvariantCulture)));
                tiles.Children.Add(MakeStatTile("Exported USB Devices", s.ExportedDevices.ToString(CultureInfo.InvariantCulture)));
                tiles.Children.Add(MakeStatTile("Detected Gamepads", s.DetectedGamepads?.ToString(CultureInfo.InvariantCulture) ?? "N/A"));
                tiles.Children.Add(MakeStatTile("Active GP Streams", s.ActiveGamepadStreams?.ToString(CultureInfo.InvariantCulture) ?? "N/A"));
                tiles.Children.Add(MakeStatTile("GP Packets Sent", s.GamepadPacketsSent?.ToString("N0", CultureInfo.InvariantCulture) ?? "N/A"));
                tiles.Children.Add(MakeStatTile("GP Packets Recv", s.GamepadPacketsReceived?.ToString("N0", CultureInfo.InvariantCulture) ?? "N/A"));
                tiles.Children.Add(MakeStatTile("Rumble Handled", s.RumblePacketsHandled.ToString("N0", CultureInfo.InvariantCulture)));
                tiles.Children.Add(MakeStatTile("Auth Rejections", s.AuthRejections.ToString("N0", CultureInfo.InvariantCulture)));
                tiles.Children.Add(MakeStatTile("USB URB Errors", s.UsbUrbErrors?.ToString("N0", CultureInfo.InvariantCulture) ?? "N/A"));
                tiles.Children.Add(MakeStatTile("Kernel Reclaim Errors", s.KernelReclaimErrors?.ToString("N0", CultureInfo.InvariantCulture) ?? "N/A"));
                cardStack.Children.Add(tiles);
            }
            else
            {
                cardStack.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(item.ErrorMessage) ? "Remote metrics could not be retrieved." : item.ErrorMessage,
                    FontSize = 12,
                    Foreground = fgSecondary,
                    TextWrapping = TextWrapping.Wrap
                });
            }

            panelDiagnosticsHosts.Children.Add(new Border
            {
                Background = bgPanel,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 12, 14, 10),
                Margin = new Thickness(0, 0, 0, 10),
                Child = cardStack
            });
        }

        foreach (var host in unpairedHosts)
        {
            var hdr = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            hdr.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = host.ServerIp,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = fgPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 2)
            });
            hdr.Children.Add(UiElementFactory.MakePill("Not Paired", statusWarn, "#332410"));
            hdr.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Pair this host to inspect authenticated remote metrics.",
                FontSize = 12,
                Foreground = fgSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            });

            panelDiagnosticsHosts.Children.Add(new Border
            {
                Background = bgPanel,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Child = hdr
            });
        }
    }

    private Border MakeStatTile(string label, string value, string? tooltip = null)
    {
        var stack = new StackPanel();
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)FindResource("FgSecondary"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = value,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Foreground = (Brush)FindResource("FgPrimary"),
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        return new Border
        {
            Background = (Brush)FindResource("BgRow"),
            BorderBrush = (Brush)FindResource("BorderSubtle"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Width = 156,
            Margin = new Thickness(0, 0, 8, 8),
            ToolTip = tooltip,
            Child = stack
        };
    }

    private static readonly HashSet<string> LocalOnlyIpcCommands = new(StringComparer.Ordinal)
    {
        IpcCommands.GetHealth,
        IpcCommands.GetSnapshot,
        IpcCommands.GetMetrics,
        IpcCommands.GetConfig,
        IpcCommands.GetDriverStatus,
        IpcCommands.GetGamepadSlots,
        IpcCommands.GetGamepadLiveStates,
        IpcCommands.ListPairedHosts
    };

    private static string FormatLocalIpcHistogramSummary(LocalMetricsSnapshot metrics)
    {
        var matches = metrics.Histograms
            .Where(h => string.Equals(h.Name, "etherbus.ipc.request.duration", StringComparison.Ordinal)
                && h.Count > 0
                && h.Tags.TryGetValue("command", out string? cmd)
                && LocalOnlyIpcCommands.Contains(cmd))
            .ToList();
        if (matches.Count == 0)
        {
            return "N/A";
        }

        long totalCount = matches.Sum(h => h.Count);
        double totalSum = matches.Sum(h => h.Sum);
        double avg = totalCount > 0 ? totalSum / totalCount : 0;
        double worstP95 = matches.Max(h => DiagnosticsReportFormatter.EstimateQuantileMs(h, 0.95));
        return $"{avg:0.0} / {worstP95:0.0} ms";
    }

    private static long SumCounter(LocalMetricsSnapshot metrics, string name, string tagKey, string tagValue) =>
        metrics.Counters
            .Where(c => string.Equals(c.Name, name, StringComparison.Ordinal)
                && c.Tags.TryGetValue(tagKey, out string? v)
                && string.Equals(v, tagValue, StringComparison.OrdinalIgnoreCase))
            .Sum(c => c.Value);

    private static long SumCounterExcluding(LocalMetricsSnapshot metrics, string name, string tagKey, params string[] excludedValues) =>
        metrics.Counters
            .Where(c => string.Equals(c.Name, name, StringComparison.Ordinal)
                && (!c.Tags.TryGetValue(tagKey, out string? v)
                    || !excludedValues.Any(ex => string.Equals(v, ex, StringComparison.OrdinalIgnoreCase))))
            .Sum(c => c.Value);

    private static long SumCounterAll(LocalMetricsSnapshot metrics, string name) =>
        metrics.Counters
            .Where(c => string.Equals(c.Name, name, StringComparison.Ordinal))
            .Sum(c => c.Value);

    private static double? FindGauge(LocalMetricsSnapshot metrics, string name)
    {
        var match = metrics.Gauges.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.Ordinal));
        return match?.Value;
    }

    private static string FormatUptime(long uptimeSeconds)
    {
        if (uptimeSeconds < 0)
        {
            return "N/A";
        }

        var ts = TimeSpan.FromSeconds(uptimeSeconds);
        if (ts.Days > 0)
        {
            return $"{ts.Days}d {ts.Hours}h {ts.Minutes}m";
        }

        if (ts.Hours > 0)
        {
            return $"{ts.Hours}h {ts.Minutes}m {ts.Seconds}s";
        }

        return $"{ts.Minutes}m {ts.Seconds}s";
    }
}
