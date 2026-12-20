using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EtherBus.Core;
using Wpf.Ui.Controls;

namespace EtherBus.UI;

public partial class MainWindow
{
    private void RenderOfflineCard()
    {
        _renderedSnapshot = null;
        _pairedHosts = [];
        _renderedSettingsPairedSignature = null;
        RenderPairedHostsSettings();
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

                string displayName = dev.Description;
                if (displayName.Contains("unknown", StringComparison.OrdinalIgnoreCase))
                {
                    string? betterName = snap.DiscoveredHosts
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
                    {
                        displayName = betterName;
                    }
                }

                var info = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new System.Windows.Controls.TextBlock { Text = displayName, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary, VerticalAlignment = VerticalAlignment.Center });
                info.Children.Add(UiElementFactory.MakePill($"PORT {dev.Port}", statusOk, "#142B22"));
                var (attachedNick, _) = HostNicknamePolicy.ResolveForHost(dev.ServerIp, _pairedHosts, snap.Config?.HostNicknames ?? _currentConfig.HostNicknames);
                string hostTag = attachedNick is not null ? $"{attachedNick} ({dev.ServerIp}) · {dev.BusId}" : $"{dev.ServerIp} · {dev.BusId}";
                info.Children.Add(UiElementFactory.MakePill(hostTag, fgSecondary, "#222632"));
                Grid.SetColumn(info, 0);
                row.Children.Add(info);

                var btnDetach = new Wpf.Ui.Controls.Button { Content = "Detach", Appearance = ControlAppearance.Secondary, Height = 30 };
                int port = dev.Port;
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
                var pairedHost = FindPairedHost(host.ServerIp);

                var hdr = new Grid();
                hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var hdrLeft = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                string? hostNickname = pairedHost is not null
                    ? HostNicknamePolicy.LookupByFingerprint(pairedHost.Fingerprint, snap.Config?.HostNicknames ?? _currentConfig.HostNicknames)
                    : null;
                hdrLeft.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = hostNickname ?? host.ServerIp,
                    FontSize = 14.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = fgPrimary,
                    VerticalAlignment = VerticalAlignment.Center
                });
                if (hostNickname is not null)
                {
                    hdrLeft.Children.Add(UiElementFactory.MakePill(host.ServerIp, fgSecondary, "#222632"));
                }
                var latencyPill = UiElementFactory.MakePill($"{host.LatencyMs:F1} ms", statusOk, "#142B22");
                _hostLatencyLabels[host.ServerIp] = (System.Windows.Controls.TextBlock)latencyPill.Child;
                hdrLeft.Children.Add(latencyPill);
                int evdevOnlyCount = host.Gamepads?.Count(g =>
                    !host.Devices.Any(d =>
                        !string.IsNullOrEmpty(g.UsbBusId) &&
                        string.Equals(d.BusId, g.UsbBusId, StringComparison.OrdinalIgnoreCase))) ?? 0;
                int hostDeviceTotal = host.Devices.Count + evdevOnlyCount;
                hdrLeft.Children.Add(UiElementFactory.MakePill($"{hostDeviceTotal} device{(hostDeviceTotal == 1 ? "" : "s")}", fgSecondary, "#222632"));

                var pairingPill = _pairedHostsError is not null
                    ? UiElementFactory.MakePill("Status unknown", fgSecondary, "#222632")
                    : pairedHost is not null
                        ? UiElementFactory.MakePill("Paired", statusOk, "#142B22")
                        : UiElementFactory.MakePill("Unpaired", statusWarn, "#332410");
                pairingPill.ToolTip = _pairedHostsError is not null
                    ? $"Pairing status could not be loaded: {_pairedHostsError}"
                    : pairedHost is not null
                        ? $"Paired for encrypted control · {PairingDisplay.ShortFingerprint(pairedHost.Fingerprint)}"
                        : "Not paired for encrypted control yet";
                hdrLeft.Children.Add(pairingPill);

                Grid.SetColumn(hdrLeft, 0);
                hdr.Children.Add(hdrLeft);

                string hostIp = host.ServerIp;
                string? expectedFp = pairedHost?.Fingerprint;
                var btnPairAction = _pairedHostsError is null && pairedHost is not null
                    ? new Wpf.Ui.Controls.Button
                    {
                        Content = "Unpair",
                        Icon = new SymbolIcon(SymbolRegular.LockOpen24),
                        Appearance = ControlAppearance.Secondary,
                        Height = 30,
                        ToolTip = $"Revoke this PC on {hostIp} and remove local credentials"
                    }
                    : new Wpf.Ui.Controls.Button
                    {
                        Content = "Pair",
                        Icon = new SymbolIcon(SymbolRegular.LockClosed24),
                        Appearance = ControlAppearance.Primary,
                        Height = 30,
                        ToolTip = $"Verify fingerprint and pair with {hostIp} for encrypted control"
                    };
                btnPairAction.Click += async (_, _) =>
                {
                    if (_pairedHostsError is null && expectedFp is not null)
                    {
                        await UnpairHostAsync(hostIp, expectedFp);
                    }
                    else
                    {
                        await PairHostAsync(hostIp);
                    }
                };

                var hdrActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                hdrActions.Children.Add(btnPairAction);

                bool hasAttachedOnHost = snap.AttachedDevices.Any(a =>
                    string.Equals(a.ServerIp, hostIp, StringComparison.OrdinalIgnoreCase));
                if (!hasAttachedOnHost)
                {
                    var btnRemoveHost = new Wpf.Ui.Controls.Button
                    {
                        Icon = new SymbolIcon(SymbolRegular.Dismiss20),
                        Appearance = ControlAppearance.Transparent,
                        Foreground = fgSecondary,
                        Height = 30,
                        Width = 32,
                        Padding = new Thickness(0),
                        Margin = new Thickness(6, 0, 0, 0),
                        ToolTip = $"Remove {hostIp} from Remote Hosts"
                    };
                    System.Windows.Automation.AutomationProperties.SetName(btnRemoveHost, $"Remove {hostIp} from Remote Hosts");
                    btnRemoveHost.Click += async (_, _) =>
                    {
                        await _ipc.RemoveHostAsync(hostIp);
                        await RefreshSnapshotAsync();
                    };
                    hdrActions.Children.Add(btnRemoveHost);
                }

                Grid.SetColumn(hdrActions, 1);
                hdr.Children.Add(hdrActions);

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

                    var boundSlot = GamepadSlotEditor.FindSlotForDevice(snap.Config?.GamepadSlots, host.ServerIp, dev.HardwareId);
                    var routing = GamepadSlotEditor.ClassifyDeviceRouting(
                        isAttachedRaw: isAttached,
                        isFavorite: isFav,
                        boundSlot: boundSlot,
                        isLikelyGamepad: GamepadSlotEditor.IsLikelyGamepad(dev.Description, dev.HardwareId),
                        hostPaired: pairedHost is not null);

                    var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                    left.Children.Add(new System.Windows.Controls.TextBlock { Text = dev.Description, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary, TextTrimming = TextTrimming.CharacterEllipsis });
                    var meta = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
                    var busPill = UiElementFactory.MakePill($"BUS {dev.BusId}", fgSecondary, "#222632");
                    busPill.Margin = new Thickness(0, 0, 6, 0);
                    meta.Children.Add(busPill);
                    if (routing.Mode == DeviceRoutingMode.VirtualGamepadSlot)
                    {
                        var modePill = UiElementFactory.MakePill("VIRTUAL SLOT", (Brush)FindResource("StatusInfo"), "#1B2A44");
                        modePill.Margin = new Thickness(0, 0, 6, 0);
                        modePill.ToolTip = $"Streams into Persistent Virtual Gamepad Player {routing.SlotIndex}; raw USB/IP passthrough is bypassed";
                        meta.Children.Add(modePill);
                    }
                    else if (routing.Mode == DeviceRoutingMode.RawUsbIpAttached)
                    {
                        var modePill = UiElementFactory.MakePill("RAW USB/IP", statusOk, "#142B22");
                        modePill.Margin = new Thickness(0, 0, 6, 0);
                        modePill.ToolTip = "Forwarded directly over raw USB/IP passthrough";
                        meta.Children.Add(modePill);
                    }
                    if (!string.IsNullOrEmpty(dev.HardwareId))
                    {
                        meta.Children.Add(new System.Windows.Controls.TextBlock { Text = dev.HardwareId, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11.5, Foreground = fgSecondary, VerticalAlignment = VerticalAlignment.Center });
                    }

                    left.Children.Add(meta);
                    Grid.SetColumn(left, 0);
                    rowGrid.Children.Add(left);

                    var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

                    if (routing.Mode == DeviceRoutingMode.VirtualGamepadSlot)
                    {
                        var btnSlot = new Wpf.Ui.Controls.Button
                        {
                            Content = $"Player {routing.SlotIndex}",
                            Icon = new SymbolIcon(SymbolRegular.Games20),
                            Appearance = ControlAppearance.Secondary,
                            Height = 30,
                            ToolTip = $"Managed by Persistent Virtual Gamepad Player {routing.SlotIndex} (stays mounted across sleep and wake). Click to open Gamepads."
                        };
                        btnSlot.Click += (_, _) => NavGamepads_Click(navGamepads, new RoutedEventArgs());
                        right.Children.Add(btnSlot);
                    }
                    else
                    {
                        if (routing.Mode == DeviceRoutingMode.AvailableGamepad && !string.IsNullOrEmpty(dev.HardwareId))
                        {
                            string devHost = host.ServerIp;
                            string devHw = dev.HardwareId;
                            string devDesc = dev.Description;
                            var btnOptIn = new Wpf.Ui.Controls.Button
                            {
                                Content = "Virtual Slot",
                                Icon = new SymbolIcon(SymbolRegular.Games20),
                                Appearance = ControlAppearance.Secondary,
                                Height = 30,
                                Margin = new Thickness(0, 0, 6, 0),
                                ToolTip = "Recommended for XInput controllers: keeps Player 1-4 mounted across sleep and wake instead of raw USB/IP hotplugs"
                            };
                            btnOptIn.Click += async (_, _) => await OptInDeviceToGamepadSlotAsync(devHost, devHw, devDesc);
                            right.Children.Add(btnOptIn);
                        }

                        var btnFav = new Wpf.Ui.Controls.Button
                        {
                            Icon = new SymbolIcon(SymbolRegular.Star20) { Filled = isFav },
                            Appearance = ControlAppearance.Transparent,
                            Foreground = isFav ? statusWarn : fgSecondary,
                            ToolTip = isFav ? "Remove from Raw USB/IP Favorites" : "Save as Raw USB/IP Favorite (auto-attach physical USB device for peripherals or non-XInput pads)",
                            Height = 30,
                            Width = 34,
                            Padding = new Thickness(0),
                            Margin = new Thickness(0, 0, 6, 0)
                        };
                        System.Windows.Automation.AutomationProperties.SetName(btnFav, isFav ? "Remove from Raw USB/IP Favorites" : "Save as Raw USB/IP Favorite");
                        btnFav.Click += async (_, _) =>
                        {
                            if (isFav)
                            {
                                await _ipc.RemoveFavoriteAsync(host.ServerIp, dev.BusId, dev.HardwareId);
                            }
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
                            MinWidth = 76,
                            ToolTip = isAttached
                                ? "Currently attached via raw USB/IP passthrough"
                                : "Attach via raw USB/IP passthrough (forwards the physical USB device directly; disconnects when a wireless controller sleeps)"
                        };
                        btnAttach.Click += async (_, _) =>
                        {
                            var res = await _ipc.AttachDeviceAsync(host.ServerIp, dev.BusId, dev.Description);
                            SetStatus(res.IsSuccess ? $"Attached {dev.Description} ({dev.BusId})." : $"Attach failed: {res.ErrorMessage}");
                            await RefreshSnapshotAsync();
                        };
                        right.Children.Add(btnAttach);
                    }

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

                if (host.Gamepads is not null)
                {
                    foreach (var gp in host.Gamepads)
                    {
                        bool alreadyListedAsUsb = !string.IsNullOrEmpty(gp.UsbBusId) &&
                            host.Devices.Any(d => string.Equals(d.BusId, gp.UsbBusId, StringComparison.OrdinalIgnoreCase));
                        if (alreadyListedAsUsb)
                        {
                            continue;
                        }

                        var boundSlot = GamepadSlotEditor.FindSlotForDevice(snap.Config?.GamepadSlots, host.ServerIp, gp.HardwareId, gp.SerialNumber);
                        var rowGrid = new Grid();
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                        left.Children.Add(new System.Windows.Controls.TextBlock { Text = gp.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary, TextTrimming = TextTrimming.CharacterEllipsis });
                        var meta = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
                        string transportTag = string.Equals(gp.Transport, "bluetooth", StringComparison.OrdinalIgnoreCase) ? "BLUETOOTH" : "USB EVDEV";
                        var transportPill = UiElementFactory.MakePill(transportTag, fgSecondary, "#222632");
                        transportPill.Margin = new Thickness(0, 0, 6, 0);
                        meta.Children.Add(transportPill);
                        if (boundSlot is not null)
                        {
                            var modePill = UiElementFactory.MakePill("VIRTUAL SLOT", (Brush)FindResource("StatusInfo"), "#1B2A44");
                            modePill.Margin = new Thickness(0, 0, 6, 0);
                            modePill.ToolTip = $"Streams into Persistent Virtual Gamepad Player {boundSlot.SlotIndex}";
                            meta.Children.Add(modePill);
                        }

                        string idText = !string.IsNullOrWhiteSpace(gp.SerialNumber)
                            ? $"{gp.HardwareId} · #{gp.SerialNumber}"
                            : gp.HardwareId;
                        if (!string.IsNullOrEmpty(idText))
                        {
                            meta.Children.Add(new System.Windows.Controls.TextBlock { Text = idText, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11.5, Foreground = fgSecondary, VerticalAlignment = VerticalAlignment.Center });
                        }

                        left.Children.Add(meta);
                        Grid.SetColumn(left, 0);
                        rowGrid.Children.Add(left);

                        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                        if (boundSlot is not null)
                        {
                            var btnSlot = new Wpf.Ui.Controls.Button
                            {
                                Content = $"Player {boundSlot.SlotIndex}",
                                Icon = new SymbolIcon(SymbolRegular.Games20),
                                Appearance = ControlAppearance.Secondary,
                                Height = 30,
                                ToolTip = $"Managed by Persistent Virtual Gamepad Player {boundSlot.SlotIndex}. Click to open Gamepads."
                            };
                            btnSlot.Click += (_, _) => NavGamepads_Click(navGamepads, new RoutedEventArgs());
                            right.Children.Add(btnSlot);
                        }
                        else if (pairedHost is not null && !string.IsNullOrEmpty(gp.HardwareId))
                        {
                            string gpHost = host.ServerIp;
                            string gpHw = gp.HardwareId;
                            string gpName = gp.Name;
                            string? gpSerial = gp.SerialNumber;
                            var btnOptIn = new Wpf.Ui.Controls.Button
                            {
                                Content = "Virtual Slot",
                                Icon = new SymbolIcon(SymbolRegular.Games20),
                                Appearance = ControlAppearance.Secondary,
                                Height = 30,
                                ToolTip = "Bind this Linux evdev gamepad to Persistent Virtual Gamepad Player 1-4"
                            };
                            btnOptIn.Click += async (_, _) => await OptInDeviceToGamepadSlotAsync(gpHost, gpHw, gpName, gpSerial);
                            right.Children.Add(btnOptIn);
                        }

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
            panelCards.Children.Add(UiElementFactory.MakeSectionHeader($"USB/IP FAVORITES ({snap.Favorites.Count})", statusWarn));
            foreach (var fav in snap.Favorites)
            {
                var fGrid = new Grid();
                fGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                fGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var fLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                fLeft.Children.Add(new System.Windows.Controls.TextBlock { Text = fav.Description, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = fgPrimary, TextTrimming = TextTrimming.CharacterEllipsis });
                var fMeta = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
                var addrPill = UiElementFactory.MakePill($"{fav.ServerIp} · {fav.BusId}", fgSecondary, "#222632");
                addrPill.Margin = new Thickness(0, 0, 6, 0);
                fMeta.Children.Add(addrPill);
                if (!string.IsNullOrEmpty(fav.HardwareId))
                {
                    fMeta.Children.Add(new System.Windows.Controls.TextBlock { Text = fav.HardwareId, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11.5, Foreground = fgSecondary, VerticalAlignment = VerticalAlignment.Center });
                }

                var boundSlot = GamepadSlotEditor.FindSlotForDevice(snap.Config?.GamepadSlots, fav.ServerIp, fav.HardwareId);
                if (boundSlot is not null)
                {
                    var slotPill = UiElementFactory.MakePill($"Paused · Virtual Slot {boundSlot.SlotIndex}", statusWarn, "#332410");
                    slotPill.Margin = new Thickness(8, 0, 0, 0);
                    slotPill.ToolTip = $"Virtual Slot {boundSlot.SlotIndex} owns this controller, so raw USB/IP auto-attach is paused. Remove this favorite if you only use Virtual Slot mode.";
                    fMeta.Children.Add(slotPill);
                }
                fLeft.Children.Add(fMeta);
                Grid.SetColumn(fLeft, 0);
                fGrid.Children.Add(fLeft);

                var fRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                string policyLabel = fav.Policy switch
                {
                    FavoriteAttachPolicy.OnlyDuringStream => "Stream Only",
                    FavoriteAttachPolicy.Always => "Always",
                    _ => "Manual"
                };
                var btnPolicy = new Wpf.Ui.Controls.Button
                {
                    Content = policyLabel,
                    Appearance = ControlAppearance.Secondary,
                    Foreground = boundSlot is not null ? fgSecondary : statusInfo,
                    IsEnabled = boundSlot is null,
                    Height = 30,
                    Padding = new Thickness(10, 0, 10, 0),
                    Margin = new Thickness(0, 0, 6, 0),
                    ToolTip = boundSlot is not null
                        ? $"Paused while Virtual Slot {boundSlot.SlotIndex} owns this controller"
                        : "Click to cycle raw USB/IP attach policy: Stream Only -> Always -> Manual"
                };
                ToolTipService.SetShowOnDisabled(btnPolicy, true);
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
                System.Windows.Automation.AutomationProperties.SetName(btnRemoveFav, "Remove from Favorites");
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
        string ip = txtHostIp.Text.Trim();
        SetStatus($"Querying {ip} via EtherBus.Service...");
        var res = await _ipc.QueryHostAsync(ip);
        if (!res.IsSuccess)
        {
            SetStatus($"Query failed: {res.ErrorMessage}");
            return;
        }
        await RefreshSnapshotAsync();
    }

    private PairedHost? FindPairedHost(string serverIp) =>
        _pairedHosts.FirstOrDefault(p =>
            p.Hosts.Any(h => string.Equals(h, serverIp, StringComparison.OrdinalIgnoreCase)));

    private async Task<bool> PairHostAsync(string rawHost)
    {
        if (_closing || _pairingOperationActive)
        {
            return false;
        }

        string host = rawHost.Trim();
        var validated = DeviceLifecycleEngine.ValidateHostAddress(host);
        if (!validated.IsSuccess)
        {
            SetStatus($"Enter a valid host IP or hostname to pair. ({validated.ErrorMessage})");
            return false;
        }
        host = validated.Value!;

        _pairingOperationActive = true;
        try
        {
            var ct = _windowLifetime.Token;
            SetStatus($"Reading TLS fingerprint from {host}...");
            var identity = await _ipc.InspectControlIdentityAsync(host, ct);
            if (_closing)
            {
                return false;
            }

            if (!identity.IsSuccess)
            {
                SetStatus($"Could not read fingerprint from {host}: {identity.ErrorMessage}");
                return false;
            }

            string fingerprint = identity.Value!.Fingerprint;
            var dialog = new PairHostDialog(
                this,
                host,
                fingerprint,
                (code, submitCt) => _ipc.PairHostAsync(new PairHostPayload(host, fingerprint, code), submitCt));

            if (dialog.ShowDialog() != true)
            {
                SetStatus("Pairing cancelled.");
                await RefreshSnapshotAsync();
                return false;
            }

            SetStatus($"Paired with {host} ({PairingDisplay.ShortFingerprint(fingerprint)}). Gamepad leases will synchronize automatically.");
            await RefreshSnapshotAsync();
            return true;
        }
        finally
        {
            _pairingOperationActive = false;
        }
    }

    private async Task UnpairHostAsync(string rawHost, string? expectedFingerprint = null)
    {
        if (_closing || _pairingOperationActive)
        {
            return;
        }

        string host = rawHost.Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            return;
        }

        _pairingOperationActive = true;
        try
        {
            var ct = _windowLifetime.Token;
            if (!string.IsNullOrWhiteSpace(expectedFingerprint))
            {
                var latest = await _ipc.ListPairedHostsAsync(ct);
                if (_closing)
                {
                    return;
                }

                if (!latest.IsSuccess)
                {
                    _pairedHostsError = latest.ErrorMessage;
                    SetStatus($"Could not verify paired hosts before unpairing: {latest.ErrorMessage}");
                    RenderPairedHostsSettings();
                    return;
                }
                _pairedHosts = latest.Value!;
                _pairedHostsError = null;
                var currentMatch = FindPairedHost(host);
                if (currentMatch is null || !string.Equals(currentMatch.Fingerprint, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    SetStatus($"Pairing for {host} changed before unpair was confirmed. Refreshing list.");
                    await RefreshSnapshotAsync();
                    return;
                }
            }

            if (!ConfirmDialog.Show(
                this,
                "Unpair Host",
                $"Revoke this PC on {host} and remove its local pairing credentials?",
                SymbolRegular.LockOpen24,
                "Unpair",
                ControlAppearance.Danger))
            {
                return;
            }

            var result = await _ipc.ForgetHostAsync(new ForgetHostPayload(host), ct);
            if (_closing)
            {
                return;
            }

            if (!result.IsSuccess && ConfirmDialog.Show(
                this,
                "Host Unreachable",
                $"{result.ErrorMessage}\n\nRevoke this PC in Android Settings when the host is back online. Remove only the local credentials from this PC now?",
                SymbolRegular.Warning24,
                "Remove Locally",
                ControlAppearance.Danger))
            {
                result = await _ipc.ForgetHostAsync(new ForgetHostPayload(host, LocalOnly: true), ct);
                if (_closing)
                {
                    return;
                }
            }

            SetStatus(result.IsSuccess ? $"Local pairing removed for {host}." : result.ErrorMessage);
            await RefreshSnapshotAsync();
        }
        finally
        {
            _pairingOperationActive = false;
        }
    }

    private void TxtHostIp_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            BtnQueryHost_Click(sender, e);
        }
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) =>
        await RefreshSnapshotAsync(verifyPairedHosts: true);
}
