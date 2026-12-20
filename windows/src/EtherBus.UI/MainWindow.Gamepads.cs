using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EtherBus.Core;
using Wpf.Ui.Controls;

namespace EtherBus.UI;

public partial class MainWindow
{
    private async Task RefreshGamepadStatusBadgesOnlyAsync()
    {
        var res = await _ipc.GetGamepadSlotsAsync();
        if (!res.IsSuccess)
        {
            return;
        }

        _gamepadBackendReady = res.Value!.BackendReady;
        _gamepadBackendSupportsRumble = res.Value.SupportsRumble;
        _lastGamepadStatuses = res.Value.Slots;
        UpdateGamepadControlStatus(res.Value);

        var statusOk = (Brush)FindResource("StatusOk");
        var statusWarn = (Brush)FindResource("StatusWarn");
        var fgSecondary = (Brush)FindResource("FgSecondary");

        foreach (var st in res.Value.Slots)
        {
            if (!_slotStatusPills.TryGetValue(st.Config.SlotIndex, out var ui))
            {
                continue;
            }

            var (text, fg, bgHex) = UiElementFactory.FormatSlotBadge(st, statusOk, statusWarn, fgSecondary);
            ui.Label.Text = text;
            ui.Label.Foreground = fg;
            ui.Pill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgHex));
        }
    }

    private async Task RefreshGamepadSlotsAsync()
    {
        var res = await _ipc.GetGamepadSlotsAsync();
        if (!res.IsSuccess)
        {
            _gamepadBackendReady = false;
            txtGamepadBackendTitle.Text = "Virtual Gamepad Backend (Offline)";
            txtGamepadBackendStatus.Text = res.ErrorMessage;
            panelGamepadLeasePills.Children.Clear();
            panelGamepadLeasePills.Visibility = Visibility.Collapsed;
            UpdateGamepadEditorButtons();
            return;
        }

        var data = res.Value!;
        _gamepadBackendReady = data.BackendReady;
        _gamepadBackendSupportsRumble = data.SupportsRumble;
        _lastGamepadStatuses = data.Slots;
        txtGamepadBackendTitle.Text = data.BackendReady ? "Virtual Gamepads · Ready" : "Virtual Gamepads · Elevation Required";
        UpdateGamepadControlStatus(data);
        txtGamepadBackendStatus.ToolTip = $"{data.BackendName}: {data.BackendStatus}";

        bannerGamepadElevation.Visibility = data.BackendReady ? Visibility.Collapsed : Visibility.Visible;
        txtElevationBannerMsg.Text = data.BackendStatus;

        _committedSlots = [.. data.Slots.Select(s => s.Config)];
        _editableSlots = [.. _committedSlots];
        RenderGamepadSlotEditors(data.Slots);
        UpdateGamepadEditorButtons();
    }

    private void UpdateGamepadControlStatus(GamepadSlotsResponse data)
    {
        txtGamepadBackendStatus.Text = data.BackendReady
            ? "Keep Player 1-4 assignments stable across sleep."
            : data.BackendStatus;

        panelGamepadLeasePills.Children.Clear();
        var hosts = data.Hosts;
        if (hosts is null || hosts.Count == 0)
        {
            panelGamepadLeasePills.Visibility = Visibility.Collapsed;
            return;
        }

        var statusOk = (Brush)FindResource("StatusOk");
        var statusWarn = (Brush)FindResource("StatusWarn");
        var statusErr = (Brush)FindResource("StatusErr");

        foreach (var h in hosts)
        {
            (string shortState, Brush fg, string bgHex) = h.ErrorCode switch
            {
                null or "" => ("Synced", statusOk, "#142B22"),
                "LEASE_BUSY" => ("Busy", statusWarn, "#332410"),
                "NOT_PAIRED" or "UNAUTHORIZED" or "HOST_IDENTITY_CHANGED" => ("Pair Required", statusWarn, "#332410"),
                "CONTROL_TIMEOUT" or "CONTROL_UNAVAILABLE" => ("Offline", statusWarn, "#332410"),
                _ => ("Error", statusErr, "#3B1A1E")
            };

            var (hostNickname, _) = HostNicknamePolicy.ResolveForHost(h.Host, _pairedHosts, _currentConfig.HostNicknames);
            string hostDisplay = hostNickname ?? h.Host;
            var pill = UiElementFactory.MakePill($"● {hostDisplay} · {shortState}", fg, bgHex);
            pill.Margin = new Thickness(0, 0, 6, 4);
            string hostWithIp = hostNickname is not null ? $"{hostNickname} ({h.Host})" : h.Host;
            pill.ToolTip = string.IsNullOrWhiteSpace(h.Message) ? $"{hostWithIp}: {shortState}" : $"{hostWithIp}: {h.Message}";
            panelGamepadLeasePills.Children.Add(pill);
        }

        panelGamepadLeasePills.Visibility = Visibility.Visible;
    }

    private void UpdateGamepadEditorButtons()
    {
        bool dirty = !GamepadSlotEditor.AreEquivalent(_editableSlots, _committedSlots);
        btnAddGamepadSlot.IsEnabled = _gamepadBackendReady && _editableSlots.Count < GamepadSlotEditor.MaxSlots;
        btnAddGamepadSlot.Appearance = !dirty && _editableSlots.Count == 0
            ? ControlAppearance.Primary
            : ControlAppearance.Secondary;
        btnAddGamepadSlot.ToolTip = _editableSlots.Count >= GamepadSlotEditor.MaxSlots
            ? "Maximum of 4 Xbox 360 / XInput slots reached (Windows XInput OS limit)."
            : "Add a persistent virtual gamepad slot (up to 4 Xbox 360 / XInput slots on Windows)";
        btnDiscardGamepadSlots.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        btnDiscardGamepadSlots.IsEnabled = _gamepadBackendReady && dirty;
        btnSaveGamepadSlots.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        btnSaveGamepadSlots.IsEnabled = _gamepadBackendReady && dirty;
    }

    private void RenderEditableSlotPreview()
    {
        var existingByHw = _lastGamepadStatuses
            .Where(s => !string.IsNullOrWhiteSpace(s.Config.BoundHardwareId))
            .GroupBy(s => s.Config.BoundHardwareId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var existingByIndex = _lastGamepadStatuses.ToDictionary(s => s.Config.SlotIndex);

        var previewStatuses = _editableSlots
            .Select(c =>
            {
                if (!string.IsNullOrWhiteSpace(c.BoundHardwareId) && existingByHw.TryGetValue(c.BoundHardwareId, out var byHw))
                {
                    return byHw with { Config = c };
                }

                if (existingByIndex.TryGetValue(c.SlotIndex, out var byIdx))
                {
                    return byIdx with { Config = c };
                }

                return new GamepadSlotStatus(c, GamepadSlotState.Idle, SupportsRumble: _gamepadBackendSupportsRumble);
            })
            .ToList();

        RenderGamepadSlotEditors(previewStatuses);
        UpdateGamepadEditorButtons();
    }

    private void BtnAddGamepadSlot_Click(object sender, RoutedEventArgs e)
    {
        string? defaultHost = !string.IsNullOrWhiteSpace(_currentConfig.DefaultHostIp)
            ? _currentConfig.DefaultHostIp
            : _pairedHosts.Count > 0 && _pairedHosts[0].Hosts.Count > 0 ? _pairedHosts[0].Hosts[0] : null;
        var added = GamepadSlotEditor.AddSlot(_editableSlots, defaultHost);
        if (!added.IsSuccess)
        {
            SetStatus(added.ErrorMessage);
            return;
        }
        _editableSlots = [.. added.Value!];
        RenderEditableSlotPreview();
    }

    private void BtnDiscardGamepadSlots_Click(object sender, RoutedEventArgs e)
    {
        _editableSlots = [.. _committedSlots];
        RenderGamepadSlotEditors(_lastGamepadStatuses);
        UpdateGamepadEditorButtons();
        SetStatus("Reverted unsaved gamepad slot changes.");
    }

    private void RemoveEditableSlot(int slotIndex)
    {
        var removed = GamepadSlotEditor.RemoveSlot(_editableSlots, slotIndex);
        if (!removed.IsSuccess)
        {
            SetStatus(removed.ErrorMessage);
            return;
        }
        _editableSlots = [.. removed.Value!];
        RenderEditableSlotPreview();
    }

    private void MoveEditableSlot(int slotIndex, int delta)
    {
        var moved = GamepadSlotEditor.MoveSlot(_editableSlots, slotIndex, delta);
        if (!moved.IsSuccess)
        {
            return;
        }

        _editableSlots = [.. moved.Value!];
        RenderEditableSlotPreview();
    }

    private async Task OptInDeviceToGamepadSlotAsync(string hostIp, string hardwareId, string description, string? serialNumber = null)
    {
        var currentRes = await _ipc.GetGamepadSlotsAsync();
        if (!currentRes.IsSuccess)
        {
            SetStatus($"Could not read gamepad slots: {currentRes.ErrorMessage}");
            return;
        }

        var currentConfigs = currentRes.Value!.Slots.Select(s => s.Config).ToList();
        var existing = GamepadSlotEditor.FindSlotForDevice(currentConfigs, hostIp, hardwareId, serialNumber);
        if (existing is not null)
        {
            NavGamepads_Click(navGamepads, new RoutedEventArgs());
            SetStatus($"'{description}' is already assigned to Player {existing.SlotIndex}.");
            return;
        }

        var added = GamepadSlotEditor.AddSlot(currentConfigs, hostIp, hardwareId, boundDeviceName: description, boundSerial: serialNumber);
        if (!added.IsSuccess)
        {
            SetStatus(added.ErrorMessage);
            return;
        }

        var saved = await _ipc.ConfigureGamepadSlotsAsync(added.Value!);
        if (!saved.IsSuccess)
        {
            SetStatus($"Could not add virtual gamepad slot: {saved.ErrorMessage}");
            return;
        }

        SetStatus($"Assigned '{description}' to Persistent Gamepad Player {added.Value!.Count}.");
        await RefreshSnapshotAsync();
        NavGamepads_Click(navGamepads, new RoutedEventArgs());
    }

    private void RenderGamepadSlotEditors(IReadOnlyList<GamepadSlotStatus> statuses)
    {
        panelGamepadSlots.Children.Clear();
        _slotStatusPills.Clear();
        _slotTesterPanels.Clear();
        var validIndices = _editableSlots.Select(static s => s.SlotIndex).ToHashSet();
        _expandedTesterSlots.RemoveWhere(i => !validIndices.Contains(i));
        var bgPanel = (Brush)FindResource("BgPanel");
        var border = (Brush)FindResource("BorderSubtle");
        var fgPrimary = (Brush)FindResource("FgPrimary");
        var fgSecondary = (Brush)FindResource("FgSecondary");
        var statusOk = (Brush)FindResource("StatusOk");
        var statusWarn = (Brush)FindResource("StatusWarn");

        if (_editableSlots.Count == 0)
        {
            var emptyStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            emptyStack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "No virtual slots yet",
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = fgPrimary,
                TextAlignment = TextAlignment.Center
            });
            emptyStack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Click Add Slot above, or choose Virtual Slot on a controller in Devices.",
                FontSize = 12,
                Foreground = fgSecondary,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            });

            panelGamepadSlots.Children.Add(new Border
            {
                Background = bgPanel,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(20, 22, 20, 22),
                Margin = new Thickness(0, 0, 0, 8),
                Child = emptyStack
            });
            UpdateGamepadTesterPolling();
            return;
        }

        // Build controller picker options from live discovered hosts, saved favorites, and bound slots' persisted names.
        var knownControllers = GamepadSlotEditor.BuildControllerOptions(
            _lastSnapshot?.DiscoveredHosts,
            _lastSnapshot?.Favorites,
            _editableSlots);

        for (int i = 0; i < _editableSlots.Count; i++)
        {
            int idx = i;
            var cfg = _editableSlots[idx];
            int slotNumber = cfg.SlotIndex;
            var st = statuses.FirstOrDefault(s => s.Config.SlotIndex == slotNumber);
            var profileInfo = GamepadSlotEditor.DescribeProfile(cfg.Profile, _gamepadBackendSupportsRumble);
            string? rumbleNote = _gamepadBackendSupportsRumble && !profileInfo.SupportsRumble
                ? profileInfo.CapabilitySummary
                : null;

            var hdr = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var hdrLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            hdrLeft.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = $"Player {slotNumber}",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = fgPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });

            var (pillText, pillFg, pillBg) = UiElementFactory.FormatSlotBadge(st, statusOk, statusWarn, fgSecondary);
            var statePill = UiElementFactory.MakePill(pillText, pillFg, pillBg);
            if (rumbleNote is not null)
            {
                statePill.ToolTip = rumbleNote;
            }

            if (statePill.Child is System.Windows.Controls.TextBlock pillLabel)
            {
                _slotStatusPills[slotNumber] = (statePill, pillLabel);
            }

            hdrLeft.Children.Add(statePill);

            var hdrNoteBlock = new System.Windows.Controls.TextBlock
            {
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            void UpdateSlotHeaderNote(VirtualGamepadProfileInfo info)
            {
                string? pNote = _gamepadBackendSupportsRumble && !info.SupportsRumble ? info.CapabilitySummary : null;
                string combined = string.Join(" · ", new[] { st?.ConflictReason, pNote }.Where(static s => !string.IsNullOrWhiteSpace(s)));
                hdrNoteBlock.Text = combined;
                hdrNoteBlock.ToolTip = string.IsNullOrEmpty(combined) ? null : combined;
                hdrNoteBlock.Foreground = st?.ConflictReason is not null ? statusWarn : fgSecondary;
                hdrNoteBlock.Visibility = string.IsNullOrEmpty(combined) ? Visibility.Collapsed : Visibility.Visible;
                statePill.ToolTip = pNote;
            }
            UpdateSlotHeaderNote(profileInfo);
            hdrLeft.Children.Add(hdrNoteBlock);

            Grid.SetColumn(hdrLeft, 0);
            hdr.Children.Add(hdrLeft);

            var hdrRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            bool isExpanded = _expandedTesterSlots.Contains(slotNumber);
            var testerPanel = new GamepadTesterPanel(slotNumber, cfg.Profile, TriggerTestRumbleFromUiAsync)
            {
                Visibility = isExpanded ? Visibility.Visible : Visibility.Collapsed
            };
            _slotTesterPanels[slotNumber] = testerPanel;

            var btnTest = new Wpf.Ui.Controls.Button
            {
                Icon = new SymbolIcon(isExpanded ? SymbolRegular.ChevronUp20 : SymbolRegular.ChevronDown20),
                Content = "Test",
                Appearance = isExpanded ? ControlAppearance.Secondary : ControlAppearance.Transparent,
                Foreground = isExpanded ? fgPrimary : fgSecondary,
                Height = 28,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(0, 0, 6, 0),
                FontSize = 11.5,
                IsEnabled = _gamepadBackendReady,
                ToolTip = $"Show or hide live input tester and rumble bench for Player {slotNumber}"
            };
            btnTest.Click += (_, _) =>
            {
                if (_expandedTesterSlots.Contains(slotNumber))
                {
                    _expandedTesterSlots.Remove(slotNumber);
                    testerPanel.Visibility = Visibility.Collapsed;
                    btnTest.Icon = new SymbolIcon(SymbolRegular.ChevronDown20);
                    btnTest.Appearance = ControlAppearance.Transparent;
                    btnTest.Foreground = fgSecondary;
                }
                else
                {
                    _expandedTesterSlots.Add(slotNumber);
                    testerPanel.Visibility = Visibility.Visible;
                    btnTest.Icon = new SymbolIcon(SymbolRegular.ChevronUp20);
                    btnTest.Appearance = ControlAppearance.Secondary;
                    btnTest.Foreground = fgPrimary;
                    _ = PollGamepadTesterTickAsync();
                }

                UpdateGamepadTesterPolling();
            };
            hdrRight.Children.Add(btnTest);

            var btnUp = new Wpf.Ui.Controls.Button
            {
                Icon = new SymbolIcon(SymbolRegular.ArrowUp20),
                Appearance = ControlAppearance.Transparent,
                Foreground = fgSecondary,
                Height = 28,
                Width = 30,
                Padding = new Thickness(0),
                IsEnabled = _gamepadBackendReady && idx > 0,
                ToolTip = $"Move Player {slotNumber} up to Player {slotNumber - 1}"
            };
            btnUp.Click += (_, _) => MoveEditableSlot(slotNumber, -1);
            System.Windows.Automation.AutomationProperties.SetName(btnUp, $"Move Player {slotNumber} up");
            hdrRight.Children.Add(btnUp);

            var btnDown = new Wpf.Ui.Controls.Button
            {
                Icon = new SymbolIcon(SymbolRegular.ArrowDown20),
                Appearance = ControlAppearance.Transparent,
                Foreground = fgSecondary,
                Height = 28,
                Width = 30,
                Padding = new Thickness(0),
                Margin = new Thickness(2, 0, 0, 0),
                IsEnabled = _gamepadBackendReady && idx < _editableSlots.Count - 1,
                ToolTip = $"Move Player {slotNumber} down to Player {slotNumber + 1}"
            };
            btnDown.Click += (_, _) => MoveEditableSlot(slotNumber, +1);
            System.Windows.Automation.AutomationProperties.SetName(btnDown, $"Move Player {slotNumber} down");
            hdrRight.Children.Add(btnDown);

            var btnRemove = new Wpf.Ui.Controls.Button
            {
                Icon = new SymbolIcon(SymbolRegular.Delete20),
                Appearance = ControlAppearance.Transparent,
                Foreground = fgSecondary,
                Height = 28,
                Width = 30,
                Padding = new Thickness(0),
                Margin = new Thickness(4, 0, 0, 0),
                IsEnabled = _gamepadBackendReady,
                ToolTip = $"Remove Player {slotNumber} slot"
            };
            btnRemove.Click += (_, _) => RemoveEditableSlot(slotNumber);
            System.Windows.Automation.AutomationProperties.SetName(btnRemove, $"Remove Player {slotNumber} slot");
            hdrRight.Children.Add(btnRemove);

            Grid.SetColumn(hdrRight, 1);
            hdr.Children.Add(hdrRight);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(175) });

            var nameCol = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            nameCol.Children.Add(new System.Windows.Controls.TextBlock { Text = "Display Label", FontSize = 11, Foreground = fgSecondary, Margin = new Thickness(0, 0, 0, 4) });
            var lblBox = new Wpf.Ui.Controls.TextBox
            {
                Text = cfg.Label,
                PlaceholderText = $"EtherBus Player {slotNumber}",
                Height = 36,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "Friendly label shown in EtherBus and Linux uinput. Windows XInput games identify Xbox 360 slots as standard Xbox 360 Controllers."
            };
            System.Windows.Automation.AutomationProperties.SetName(lblBox, $"Player {slotNumber} display label");
            lblBox.TextChanged += (_, _) =>
            {
                _editableSlots[idx] = _editableSlots[idx] with { Label = lblBox.Text };
                UpdateGamepadEditorButtons();
            };
            nameCol.Children.Add(lblBox);
            Grid.SetColumn(nameCol, 0);
            grid.Children.Add(nameCol);

            var hwCol = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            hwCol.Children.Add(new System.Windows.Controls.TextBlock { Text = "Assigned Controller", FontSize = 11, Foreground = fgSecondary, Margin = new Thickness(0, 0, 0, 4) });
            var hwCombo = new ComboBox
            {
                Height = 36,
                IsEditable = true,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "Select a discovered or favorited controller, or type a custom VID:PID (e.g. 2dc8:310b)"
            };
            System.Windows.Automation.AutomationProperties.SetName(hwCombo, $"Player {slotNumber} assigned controller");
            hwCombo.Items.Add(new ComboBoxItem { Content = "(Unassigned)", Tag = null });
            foreach (var option in knownControllers)
            {
                hwCombo.Items.Add(new ComboBoxItem { Content = option.Display, Tag = option });
            }

            if (!string.IsNullOrWhiteSpace(cfg.BoundHardwareId))
            {
                var matchedOption = GamepadSlotEditor.FindMatchingOption(knownControllers, cfg);
                var matchingItem = matchedOption is null
                    ? null
                    : hwCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(ci => Equals(ci.Tag, matchedOption));
                if (matchingItem is not null)
                {
                    hwCombo.SelectedItem = matchingItem;
                }
                else
                {
                    hwCombo.Text = cfg.BoundHardwareId;
                }
            }
            else
            {
                hwCombo.SelectedIndex = 0;
            }

            void ApplyHwSelection()
            {
                string? fallbackHost = !string.IsNullOrWhiteSpace(_currentConfig.DefaultHostIp)
                    ? _currentConfig.DefaultHostIp
                    : _pairedHosts.Count > 0 && _pairedHosts[0].Hosts.Count > 0 ? _pairedHosts[0].Hosts[0] : null;
                var selectedItem = hwCombo.SelectedItem as ComboBoxItem;
                bool isUnassigned = selectedItem is not null && selectedItem.Tag is null;
                var selectedOption = selectedItem?.Tag as ControllerPickerOption;
                _editableSlots[idx] = GamepadSlotEditor.ApplyControllerSelection(
                    _editableSlots[idx],
                    selectedOption,
                    isUnassigned,
                    hwCombo.Text,
                    fallbackHost);
                UpdateGamepadEditorButtons();
            }

            hwCombo.SelectionChanged += (_, _) => ApplyHwSelection();
            hwCombo.LostFocus += (_, _) => ApplyHwSelection();
            hwCol.Children.Add(hwCombo);
            Grid.SetColumn(hwCol, 1);
            grid.Children.Add(hwCol);

            var profCol = new StackPanel();
            profCol.Children.Add(new System.Windows.Controls.TextBlock { Text = "Emulated Profile", FontSize = 11, Foreground = fgSecondary, Margin = new Thickness(0, 0, 0, 4) });
            var profBox = new ComboBox
            {
                Height = 36,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = profileInfo.CapabilitySummary
            };
            System.Windows.Automation.AutomationProperties.SetName(profBox, $"Player {slotNumber} emulated profile");
            foreach (var p in Enum.GetValues<VirtualGamepadProfile>())
            {
                var info = GamepadSlotEditor.DescribeProfile(p, _gamepadBackendSupportsRumble);
                var item = new ComboBoxItem
                {
                    Content = info.DisplayName,
                    Tag = p,
                    ToolTip = info.CapabilitySummary
                };
                profBox.Items.Add(item);
                if (p == cfg.Profile)
                {
                    profBox.SelectedItem = item;
                }
            }
            profBox.SelectionChanged += (_, _) =>
            {
                if (profBox.SelectedItem is ComboBoxItem { Tag: VirtualGamepadProfile p })
                {
                    _editableSlots[idx] = _editableSlots[idx] with { Profile = p };
                    var selectedInfo = GamepadSlotEditor.DescribeProfile(p, _gamepadBackendSupportsRumble);
                    profBox.ToolTip = selectedInfo.CapabilitySummary;
                    testerPanel.ApplyProfileGlyphs(p);
                    UpdateSlotHeaderNote(selectedInfo);
                    UpdateGamepadEditorButtons();
                }
            };
            profCol.Children.Add(profBox);
            Grid.SetColumn(profCol, 2);
            grid.Children.Add(profCol);

            var stack = new StackPanel();
            stack.Children.Add(hdr);
            stack.Children.Add(grid);
            stack.Children.Add(testerPanel);

            panelGamepadSlots.Children.Add(new Border
            {
                Background = bgPanel,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Child = stack
            });
        }

        UpdateGamepadTesterPolling();
    }

    private void UpdateGamepadTesterPolling()
    {
        bool shouldPoll = !_closing &&
            !_isSessionLocked &&
            WindowState != WindowState.Minimized &&
            viewGamepads.Visibility == Visibility.Visible &&
            _expandedTesterSlots.Count > 0;
        if (shouldPoll && !_gamepadTesterTimer.IsEnabled)
        {
            _gamepadTesterTimer.Start();
        }
        else if (!shouldPoll && _gamepadTesterTimer.IsEnabled)
        {
            _gamepadTesterTimer.Stop();
        }
    }

    private async Task PollGamepadTesterTickAsync()
    {
        if (_isTesterPolling || _closing || WindowState == WindowState.Minimized ||
            viewGamepads.Visibility != Visibility.Visible || _expandedTesterSlots.Count == 0)
        {
            return;
        }

        _isTesterPolling = true;
        try
        {
            var res = await _ipc.GetGamepadLiveStatesAsync(_windowLifetime.Token);
            if (_closing)
            {
                return;
            }

            if (!res.IsSuccess)
            {
                foreach (int slotIndex in _expandedTesterSlots)
                {
                    if (_slotTesterPanels.TryGetValue(slotIndex, out var panel))
                    {
                        panel.UpdateOffline(res.ErrorMessage);
                    }
                }
                return;
            }

            var bySlot = res.Value!.Slots.ToDictionary(static s => s.SlotIndex);
            var nowUtc = res.Value.CapturedAtUtc;
            foreach (int slotIndex in _expandedTesterSlots)
            {
                if (_slotTesterPanels.TryGetValue(slotIndex, out var panel))
                {
                    bySlot.TryGetValue(slotIndex, out var snap);
                    panel.Update(snap, nowUtc);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Window closing
        }
        finally
        {
            _isTesterPolling = false;
        }
    }

    private async Task TriggerTestRumbleFromUiAsync(int slotIndex, byte largeMotor, byte smallMotor)
    {
        var res = await _ipc.TestGamepadRumbleAsync(slotIndex, largeMotor, smallMotor, 400, _windowLifetime.Token);
        if (res.IsSuccess)
        {
            SetStatus($"Sent 400 ms rumble test pulse to Player {slotIndex}.");
        }
        else
        {
            SetStatus($"Rumble test unavailable for Player {slotIndex}: {res.ErrorMessage}");
        }
    }

    private async void BtnSaveGamepadSlots_Click(object sender, RoutedEventArgs e)
    {
        var res = await _ipc.ConfigureGamepadSlotsAsync(_editableSlots);
        if (res.IsSuccess)
        {
            SetStatus($"Saved {_editableSlots.Count} persistent gamepad slot(s).");
            await RefreshGamepadSlotsAsync();
            await RefreshSnapshotAsync();
        }
        else
        {
            SetStatus($"Slot save failed: {res.ErrorMessage}");
        }
    }
}
