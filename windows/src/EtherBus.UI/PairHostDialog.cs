using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EtherBus.Core;
using Wpf.Ui.Controls;

namespace EtherBus.UI;

internal sealed class PairHostDialog : FluentWindow
{
    private readonly string _host;
    private readonly Func<string, CancellationToken, Task<Result<PairedHost>>> _submitCodeAsync;
    private readonly System.Windows.Controls.TextBlock _txtSubtitle;
    private readonly StackPanel _step1Panel;
    private readonly StackPanel _step2Panel;
    private readonly Wpf.Ui.Controls.TextBox _codeInput;
    private readonly Border _errorBanner;
    private readonly System.Windows.Controls.TextBlock _txtError;
    private readonly Wpf.Ui.Controls.Button _btnCancelStep1;
    private readonly Wpf.Ui.Controls.Button _btnContinue;
    private readonly Wpf.Ui.Controls.Button _btnBack;
    private readonly Wpf.Ui.Controls.Button _btnCancelStep2;
    private readonly Wpf.Ui.Controls.Button _btnPair;
    private CancellationTokenSource? _submitCts;
    private bool _isSubmitting;
    private bool _isClosing;

    public PairedHost? PairedResult { get; private set; }

    public PairHostDialog(
        Window owner,
        string host,
        string fingerprint,
        Func<string, CancellationToken, Task<Result<PairedHost>>> submitCodeAsync)
    {
        _host = host;
        _submitCodeAsync = submitCodeAsync;

        Owner = owner;
        Title = "Pair Host";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowBackdropType = WindowBackdropType.Mica;
        WindowCornerPreference = WindowCornerPreference.Round;
        ExtendsContentIntoTitleBar = true;

        var bgCanvas = (Brush)owner.FindResource("BgCanvas");
        var bgPanel = (Brush)owner.FindResource("BgPanel");
        var bgRow = (Brush)owner.FindResource("BgRow");
        var borderSubtle = (Brush)owner.FindResource("BorderSubtle");
        var fgPrimary = (Brush)owner.FindResource("FgPrimary");
        var fgSecondary = (Brush)owner.FindResource("FgSecondary");
        var statusOk = (Brush)owner.FindResource("StatusOk");
        var statusInfo = (Brush)owner.FindResource("StatusInfo");
        var statusErr = (Brush)owner.FindResource("StatusErr");

        Background = bgCanvas;
        Foreground = fgPrimary;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleBar = new TitleBar
        {
            ShowMaximize = false,
            ShowMinimize = false,
            ShowClose = true,
            Padding = new Thickness(0)
        };
        Grid.SetRow(titleBar, 0);
        root.Children.Add(titleBar);

        var body = new StackPanel { Margin = new Thickness(24, 4, 24, 24) };

        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
        header.Children.Add(new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x26, 0x3B)),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new SymbolIcon(SymbolRegular.ShieldKeyhole24)
            {
                FontSize = 20,
                Foreground = statusInfo,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        });

        var headerText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        headerText.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "Pair Host",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = fgPrimary
        });
        _txtSubtitle = new System.Windows.Controls.TextBlock
        {
            FontSize = 12.5,
            Foreground = fgSecondary,
            Margin = new Thickness(0, 2, 0, 0)
        };
        headerText.Children.Add(_txtSubtitle);
        header.Children.Add(headerText);
        body.Children.Add(header);

        // Step 1: Verify Host Identity
        _step1Panel = new StackPanel();
        _step1Panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "On the host, open Settings > Pair a PC (Android TV) or run 'sudo etherbus-cli pair' (Linux). Compare the entire fingerprint below with the host before continuing.",
            FontSize = 12.5,
            Foreground = fgSecondary,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Margin = new Thickness(0, 0, 0, 14)
        });

        var fpStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var rows = PairingDisplay.FormatFingerprintRows(fingerprint);
        for (int i = 0; i < rows.Count; i++)
        {
            fpStack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = rows[i],
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = fgPrimary,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = i == 0 ? new Thickness(0) : new Thickness(0, 6, 0, 0)
            });
        }

        _step1Panel.Children.Add(new Border
        {
            Background = bgRow,
            BorderBrush = borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 16, 16, 16),
            Margin = new Thickness(0, 0, 0, 18),
            Child = fpStack
        });

        var step1Buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _btnCancelStep1 = new Wpf.Ui.Controls.Button
        {
            Content = "Cancel",
            Appearance = ControlAppearance.Secondary,
            Height = 34,
            MinWidth = 88,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _btnCancelStep1.Click += (_, _) => DialogResult = false;
        step1Buttons.Children.Add(_btnCancelStep1);

        _btnContinue = new Wpf.Ui.Controls.Button
        {
            Content = "Fingerprints Match, Continue",
            Appearance = ControlAppearance.Primary,
            Height = 34
        };
        _btnContinue.Click += (_, _) => ShowStep2();
        step1Buttons.Children.Add(_btnContinue);
        _step1Panel.Children.Add(step1Buttons);

        // Step 2: Enter Pairing Code
        _step2Panel = new StackPanel { Visibility = Visibility.Collapsed };

        var verifiedPill = UiElementFactory.MakePill(
            $"Identity {PairingDisplay.ShortFingerprint(fingerprint)}",
            statusOk,
            "#142B22");
        verifiedPill.HorizontalAlignment = HorizontalAlignment.Left;
        verifiedPill.Margin = new Thickness(0, 0, 0, 12);
        verifiedPill.ToolTip = string.Join("\n", rows);
        _step2Panel.Children.Add(verifiedPill);

        var codeCard = new Border
        {
            Background = bgPanel,
            BorderBrush = borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 14, 16, 16),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var codeCardStack = new StackPanel();
        codeCardStack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "Enter the six-digit pairing code shown on the host:",
            FontSize = 12.5,
            Foreground = fgSecondary,
            Margin = new Thickness(0, 0, 0, 10)
        });

        _codeInput = new Wpf.Ui.Controls.TextBox
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 24,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            MaxLength = 7,
            PlaceholderText = "123 456",
            ClearButtonEnabled = false,
            Height = 52
        };
        System.Windows.Automation.AutomationProperties.SetName(_codeInput, "Pairing code");
        bool formattingCode = false;
        _codeInput.TextChanged += (_, _) =>
        {
            HideError();
            if (formattingCode)
            {
                return;
            }

            string current = _codeInput.Text ?? string.Empty;
            int caret = Math.Clamp(_codeInput.CaretIndex, 0, current.Length);
            int digitsBeforeCaret = 0;
            for (int i = 0; i < caret; i++)
            {
                if (char.IsAsciiDigit(current[i]))
                {
                    digitsBeforeCaret++;
                }
            }

            string formatted = PairingDisplay.FormatPartialPairingCode(current);
            if (!string.Equals(current, formatted, StringComparison.Ordinal))
            {
                formattingCode = true;
                try
                {
                    _codeInput.Text = formatted;
                    int mappedCaret = Math.Min(digitsBeforeCaret, 6);
                    if (mappedCaret > 3)
                    {
                        mappedCaret++;
                    }

                    _codeInput.CaretIndex = Math.Min(mappedCaret, formatted.Length);
                }
                finally
                {
                    formattingCode = false;
                }
            }
        };
        codeCardStack.Children.Add(_codeInput);
        codeCard.Child = codeCardStack;
        _step2Panel.Children.Add(codeCard);

        _txtError = new System.Windows.Controls.TextBlock
        {
            FontSize = 12,
            Foreground = statusErr,
            TextWrapping = TextWrapping.Wrap
        };
        _errorBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x14, 0x18)),
            BorderBrush = statusErr,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 14),
            Visibility = Visibility.Collapsed,
            Child = _txtError
        };
        _step2Panel.Children.Add(_errorBanner);

        var step2Buttons = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        step2Buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        step2Buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _btnBack = new Wpf.Ui.Controls.Button
        {
            Content = "Back",
            Appearance = ControlAppearance.Secondary,
            Height = 34,
            MinWidth = 80
        };
        _btnBack.Click += (_, _) => ShowStep1();
        Grid.SetColumn(_btnBack, 0);
        step2Buttons.Children.Add(_btnBack);

        var step2RightButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _btnCancelStep2 = new Wpf.Ui.Controls.Button
        {
            Content = "Cancel",
            Appearance = ControlAppearance.Secondary,
            Height = 34,
            MinWidth = 88,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _btnCancelStep2.Click += (_, _) => DialogResult = false;
        step2RightButtons.Children.Add(_btnCancelStep2);

        _btnPair = new Wpf.Ui.Controls.Button
        {
            Content = "Pair Host",
            Appearance = ControlAppearance.Primary,
            Height = 34,
            MinWidth = 104
        };
        _btnPair.Click += async (_, _) => await SubmitCodeAsync();
        step2RightButtons.Children.Add(_btnPair);

        Grid.SetColumn(step2RightButtons, 1);
        step2Buttons.Children.Add(step2RightButtons);
        _step2Panel.Children.Add(step2Buttons);

        body.Children.Add(_step1Panel);
        body.Children.Add(_step2Panel);

        Grid.SetRow(body, 1);
        root.Children.Add(body);
        Content = root;

        Closing += (_, e) =>
        {
            if (_isSubmitting)
            {
                e.Cancel = true;
                return;
            }
            _isClosing = true;
            _submitCts?.Cancel();
        };
        Closed += (_, _) =>
        {
            _submitCts?.Dispose();
            _submitCts = null;
        };

        ShowStep1();
    }

    private void ShowStep1()
    {
        if (_isSubmitting)
        {
            return;
        }

        HideError();
        _txtSubtitle.Text = $"Step 1 of 2 · Confirm host identity for {_host}";
        _step1Panel.Visibility = Visibility.Visible;
        _step2Panel.Visibility = Visibility.Collapsed;
        _btnContinue.IsDefault = true;
        _btnCancelStep1.IsCancel = true;
        _btnPair.IsDefault = false;
        _btnCancelStep2.IsCancel = false;
    }

    private void ShowStep2()
    {
        if (_isSubmitting)
        {
            return;
        }

        HideError();
        _txtSubtitle.Text = $"Step 2 of 2 · Enter the six-digit code for {_host}";
        _step1Panel.Visibility = Visibility.Collapsed;
        _step2Panel.Visibility = Visibility.Visible;
        _btnContinue.IsDefault = false;
        _btnCancelStep1.IsCancel = false;
        _btnPair.IsDefault = true;
        _btnCancelStep2.IsCancel = true;
        _codeInput.Focus();
    }

    private void ShowError(string message)
    {
        _txtError.Text = message;
        _errorBanner.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        if (_errorBanner.Visibility == Visibility.Visible)
        {
            _errorBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void SetSubmitting(bool submitting)
    {
        _isSubmitting = submitting;
        _codeInput.IsEnabled = !submitting;
        _btnBack.IsEnabled = !submitting;
        _btnCancelStep2.IsEnabled = !submitting;
        _btnPair.IsEnabled = !submitting;
        _btnPair.Content = submitting ? "Pairing..." : "Pair Host";
    }

    private async Task SubmitCodeAsync()
    {
        if (_isSubmitting || _isClosing)
        {
            return;
        }

        var normalized = PairingDisplay.NormalizePairingCode(_codeInput.Text);
        if (!normalized.IsSuccess)
        {
            ShowError(normalized.ErrorMessage);
            _codeInput.Focus();
            _codeInput.SelectAll();
            return;
        }

        HideError();
        SetSubmitting(true);

        _submitCts?.Dispose();
        var cts = new CancellationTokenSource();
        _submitCts = cts;

        try
        {
            var result = await _submitCodeAsync(normalized.Value!, cts.Token);
            if (_isClosing)
            {
                return;
            }

            if (result.IsSuccess)
            {
                PairedResult = result.Value;
                _isSubmitting = false;
                DialogResult = true;
                return;
            }

            SetSubmitting(false);
            ShowError(string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "Pairing failed. Check the code on the host and try again."
                : result.ErrorMessage);
            _codeInput.Focus();
            _codeInput.SelectAll();
        }
        catch (OperationCanceledException) when (_isClosing)
        {
            // Window closed while pairing was in flight.
        }
        catch (Exception ex)
        {
            if (_isClosing)
            {
                return;
            }

            SetSubmitting(false);
            ShowError(ex.Message);
            _codeInput.Focus();
            _codeInput.SelectAll();
        }
    }
}
