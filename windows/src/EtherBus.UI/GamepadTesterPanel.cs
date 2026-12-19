using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using EtherBus.Core;
using Wpf.Ui.Controls;

namespace EtherBus.UI;

/// <summary>
/// Inline Fluent live gamepad input visualizer and bounded rumble test bench.
/// Updates existing WPF primitives in-place on 30 Hz polls (zero visual tree churn).
/// </summary>
internal sealed class GamepadTesterPanel : Border
{
    private const double StickDiameter = 76;
    private const double StickDotDiameter = 12;
    private const double StickMaxTravel = (StickDiameter - StickDotDiameter) / 2.0 - 3.0;

    private static readonly SolidColorBrush BgSurface = Freeze(Color.FromRgb(0x16, 0x1A, 0x22));
    private static readonly SolidColorBrush BgWell = Freeze(Color.FromRgb(0x10, 0x13, 0x19));
    private static readonly SolidColorBrush StrokeSubtle = Freeze(Color.FromRgb(0x2B, 0x33, 0x42));
    private static readonly SolidColorBrush StrokeCrosshair = Freeze(Color.FromRgb(0x22, 0x29, 0x36));
    private static readonly SolidColorBrush AccentActive = Freeze(Color.FromRgb(0x3B, 0x82, 0xF6));
    private static readonly SolidColorBrush AccentOk = Freeze(Color.FromRgb(0x10, 0xB9, 0x81));
    private static readonly SolidColorBrush AccentWarn = Freeze(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush BtnIdleBg = Freeze(Color.FromRgb(0x1E, 0x24, 0x30));
    private static readonly SolidColorBrush FgPrimary = Freeze(Color.FromRgb(0xF3, 0xF4, 0xF6));
    private static readonly SolidColorBrush FgMuted = Freeze(Color.FromRgb(0x9C, 0xA3, 0xAF));

    private readonly Ellipse _leftDot;
    private readonly Ellipse _rightDot;
    private readonly Ellipse _leftRing;
    private readonly Ellipse _rightRing;
    private readonly System.Windows.Controls.TextBlock _leftCoord;
    private readonly System.Windows.Controls.TextBlock _rightCoord;
    private readonly ProgressBar _ltBar;
    private readonly ProgressBar _rtBar;
    private readonly System.Windows.Controls.TextBlock _ltLbl;
    private readonly System.Windows.Controls.TextBlock _rtLbl;
    private readonly System.Windows.Controls.TextBlock _ltVal;
    private readonly System.Windows.Controls.TextBlock _rtVal;
    private readonly Dictionary<uint, (Border Pill, System.Windows.Controls.TextBlock? Text, Path? Vector)> _buttons = new();
    private readonly System.Windows.Controls.TextBlock _txtTelemetry;
    private readonly Grid _vizGrid;
    private readonly StackPanel _leftStick;
    private readonly StackPanel _centerStack;
    private readonly Grid _diamond;
    private readonly StackPanel _rightStick;
    private bool? _isCompactLayout;
    private readonly Wpf.Ui.Controls.Button _btnRumbleLeft;
    private readonly Wpf.Ui.Controls.Button _btnRumbleRight;
    private readonly Wpf.Ui.Controls.Button _btnRumbleBoth;

    private const double CompactBreakpointWidth = 600;

    private static readonly Geometry PsTriangleGeo = FreezeGeo("M 5,1.1 L 9.1,8.5 L 0.9,8.5 Z");
    private static readonly Geometry PsSquareGeo = FreezeGeo("M 1.4,1.4 L 8.6,1.4 L 8.6,8.6 L 1.4,8.6 Z");
    private static readonly Geometry PsCircleGeo = FreezeGeo("M 5,1.1 A 3.9,3.9 0 1 1 4.999,1.1 Z");
    private static readonly Geometry PsCrossGeo = FreezeGeo("M 1.6,1.6 L 8.4,8.4 M 8.4,1.6 L 1.6,8.4");
    private static readonly Geometry DpadUpGeo = FreezeGeo("M 5,1.5 L 8.8,8.0 L 1.2,8.0 Z");
    private static readonly Geometry DpadDownGeo = FreezeGeo("M 1.2,2.0 L 8.8,2.0 L 5,8.5 Z");
    private static readonly Geometry DpadLeftGeo = FreezeGeo("M 8.0,1.2 L 8.0,8.8 L 1.5,5.0 Z");
    private static readonly Geometry DpadRightGeo = FreezeGeo("M 2.0,1.2 L 8.5,5.0 L 2.0,8.8 Z");

    public GamepadTesterPanel(int slotIndex, VirtualGamepadProfile initialProfile, Func<int, byte, byte, Task> onTriggerRumble)
    {
        Background = BgSurface;
        BorderBrush = StrokeSubtle;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(12, 10, 12, 10);
        Margin = new Thickness(0, 10, 0, 0);

        var root = new StackPanel();

        // Top telemetry status strip
        var topRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lblTitle = new System.Windows.Controls.TextBlock
        {
            Text = "LIVE INPUT TESTER",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FgMuted,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(lblTitle, 0);
        topRow.Children.Add(lblTitle);

        _txtTelemetry = new System.Windows.Controls.TextBlock
        {
            Text = "Waiting for input…",
            FontSize = 11.5,
            Foreground = FgMuted,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_txtTelemetry, 1);
        topRow.Children.Add(_txtTelemetry);
        root.Children.Add(topRow);

        // Adaptive container-width visualizer:
        // >= 580 px -> single proportional row [L-Stick | Triggers & Buttons | Face Diamond | R-Stick]
        // <  580 px -> compact 2-row layout ([L-Stick | Face Diamond | R-Stick] over [Triggers & Buttons])
        // HorizontalAlignment.Stretch + MaxWidth=820 centers cleanly on wide monitors and never overflows when narrow.
        _vizGrid = new Grid
        {
            Margin = new Thickness(0, 2, 0, 10),
            MaxWidth = 820,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        _leftStick = BuildStickVisualizer("L-Stick", out _leftRing, out _leftDot, out _leftCoord);

        // Center column: triggers + shoulder/system buttons + D-pad
        _centerStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        // Triggers (LT / RT)
        var trigGrid = new Grid { Margin = new Thickness(0, 0, 0, 8), MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Stretch };
        trigGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        trigGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        trigGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var ltPanel = BuildTriggerBar("LT", out _ltLbl, out _ltBar, out _ltVal);
        Grid.SetColumn(ltPanel, 0);
        trigGrid.Children.Add(ltPanel);

        var rtPanel = BuildTriggerBar("RT", out _rtLbl, out _rtBar, out _rtVal);
        Grid.SetColumn(rtPanel, 2);
        trigGrid.Children.Add(rtPanel);
        _centerStack.Children.Add(trigGrid);

        // Shoulder & system buttons
        var sysRow = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
        AddButtonPill(sysRow, 0x0010, "LB", 38);
        AddButtonPill(sysRow, 0x0040, "Back", 46);
        AddButtonPill(sysRow, 0x0100, "Guide", 50);
        AddButtonPill(sysRow, 0x0080, "Start", 46);
        AddButtonPill(sysRow, 0x0020, "RB", 38);
        _centerStack.Children.Add(sysRow);

        // D-Pad + Stick click indicators (crisp vector triangles for D-pad directions)
        var dpadRow = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        AddButtonPill(dpadRow, 0x0200, "LS", 32);
        AddVectorPill(dpadRow, 0x1000, DpadUpGeo, filled: true, 28);
        AddVectorPill(dpadRow, 0x2000, DpadDownGeo, filled: true, 28);
        AddVectorPill(dpadRow, 0x4000, DpadLeftGeo, filled: true, 28);
        AddVectorPill(dpadRow, 0x8000, DpadRightGeo, filled: true, 28);
        AddButtonPill(dpadRow, 0x0400, "RS", 32);
        _centerStack.Children.Add(dpadRow);

        // Face button diamond (Y top, X left, B right, A bottom)
        _diamond = BuildFaceDiamond();
        _diamond.HorizontalAlignment = HorizontalAlignment.Center;

        _rightStick = BuildStickVisualizer("R-Stick", out _rightRing, out _rightDot, out _rightCoord);

        _vizGrid.Children.Add(_leftStick);
        _vizGrid.Children.Add(_centerStack);
        _vizGrid.Children.Add(_diamond);
        _vizGrid.Children.Add(_rightStick);
        ApplyResponsiveLayout(compact: false);

        SizeChanged += (_, e) =>
        {
            double innerWidth = e.NewSize.Width - Padding.Left - Padding.Right - BorderThickness.Left - BorderThickness.Right;
            ApplyResponsiveLayout(compact: innerWidth < CompactBreakpointWidth);
        };

        root.Children.Add(_vizGrid);

        // Bottom Rumble Bench row (WrapPanel so narrow windows never clip controls)
        var rumbleRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        rumbleRow.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "Rumble Test (400 ms):",
            FontSize = 11.5,
            Foreground = FgMuted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 4, 8, 0)
        });

        _btnRumbleLeft = MakeRumbleButton("Left (Heavy)", "Pulse large low-frequency motor for 400 ms", () => onTriggerRumble(slotIndex, 220, 0));
        _btnRumbleRight = MakeRumbleButton("Right (Light)", "Pulse small high-frequency motor for 400 ms", () => onTriggerRumble(slotIndex, 0, 220));
        _btnRumbleBoth = MakeRumbleButton("Dual Pulse", "Pulse both rumble motors for 400 ms", () => onTriggerRumble(slotIndex, 200, 200));

        rumbleRow.Children.Add(_btnRumbleLeft);
        rumbleRow.Children.Add(_btnRumbleRight);
        rumbleRow.Children.Add(_btnRumbleBoth);
        root.Children.Add(rumbleRow);

        ApplyProfileGlyphs(initialProfile);
        Child = root;
    }

    private void ApplyResponsiveLayout(bool compact)
    {
        if (_isCompactLayout == compact)
        {
            return;
        }

        _isCompactLayout = compact;
        _vizGrid.RowDefinitions.Clear();
        _vizGrid.ColumnDefinitions.Clear();

        if (compact)
        {
            _vizGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _vizGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _vizGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _vizGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _vizGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Grid.SetRow(_leftStick, 0);
            Grid.SetColumn(_leftStick, 0);
            Grid.SetColumnSpan(_leftStick, 1);

            Grid.SetRow(_diamond, 0);
            Grid.SetColumn(_diamond, 1);
            Grid.SetColumnSpan(_diamond, 1);

            Grid.SetRow(_rightStick, 0);
            Grid.SetColumn(_rightStick, 2);
            Grid.SetColumnSpan(_rightStick, 1);

            Grid.SetRow(_centerStack, 1);
            Grid.SetColumn(_centerStack, 0);
            Grid.SetColumnSpan(_centerStack, 3);
            _centerStack.Margin = new Thickness(0, 12, 0, 0);
            _centerStack.MaxWidth = 340;
            _centerStack.HorizontalAlignment = HorizontalAlignment.Stretch;
            return;
        }

        _vizGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _vizGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        _vizGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.6, GridUnitType.Star), MinWidth = 264 });
        _vizGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        _vizGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        Grid.SetRow(_leftStick, 0);
        Grid.SetColumn(_leftStick, 0);
        Grid.SetColumnSpan(_leftStick, 1);

        Grid.SetRow(_centerStack, 0);
        Grid.SetColumn(_centerStack, 1);
        Grid.SetColumnSpan(_centerStack, 1);
        _centerStack.Margin = new Thickness(12, 0, 12, 0);
        _centerStack.MaxWidth = 360;
        _centerStack.HorizontalAlignment = HorizontalAlignment.Stretch;

        Grid.SetRow(_diamond, 0);
        Grid.SetColumn(_diamond, 2);
        Grid.SetColumnSpan(_diamond, 1);

        Grid.SetRow(_rightStick, 0);
        Grid.SetColumn(_rightStick, 3);
        Grid.SetColumnSpan(_rightStick, 1);
    }

    public void ApplyProfileGlyphs(VirtualGamepadProfile profile)
    {
        if (profile == VirtualGamepadProfile.DualSense)
        {
            SetButtonVector(0x0008, PsTriangleGeo);
            SetButtonVector(0x0004, PsSquareGeo);
            SetButtonVector(0x0002, PsCircleGeo);
            SetButtonVector(0x0001, PsCrossGeo);
            SetButtonLabel(0x0010, "L1");
            SetButtonLabel(0x0020, "R1");
            SetButtonLabel(0x0040, "Create");
            SetButtonLabel(0x0100, "PS");
            SetButtonLabel(0x0080, "Options");
            _ltLbl.Text = "L2";
            _rtLbl.Text = "R2";
            return;
        }

        var (north, west, east, south, lb, rb, lt, rt, back, guide, start) = profile switch
        {
            VirtualGamepadProfile.SwitchPro => ("X", "Y", "A", "B", "L", "R", "ZL", "ZR", "-", "Home", "+"),
            _ => ("Y", "X", "B", "A", "LB", "RB", "LT", "RT", "Back", "Guide", "Start")
        };

        SetButtonLabel(0x0008, north);
        SetButtonLabel(0x0004, west);
        SetButtonLabel(0x0002, east);
        SetButtonLabel(0x0001, south);
        SetButtonLabel(0x0010, lb);
        SetButtonLabel(0x0020, rb);
        SetButtonLabel(0x0040, back);
        SetButtonLabel(0x0100, guide);
        SetButtonLabel(0x0080, start);
        _ltLbl.Text = lt;
        _rtLbl.Text = rt;
    }

    private void SetButtonLabel(uint mask, string label)
    {
        if (!_buttons.TryGetValue(mask, out var entry))
        {
            return;
        }

        var txt = entry.Text ?? new System.Windows.Controls.TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FgMuted,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        txt.Text = label;
        entry.Pill.Child = txt;
        _buttons[mask] = (entry.Pill, txt, null);
    }

    private void SetButtonVector(uint mask, Geometry geometry)
    {
        if (!_buttons.TryGetValue(mask, out var entry))
        {
            return;
        }

        var path = new Path
        {
            Data = geometry,
            Width = 10,
            Height = 10,
            Stretch = Stretch.None,
            Stroke = FgMuted,
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        entry.Pill.Child = path;
        _buttons[mask] = (entry.Pill, null, path);
    }

    public void Update(GamepadSlotLiveSnapshot? snapshot, DateTimeOffset nowUtc)
    {
        if (snapshot is null)
        {
            ApplyState(GamepadInputState.Neutral);
            _txtTelemetry.Text = "Slot not mounted";
            _txtTelemetry.Foreground = FgMuted;
            SetRumbleEnabled(false, "Slot must be mounted and streaming to test rumble.");
            return;
        }

        bool isActive = snapshot.State == GamepadSlotState.Active;
        bool isStale = isActive && snapshot.LastPacketUtc is { } last && (nowUtc - last).TotalMilliseconds > 500;
        var displayState = isActive && !isStale ? snapshot.StateSnapshot : GamepadInputState.Neutral;
        ApplyState(displayState);

        if (!isActive)
        {
            _txtTelemetry.Text = snapshot.State.ToString();
            _txtTelemetry.Foreground = snapshot.State == GamepadSlotState.Disconnected ? AccentWarn : FgMuted;
        }
        else if (isStale)
        {
            _txtTelemetry.Text = $"Stale (>500 ms) · Drops: {snapshot.DroppedFrames}";
            _txtTelemetry.Foreground = AccentWarn;
        }
        else
        {
            _txtTelemetry.Text = $"{snapshot.PacketsPerSecond:0.#} Hz · Drops: {snapshot.DroppedFrames}";
            _txtTelemetry.Foreground = snapshot.DroppedFrames > 0 ? AccentWarn : AccentOk;
        }

        bool canRumble = snapshot.SupportsRumble && snapshot.HasActiveSender && isActive;
        string rumbleTip = canRumble
            ? "Send a 400 ms rumble test pulse to the active controller."
            : !snapshot.SupportsRumble
                ? "The selected profile or backend does not support rumble."
                : "Wake and stream from this controller before testing rumble.";
        SetRumbleEnabled(canRumble, rumbleTip);
    }

    public void UpdateOffline(string? reason = null)
    {
        ApplyState(GamepadInputState.Neutral);
        _txtTelemetry.Text = string.IsNullOrWhiteSpace(reason) ? "Service unavailable" : $"Offline · {reason}";
        _txtTelemetry.Foreground = AccentWarn;
        SetRumbleEnabled(false, "Background service unavailable.");
    }

    private void ApplyState(GamepadInputState state)
    {
        UpdateStick(_leftDot, _leftRing, _leftCoord, state.LeftStickX, state.LeftStickY, (state.Buttons & 0x0200u) != 0);
        UpdateStick(_rightDot, _rightRing, _rightCoord, state.RightStickX, state.RightStickY, (state.Buttons & 0x0400u) != 0);

        _ltBar.Value = state.LeftTrigger;
        _ltVal.Text = state.LeftTrigger.ToString();
        _rtBar.Value = state.RightTrigger;
        _rtVal.Text = state.RightTrigger.ToString();

        foreach (var (mask, (pill, txt, vec)) in _buttons)
        {
            bool pressed = (state.Buttons & mask) != 0;
            pill.Background = pressed ? AccentActive : BtnIdleBg;
            pill.BorderBrush = pressed ? AccentActive : StrokeSubtle;
            var fg = pressed ? FgPrimary : FgMuted;
            if (txt is not null)
            {
                txt.Foreground = fg;
            }
            if (vec is not null)
            {
                if (vec.Fill is not null)
                {
                    vec.Fill = fg;
                }
                if (vec.Stroke is not null)
                {
                    vec.Stroke = fg;
                }
            }
        }
    }

    private static void UpdateStick(
        Ellipse dot,
        Ellipse ring,
        System.Windows.Controls.TextBlock coord,
        short x,
        short y,
        bool clicked)
    {
        double nx = Math.Clamp(x / 32767.0, -1.0, 1.0);
        double ny = Math.Clamp(y / 32767.0, -1.0, 1.0);
        double mag = double.Hypot(nx, ny);
        double vx = mag > 1.0 ? nx / mag : nx;
        double vy = mag > 1.0 ? ny / mag : ny;
        double center = (StickDiameter - StickDotDiameter) / 2.0;
        Canvas.SetLeft(dot, center + vx * StickMaxTravel);
        // XInput Y is positive-up, WPF Canvas Y is positive-down.
        Canvas.SetTop(dot, center - vy * StickMaxTravel);
        dot.Fill = clicked ? AccentOk : (Math.Abs(nx) > 0.08 || Math.Abs(ny) > 0.08 ? AccentActive : FgMuted);
        ring.Stroke = clicked ? AccentOk : StrokeSubtle;
        coord.Text = $"{nx:+0.00;-0.00;0.00}, {ny:+0.00;-0.00;0.00}";
    }

    private void SetRumbleEnabled(bool enabled, string tooltip)
    {
        _btnRumbleLeft.IsEnabled = enabled;
        _btnRumbleRight.IsEnabled = enabled;
        _btnRumbleBoth.IsEnabled = enabled;
        _btnRumbleLeft.ToolTip = tooltip;
        _btnRumbleRight.ToolTip = tooltip;
        _btnRumbleBoth.ToolTip = tooltip;
    }

    private static StackPanel BuildStickVisualizer(
        string title,
        out Ellipse ring,
        out Ellipse dot,
        out System.Windows.Controls.TextBlock coord)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = title,
            FontSize = 10.5,
            Foreground = FgMuted,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4)
        });

        var canvas = new Canvas { Width = StickDiameter, Height = StickDiameter };
        ring = new Ellipse
        {
            Width = StickDiameter,
            Height = StickDiameter,
            Fill = BgWell,
            Stroke = StrokeSubtle,
            StrokeThickness = 1.5
        };
        canvas.Children.Add(ring);

        double mid = StickDiameter / 2.0;
        canvas.Children.Add(new Line { X1 = mid, Y1 = 4, X2 = mid, Y2 = StickDiameter - 4, Stroke = StrokeCrosshair, StrokeThickness = 1 });
        canvas.Children.Add(new Line { X1 = 4, Y1 = mid, X2 = StickDiameter - 4, Y2 = mid, Stroke = StrokeCrosshair, StrokeThickness = 1 });

        dot = new Ellipse { Width = StickDotDiameter, Height = StickDotDiameter, Fill = FgMuted };
        Canvas.SetLeft(dot, (StickDiameter - StickDotDiameter) / 2.0);
        Canvas.SetTop(dot, (StickDiameter - StickDotDiameter) / 2.0);
        canvas.Children.Add(dot);

        stack.Children.Add(canvas);

        coord = new System.Windows.Controls.TextBlock
        {
            Text = "0.00, 0.00",
            FontSize = 10,
            FontFamily = new FontFamily("Consolas"),
            Foreground = FgMuted,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0)
        };
        stack.Children.Add(coord);
        return stack;
    }

    private static StackPanel BuildTriggerBar(string label, out System.Windows.Controls.TextBlock lbl, out ProgressBar bar, out System.Windows.Controls.TextBlock val)
    {
        var stack = new StackPanel();
        var hdr = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        lbl = new System.Windows.Controls.TextBlock { Text = label, FontSize = 10.5, Foreground = FgMuted };
        hdr.Children.Add(lbl);
        val = new System.Windows.Controls.TextBlock { Text = "0", FontSize = 10.5, FontFamily = new FontFamily("Consolas"), Foreground = FgMuted };
        Grid.SetColumn(val, 1);
        hdr.Children.Add(val);
        stack.Children.Add(hdr);

        bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 255,
            Value = 0,
            Height = 7,
            Foreground = AccentActive,
            Background = BgWell
        };
        stack.Children.Add(bar);
        return stack;
    }

    private Grid BuildFaceDiamond()
    {
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < 3; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        }

        PlaceFaceButton(grid, 0, 1, 0x0008, "Y");
        PlaceFaceButton(grid, 1, 0, 0x0004, "X");
        PlaceFaceButton(grid, 1, 2, 0x0002, "B");
        PlaceFaceButton(grid, 2, 1, 0x0001, "A");
        return grid;
    }

    private void PlaceFaceButton(Grid grid, int row, int col, uint mask, string label)
    {
        var (pill, txt) = CreatePill(label, 24, 24, cornerRadius: 12);
        Grid.SetRow(pill, row);
        Grid.SetColumn(pill, col);
        grid.Children.Add(pill);
        _buttons[mask] = (pill, txt, null);
    }

    private void AddButtonPill(Panel host, uint mask, string label, double width)
    {
        var (pill, txt) = CreatePill(label, width, 24, cornerRadius: 5);
        pill.Margin = new Thickness(2, 0, 2, 0);
        host.Children.Add(pill);
        _buttons[mask] = (pill, txt, null);
    }

    private void AddVectorPill(Panel host, uint mask, Geometry geometry, bool filled, double width)
    {
        var path = new Path
        {
            Data = geometry,
            Width = 10,
            Height = 10,
            Stretch = Stretch.None,
            Fill = filled ? FgMuted : null,
            Stroke = filled ? null : FgMuted,
            StrokeThickness = filled ? 0 : 1.6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var pill = new Border
        {
            Width = width,
            Height = 24,
            CornerRadius = new CornerRadius(5),
            Background = BtnIdleBg,
            BorderBrush = StrokeSubtle,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(2, 0, 2, 0),
            Child = path
        };
        host.Children.Add(pill);
        _buttons[mask] = (pill, null, path);
    }

    private static Geometry FreezeGeo(string pathData)
    {
        var g = Geometry.Parse(pathData);
        g.Freeze();
        return g;
    }

    private static (Border Pill, System.Windows.Controls.TextBlock Text) CreatePill(string label, double width, double height, double cornerRadius)
    {
        var txt = new System.Windows.Controls.TextBlock
        {
            Text = label,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FgMuted,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var pill = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(cornerRadius),
            Background = BtnIdleBg,
            BorderBrush = StrokeSubtle,
            BorderThickness = new Thickness(1),
            Child = txt
        };
        return (pill, txt);
    }

    private static Wpf.Ui.Controls.Button MakeRumbleButton(string text, string tooltip, Func<Task> onClick)
    {
        var btn = new Wpf.Ui.Controls.Button
        {
            Content = text,
            Appearance = ControlAppearance.Secondary,
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 4, 6, 0),
            FontSize = 11.5,
            ToolTip = tooltip,
            IsEnabled = false
        };
        btn.Click += async (_, _) => await onClick();
        return btn;
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
