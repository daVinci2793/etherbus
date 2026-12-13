using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EtherBus.Core;

namespace EtherBus.UI;

public partial class MainWindow
{
    private async Task RefreshGamepadStatusBadgesOnlyAsync()
    {
        var res = await _ipc.GetGamepadSlotsAsync();
        if (!res.IsSuccess) return;
        _gamepadBackendSupportsRumble = res.Value!.SupportsRumble;
        _lastGamepadStatuses = res.Value.Slots;
        UpdateGamepadControlStatus(res.Value);

        var statusOk = (Brush)FindResource("StatusOk");
        var statusWarn = (Brush)FindResource("StatusWarn");
        var fgSecondary = (Brush)FindResource("FgSecondary");

        foreach (var st in res.Value.Slots)
        {
            if (!_slotStatusPills.TryGetValue(st.Config.SlotIndex, out var ui)) continue;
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
            txtGamepadBackendTitle.Text = "Virtual Gamepad Backend (Offline)";
            txtGamepadBackendStatus.Text = res.ErrorMessage;
            return;
        }

        var data = res.Value!;
        _gamepadBackendSupportsRumble = data.SupportsRumble;
        _lastGamepadStatuses = data.Slots;
        txtGamepadBackendTitle.Text = data.BackendReady ? "Virtual Gamepads · Ready" : "Virtual Gamepads · Elevation Required";
        UpdateGamepadControlStatus(data);
        txtGamepadBackendStatus.ToolTip = $"{data.BackendName}: {data.BackendStatus}";

        bannerGamepadElevation.Visibility = data.BackendReady ? Visibility.Collapsed : Visibility.Visible;
        txtElevationBannerMsg.Text = data.BackendStatus;
        btnSaveGamepadSlots.IsEnabled = data.BackendReady;
        cmbSlotCount.IsEnabled = data.BackendReady;

        _editableSlots = data.Slots.Select(s => s.Config).ToList();

        _suppressSettingEvents = true;
        cmbSlotCount.SelectedIndex = Math.Clamp(_editableSlots.Count, 0, 4);
        _suppressSettingEvents = false;
        RenderGamepadSlotEditors(data.Slots);
    }

    private void UpdateGamepadControlStatus(GamepadSlotsResponse data)
    {
        var backend = data.BackendReady ? "Virtual controllers remain mounted across physical-controller sleep and wake." : data.BackendStatus;
        txtGamepadBackendStatus.Text = string.Join("\n", new[] { backend }
            .Concat((data.Hosts ?? []).Select(h => $"{h.Host}: {h.Message}")));
    }

    private void CmbSlotCount_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingEvents || cmbSlotCount.SelectedIndex < 0) return;
        int desired = cmbSlotCount.SelectedIndex;
        while (_editableSlots.Count < desired)
        {
            int idx = _editableSlots.Count + 1;
            _editableSlots.Add(new GamepadSlotConfig(idx, $"EtherBus Player {idx}", VirtualGamepadProfile.Xbox360, _currentConfig.DefaultHostIp));
        }
        while (_editableSlots.Count > desired)
            _editableSlots.RemoveAt(_editableSlots.Count - 1);

        var existingByIndex = _lastGamepadStatuses.ToDictionary(s => s.Config.SlotIndex);
        var previewStatuses = _editableSlots
            .Select(c => existingByIndex.TryGetValue(c.SlotIndex, out var existing)
                ? existing with { Config = c }
                : new GamepadSlotStatus(c, GamepadSlotState.Idle, SupportsRumble: _gamepadBackendSupportsRumble))
            .ToList();
        RenderGamepadSlotEditors(previewStatuses);
    }

    private void RenderGamepadSlotEditors(IReadOnlyList<GamepadSlotStatus> statuses)
    {
        panelGamepadSlots.Children.Clear();
        _slotStatusPills.Clear();
        var bgPanel = (Brush)FindResource("BgPanel");
        var border = (Brush)FindResource("BorderSubtle");
        var fgSecondary = (Brush)FindResource("FgSecondary");
        var statusOk = (Brush)FindResource("StatusOk");
        var statusWarn = (Brush)FindResource("StatusWarn");

        // Build contextual controller picker options from discovered hosts + saved favorites
        var knownControllers = new List<(string Display, string HardwareId, string HostIp)>();
        var seenHw = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_lastSnapshot is not null)
        {
            foreach (var h in _lastSnapshot.DiscoveredHosts)
            {
                foreach (var d in h.Devices)
                {
                    if (!string.IsNullOrWhiteSpace(d.HardwareId) && seenHw.Add(d.HardwareId))
                        knownControllers.Add(($"{d.Description} ({d.HardwareId})", d.HardwareId, h.ServerIp));
                }
            }
            foreach (var f in _lastSnapshot.Favorites)
            {
                if (!string.IsNullOrWhiteSpace(f.HardwareId) && seenHw.Add(f.HardwareId))
                    knownControllers.Add(($"{f.Description} ({f.HardwareId})", f.HardwareId, f.ServerIp));
            }
        }

        for (int i = 0; i < _editableSlots.Count; i++)
        {
            int idx = i;
            var cfg = _editableSlots[idx];
            var st = statuses.FirstOrDefault(s => s.Config.SlotIndex == cfg.SlotIndex);
            var rumbleNote = _gamepadBackendSupportsRumble && st?.SupportsRumble == false
                ? "Rumble is not decoded for this profile yet (Xbox 360 profile supports rumble)"
                : null;

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(135) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameCol = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            nameCol.Children.Add(new TextBlock { Text = "Display Label", FontSize = 11, Foreground = fgSecondary, Margin = new Thickness(0, 0, 0, 4) });
            var lblBox = new Wpf.Ui.Controls.TextBox
            {
                Text = cfg.Label,
                PlaceholderText = $"EtherBus Player {cfg.SlotIndex}",
                Height = 36,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "Friendly label shown in EtherBus (and exposed as the device name on Linux / HID-aware apps; Windows XInput games see standard Xbox 360 Controller)"
            };
            lblBox.TextChanged += (_, _) => _editableSlots[idx] = _editableSlots[idx] with { Label = lblBox.Text };
            nameCol.Children.Add(lblBox);
            Grid.SetColumn(nameCol, 0);
            grid.Children.Add(nameCol);

            var hwCol = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            hwCol.Children.Add(new TextBlock { Text = "Assigned Controller", FontSize = 11, Foreground = fgSecondary, Margin = new Thickness(0, 0, 0, 4) });
            var hwCombo = new ComboBox
            {
                Height = 36,
                IsEditable = true,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "Select a discovered or favorited controller, or type a custom VID:PID (e.g. 2dc8:310b)"
            };
            hwCombo.Items.Add(new ComboBoxItem { Content = "(Unassigned)", Tag = "" });
            foreach (var kc in knownControllers)
                hwCombo.Items.Add(new ComboBoxItem { Content = kc.Display, Tag = kc.HardwareId });

            if (!string.IsNullOrWhiteSpace(cfg.BoundHardwareId))
            {
                var matchingItem = hwCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(ci =>
                    string.Equals(ci.Tag as string, cfg.BoundHardwareId, StringComparison.OrdinalIgnoreCase));
                if (matchingItem is not null)
                    hwCombo.SelectedItem = matchingItem;
                else
                    hwCombo.Text = cfg.BoundHardwareId;
            }
            else
            {
                hwCombo.SelectedIndex = 0;
            }

            void ApplyHwSelection()
            {
                string? hw = null;
                if (hwCombo.SelectedItem is ComboBoxItem sel && sel.Tag is string tag)
                {
                    hw = string.IsNullOrWhiteSpace(tag) ? null : tag;
                }
                else
                {
                    var raw = hwCombo.Text?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(raw) && raw != "(Unassigned)")
                    {
                        var m = Regex.Match(raw, @"([0-9a-fA-F]{4}:[0-9a-fA-F]{4})");
                        hw = m.Success ? m.Groups[1].Value.ToLowerInvariant() : raw;
                    }
                }
                var hostIp = knownControllers.FirstOrDefault(k => string.Equals(k.HardwareId, hw, StringComparison.OrdinalIgnoreCase)).HostIp
                    ?? _currentConfig.DefaultHostIp;
                _editableSlots[idx] = _editableSlots[idx] with { BoundHardwareId = hw, BoundHostIp = hostIp };
            }

            hwCombo.SelectionChanged += (_, _) => ApplyHwSelection();
            hwCombo.LostFocus += (_, _) => ApplyHwSelection();
            hwCol.Children.Add(hwCombo);
            Grid.SetColumn(hwCol, 1);
            grid.Children.Add(hwCol);

            var profCol = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            profCol.Children.Add(new TextBlock { Text = "Emulated Profile", FontSize = 11, Foreground = fgSecondary, Margin = new Thickness(0, 0, 0, 4) });
            var profBox = new ComboBox
            {
                Height = 36,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = rumbleNote ?? "Select the virtual controller profile to emulate"
            };
            foreach (var p in Enum.GetValues<VirtualGamepadProfile>()) profBox.Items.Add(p);
            profBox.SelectedItem = cfg.Profile;
            profBox.SelectionChanged += (_, _) =>
            {
                if (profBox.SelectedItem is VirtualGamepadProfile p)
                    _editableSlots[idx] = _editableSlots[idx] with { Profile = p };
            };
            profCol.Children.Add(profBox);
            Grid.SetColumn(profCol, 2);
            grid.Children.Add(profCol);

            var (pillText, pillFg, pillBg) = UiElementFactory.FormatSlotBadge(st, statusOk, statusWarn, fgSecondary);
            var statePill = UiElementFactory.MakePill(pillText, pillFg, pillBg);
            statePill.VerticalAlignment = VerticalAlignment.Bottom;
            statePill.Margin = new Thickness(0, 0, 0, 6);
            if (rumbleNote is not null)
                statePill.ToolTip = rumbleNote;
            if (statePill.Child is TextBlock pillLabel)
                _slotStatusPills[cfg.SlotIndex] = (statePill, pillLabel);
            Grid.SetColumn(statePill, 3);
            grid.Children.Add(statePill);

            var headerParts = new List<string> { $"Slot {cfg.SlotIndex}" };
            if (st?.ConflictReason is not null)
                headerParts.Add(st.ConflictReason);
            if (rumbleNote is not null)
                headerParts.Add(rumbleNote);

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", headerParts),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = st?.ConflictReason is not null ? statusWarn : fgSecondary,
                TextWrapping = TextWrapping.Wrap,
                ToolTip = rumbleNote,
                Margin = new Thickness(0, 0, 0, 6)
            });
            stack.Children.Add(grid);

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
    }

    private async void BtnSaveGamepadSlots_Click(object sender, RoutedEventArgs e)
    {
        var res = await _ipc.ConfigureGamepadSlotsAsync(_editableSlots);
        if (res.IsSuccess)
        {
            SetStatus($"Saved {_editableSlots.Count} persistent gamepad slot(s).");
            await RefreshGamepadSlotsAsync();
        }
        else
        {
            SetStatus($"Slot save failed: {res.ErrorMessage}");
        }
    }
}
