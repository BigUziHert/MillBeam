using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public partial class MainWindow
{
    private enum PinTint { Fault, Probe, Input }

    /// <summary>One chip per GRBL Pn letter, in GRBL's XYZPDHRS order, with its operator texts precomputed.</summary>
    private sealed record InputPinChip(char Letter, PinTint Tint, string Active, string Inactive, string Unknown);

    private static readonly InputPinChip[] InputPinChips =
    {
        PinChip('X', PinTint.Fault, "X limit switch", "TRIGGERED", "not triggered"),
        PinChip('Y', PinTint.Fault, "Y limit switch", "TRIGGERED", "not triggered"),
        PinChip('Z', PinTint.Fault, "Z limit switch", "TRIGGERED", "not triggered"),
        PinChip('P', PinTint.Probe, "Probe input", "TRIGGERED", "not triggered",
            " Touch the plate to the bit to test the probe wiring."),
        PinChip('D', PinTint.Fault, "Safety door", "OPEN", "closed"),
        PinChip('H', PinTint.Input, "Feed hold input", "PRESSED", "not pressed"),
        PinChip('R', PinTint.Input, "Soft reset input", "PRESSED", "not pressed"),
        PinChip('S', PinTint.Input, "Cycle start input", "PRESSED", "not pressed"),
    };

    private static InputPinChip PinChip(char letter, PinTint tint, string input, string active, string inactive, string note = "") =>
        new(letter, tint, $"{input}: {active}.{note}", $"{input}: {inactive}.{note}", $"{input}: unknown (no fresh status report).{note}");

    private Border[]? _pinChipBorders;
    private Button[]? _overrideButtons;
    private Border[] PinChipBorders => _pinChipBorders ??= new[] { PinX, PinY, PinZ, PinP, PinD, PinH, PinR, PinS };
    private Button[] OverrideButtons => _overrideButtons ??= new[]
    {
        FeedOverrideMinus10, FeedOverrideMinus1, FeedOverridePlus1, FeedOverridePlus10, FeedOverrideReset,
        RapidOverride25, RapidOverride50, RapidOverride100,
        SpindleOverrideMinus10, SpindleOverrideMinus1, SpindleOverridePlus1, SpindleOverridePlus10, SpindleOverrideReset
    };

    private async void Override_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse(tag, ignoreCase: false, out GrblOverride command) && Enum.IsDefined(command))
            await ApplyOverrideAsync(command);
        else ShowError(new InvalidOperationException("Unknown override control; nothing was sent."));
    }

    /// <summary>
    /// Sends one real-time override byte. Deliberately bypasses <see cref="RunUiAsync"/>: a running
    /// job keeps the UI busy, and an override must reach GRBL while it is moving. Core interleaves
    /// the byte between whole job lines. Each click sends exactly one byte and nothing is retried,
    /// so a failed click can never be applied twice.
    /// </summary>
    internal async Task ApplyOverrideAsync(GrblOverride command)
    {
        if (_closing) return;
        try { await Controller.SendOverrideAsync(command); }
        catch (Exception ex) { ShowError(ex); }
    }

    /// <summary>
    /// Updates the live strip from the snapshot. Only texts, colours and enabled states change;
    /// every element has a fixed size, so values arriving with each status report never move
    /// the viewer or any other control.
    /// </summary>
    private void RenderLiveStatus(ControllerSnapshot? s)
    {
        bool connected = s?.Connected == true;
        bool laser = connected && s!.Mode == "Laser";
        LiveSpindleLabel.Text = laser ? "Power" : "Spindle";
        LiveFeedText.Text = connected && s!.LiveFeedRate is double feed && double.IsFinite(feed)
            ? _displayInches
                ? (feed / 25.4).ToString("N1", CultureInfo.CurrentCulture) + " in/min"
                : feed.ToString("N0", CultureInfo.CurrentCulture) + " mm/min"
            : "—";
        SetToolTipText(LiveFeedText, $"Feed rate reported by GRBL, after the feed override ({UnitSymbol}/min). — means no fresh status report.");
        LiveSpindleText.Text = connected && s!.LiveSpindleSpeed is double speed && double.IsFinite(speed)
            ? "S " + speed.ToString("N0", CultureInfo.CurrentCulture) : "—";
        SetToolTipText(LiveSpindleText, SpindleToolTip(connected ? s : null, laser));
        FeedOverrideText.Text = Percent(connected ? s!.FeedOverride : null);
        SpindleOverrideText.Text = Percent(connected ? s!.SpindleOverride : null);
        // GRBL accepts overrides during jobs, jogs, homing and holds, so busy does not disable them.
        // During the connect handshake Core is not ready yet and would refuse the byte: its first
        // status report already replaces "Connecting" while the settings readback is still running.
        bool canOverride = connected && !_closing && !_connectInProgress && s!.State != "Connecting";
        foreach (var button in OverrideButtons) button.IsEnabled = canOverride;
        int? rapid = connected ? s!.RapidOverride : null;
        HighlightRapidOverride(RapidOverride25, rapid == 25);
        HighlightRapidOverride(RapidOverride50, rapid == 50);
        HighlightRapidOverride(RapidOverride100, rapid == 100);
        // Null (disconnected or no fresh report) is shown as unknown, never as "not triggered".
        string? pins = connected ? s!.InputPins : null;
        var chips = PinChipBorders;
        for (int i = 0; i < chips.Length; i++)
        {
            var pin = InputPinChips[i];
            bool? active = pins is null ? null : pins.Contains(pin.Letter);
            var (background, border, letter) = active switch
            {
                null => ("#F4F7FB", "#E1E7F0", "#B3BACB"),
                false => ("#EEF2F8", "#D4DCE8", "#7F89A6"),
                true => pin.Tint switch
                {
                    PinTint.Probe => ("#D5F8ED", "#3FC2A5", "#06656D"),
                    PinTint.Fault => ("#FFEAEA", "#E6A2A8", "#9B2E3C"),
                    _ => ("#FFF3D8", "#E8CB83", "#7A5A12")
                }
            };
            var chip = chips[i];
            chip.Background = Brush(background);
            chip.BorderBrush = Brush(border);
            ((TextBlock)chip.Child).Foreground = Brush(letter);
            string tip = active switch { null => pin.Unknown, true => pin.Active, false => pin.Inactive };
            SetToolTipText(chip, tip);
            AutomationProperties.SetName(chip, tip);
        }
    }

    private static string Percent(int? value) => value is int percent ? percent.ToString(CultureInfo.InvariantCulture) + "%" : "—";

    private void HighlightRapidOverride(Button button, bool active)
    {
        // The inactive buttons keep the shared button style, so only the reported rate stands out.
        if (active)
        {
            button.Background = Brush("#CFE8FF");
            button.BorderBrush = Brush("#4F9FE3");
        }
        else
        {
            button.ClearValue(Control.BackgroundProperty);
            button.ClearValue(Control.BorderBrushProperty);
        }
        AutomationProperties.SetItemStatus(button, active ? "Active" : "");
    }

    private static string SpindleToolTip(ControllerSnapshot? s, bool laser)
    {
        if (s is null) return "Spindle speed or laser power S from GRBL status reports, after the spindle/laser override. Connect to show it.";
        string text = laser
            ? "Laser power S reported by GRBL, after the spindle/laser override."
            : "Spindle speed S reported by GRBL, after the spindle override.";
        if (s.Settings.TryGetValue(30, out var maximum))
            text += string.Create(CultureInfo.InvariantCulture, $" $30 = {maximum:0.###} is the maximum S (full output).");
        if (s.Accessories is not { } accessories)
            return text + (laser ? " Laser and coolant state: not reported yet." : " Spindle and coolant state: not reported yet.");
        string output = accessories.Contains('S') ? laser ? "Laser: M3 constant power enabled." : "Spindle: M3 clockwise."
            : accessories.Contains('C') ? laser ? "Laser: M4 dynamic power enabled." : "Spindle: M4 counter-clockwise."
            : laser ? "Laser: off (M5)." : "Spindle: off (M5).";
        bool flood = accessories.Contains('F'), mist = accessories.Contains('M');
        string coolant = flood && mist ? "Coolant: flood and mist on." : flood ? "Coolant: flood on." : mist ? "Coolant: mist on." : "Coolant: off.";
        return $"{text} Last reported: {output} {coolant}";
    }

    /// <summary>
    /// GRBL's own explanation of a hold, door or alarm state, appended to the state badge tooltip.
    /// A stale state is not described: the badge already says the status is waiting for fresh data.
    /// </summary>
    private static string StateDescriptionSuffix(ControllerSnapshot? s)
    {
        if (s is not { Connected: true } || s.State.Contains("stale", StringComparison.OrdinalIgnoreCase)) return "";
        bool described = s.State.StartsWith("Hold:", StringComparison.OrdinalIgnoreCase)
            || s.State.StartsWith("Door:", StringComparison.OrdinalIgnoreCase)
            || s.State.Equals("Alarm", StringComparison.OrdinalIgnoreCase);
        return described && GrblCodes.DescribeState(s.State) is { } description ? " " + description : "";
    }

    // ToolTip is an object property, so assigning an equal string still raises a change. Skip it.
    private static void SetToolTipText(FrameworkElement element, string text)
    {
        if (element.ToolTip is not string current || current != text) element.ToolTip = text;
    }
}
