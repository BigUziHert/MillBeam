using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>
/// Simulator smoke checks for the live status strip and overrides, input pins, keyboard and
/// hold-to-jog, touch-plate probing, readable controller errors, console history and saved
/// settings. Each check drives the real controls or the documented internal hooks, never a
/// modal dialog, and leaves the simulator Idle with the state the later checks expect.
/// </summary>
public partial class MainWindow
{
    private static readonly Color ActiveRapidFill = Color.FromRgb(0xCF, 0xE8, 0xFF);

    private static bool HasFill(Border chip, string hex) =>
        chip.Background is SolidColorBrush brush && brush.Color == (Color)ColorConverter.ConvertFromString(hex);

    private static bool IsActiveRapid(Button button) => button.Background is SolidColorBrush { Color: var color }
        && color == ActiveRapidFill && AutomationProperties.GetItemStatus(button) == "Active";

    // Inactive rapid buttons keep the shared button style rather than a local fill.
    private static bool IsPlainRapid(Button button) =>
        button.ReadLocalValue(Control.BackgroundProperty) == DependencyProperty.UnsetValue && AutomationProperties.GetItemStatus(button) == "";

    private static bool Near(double actual, double expected, double tolerance) => Math.Abs(actual - expected) <= tolerance;

    private static bool SamePosition(AxisPosition? actual, AxisPosition expected, double tolerance) => actual is not null
        && Near(actual.X, expected.X, tolerance) && Near(actual.Y, expected.Y, tolerance) && Near(actual.Z, expected.Z, tolerance);

    /// <summary>The log length after queued controller lines are appended, as a start marker for later checks.</summary>
    private int LogMark()
    {
        FlushPendingControllerLogs();
        return _log.Length;
    }

    private string LogSince(int mark)
    {
        FlushPendingControllerLogs();
        string log = _log.ToString();
        return mark <= log.Length ? log[mark..] : log;
    }

    private int LogCount(string text, int mark)
    {
        string log = LogSince(mark);
        int count = 0;
        for (int index = log.IndexOf(text, StringComparison.Ordinal); index >= 0; index = log.IndexOf(text, index + text.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    /// <summary>A key event as the window's input manager would deliver it, for the real key handlers.</summary>
    private KeyEventArgs SyntheticKey(Key key, RoutedEvent routedEvent) =>
        new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, Environment.TickCount, key) { RoutedEvent = routedEvent };

    private void AssertLiveStripOffline(Action<bool, string> assert, string phase)
    {
        assert(LiveFeedText.Text == "—" && LiveSpindleText.Text == "—" && FeedOverrideText.Text == "—" && SpindleOverrideText.Text == "—"
            && LiveSpindleLabel.Text == "Spindle", $"{phase}: live feed, S value and override readouts show — without a controller");
        assert(OverrideButtons.All(button => !button.IsEnabled) && new[] { RapidOverride25, RapidOverride50, RapidOverride100 }.All(IsPlainRapid),
            $"{phase}: override buttons are disabled and no rapid level is marked active");
        assert(PinChipBorders.All(chip => HasFill(chip, "#F4F7FB")) && Equals(PinX.ToolTip, "X limit switch: unknown (no fresh status report).")
            && AutomationProperties.GetName(PinP) == "Probe input: unknown (no fresh status report). Touch the plate to the bit to test the probe wiring.",
            $"{phase}: input pin chips show unknown, never 'not triggered'");
        assert(!ProbeZButton.IsEnabled && !CloseJobButton.IsEnabled && KeyboardJogToggle.IsEnabled && KeyboardJogToggle.IsChecked != true,
            $"{phase}: Probe Z and Close file are disabled; the Keyboard jog preference stays available and off");
    }

    /// <summary>Runs right after the rejected $32=2 console command.</summary>
    private void AssertReadableControllerError(Action<bool, string> assert)
    {
        string description = GrblCodes.DescribeError(3) ?? throw new InvalidOperationException("error:3 has no description.");
        string annotated = $"error:3 ({description})";
        FlushConsoleOutput();
        assert(ConsoleOutput.Text.Contains("< " + annotated, StringComparison.Ordinal),
            $"The console shows the controller's reply as '{annotated}', keeping the raw code");
        assert(_localError?.Contains("Controller rejected '$32=2': " + annotated, StringComparison.Ordinal) == true
            && ControllerStateText.ToolTip is string tip && tip.Contains(description, StringComparison.Ordinal),
            "The ERROR badge tooltip explains the rejected $32=2 in GRBL's words");
    }

    /// <summary>Runs after $32=2 (rejected) and $120=999 were submitted with Send Command.</summary>
    private async Task RunConsoleHistorySmokeTestsAsync(Action<bool, string> assert, Func<Func<bool>, string, Task> waitUntil)
    {
        string[] submitted = { "$32=2", "$120=999" };
        assert(CommandHistory.SequenceEqual(submitted),
            "Console history keeps both submitted commands in order, including the rejected one for correction");
        int mark = LogMark();
        CommandInput.Text = "G0 X5";
        // The real key path: the window's keyboard-jog handler (toggle off) passes Up to the console input.
        var up = SyntheticKey(Key.Up, Keyboard.PreviewKeyDownEvent);
        CommandInput.RaiseEvent(up);
        assert(up.Handled && CommandInput.Text == "$120=999" && CommandInput.CaretIndex == CommandInput.Text.Length,
            "Up in the console input recalls the latest command, with the caret at its end");
        assert(NavigateCommandHistory(-1) && CommandInput.Text == "$32=2", "A second Up recalls the older, rejected command");
        assert(NavigateCommandHistory(-1) && CommandInput.Text == "$32=2", "Up at the oldest entry keeps it");
        var down = SyntheticKey(Key.Down, Keyboard.PreviewKeyDownEvent);
        CommandInput.RaiseEvent(down);
        assert(down.Handled && CommandInput.Text == "$120=999", "Down moves back to the newer command");
        assert(NavigateCommandHistory(1) && CommandInput.Text == "G0 X5" && CommandInput.CaretIndex == CommandInput.Text.Length,
            "Down past the newest command restores the text that was being typed");
        assert(!NavigateCommandHistory(1) && CommandInput.Text == "G0 X5", "Down with no newer command leaves the input alone");
        assert(NavigateCommandHistory(-1) && CommandInput.Text == "$120=999", "Up again recalls the latest command");
        CommandInput.Text = "$120=998";
        assert(NavigateCommandHistory(-1) && CommandInput.Text == "$120=999" && NavigateCommandHistory(1) && CommandInput.Text == "$120=998",
            "Editing a recalled command makes it the draft, so browsing on never discards the edit");
        CommandInput.Clear();
        await Task.Delay(250);
        assert(!_uiBusy && !Controller.Snapshot.Busy && !LogSince(mark).Contains("> ", StringComparison.Ordinal),
            "Recalling history only fills the input; nothing is sent");
        await waitUntil(() => UserPreferences.Load(_settingsPath) is { Port: SimulatorPort } saved && saved.CommandHistory.SequenceEqual(submitted),
            "The connected simulator port and the submitted commands are saved to the settings file");
    }

    /// <summary>
    /// Runs connected and Idle in laser mode, after the Z jog checks (simulator motion 350 ms,
    /// G54 set before homing). Restores overrides, pins, plate, keyboard jog and the probe dialog hook.
    /// </summary>
    private async Task RunFeatureSmokeTestsAsync(Action<bool, string> assert, Action<Button> click,
        Func<bool, Task> waitReady, Func<Func<bool>, string, Task> waitUntil, Action<string> act)
    {
        var simulator = _activeSimulator ?? throw new InvalidOperationException("The feature checks need the simulator.");
        assert(!_displayInches && Controller.Snapshot is { CanMutate: true, Mode: "Laser" },
            "Feature checks begin connected and Idle in laser mode with millimeter display");
        string Mm(double feed) => feed.ToString("N0", CultureInfo.CurrentCulture) + " mm/min";
        string S(double value) => "S " + value.ToString("N0", CultureInfo.CurrentCulture);
        string Num(double value) => value.ToString("0.####", CultureInfo.CurrentCulture);

        // Live strip and overrides: button -> real-time byte -> simulator Ov -> snapshot -> strip.
        act("live strip at Idle");
        await waitUntil(() => FeedOverrideText.Text == "100%" && SpindleOverrideText.Text == "100%" && IsActiveRapid(RapidOverride100)
            && IsPlainRapid(RapidOverride25) && IsPlainRapid(RapidOverride50) && LiveFeedText.Text == Mm(0) && LiveSpindleText.Text == S(0)
            && LiveSpindleLabel.Text == "Power",
            "Connected Idle shows 100% overrides with 100% rapid active, 0 mm/min and the laser's S 0 labelled Power");
        assert(OverrideButtons.All(button => button.IsEnabled) && PinChipBorders.All(chip => HasFill(chip, "#EEF2F8")),
            "Override buttons are enabled while connected, and a fresh status shows every input pin not triggered");
        act("console M3 S400");
        await Controller.SendConsoleAsync("M3 S400");
        await waitUntil(() => LiveSpindleText.Text == S(400) && Controller.Snapshot.Accessories == "S"
            && LiveSpindleText.ToolTip is string tip && tip.Contains("Laser: M3 constant power enabled.", StringComparison.Ordinal),
            "The live strip shows the reported S 400, and its tooltip the M3 output state");
        int overrideMark = LogMark();
        for (int i = 0; i < 10; i++) click(FeedOverrideMinus10);
        click(RapidOverride25);
        for (int i = 0; i < 11; i++) click(SpindleOverridePlus10);
        await waitUntil(() => Controller.Snapshot is { FeedOverride: 10, RapidOverride: 25, SpindleOverride: 200 }
            && FeedOverrideText.Text == "10%" && SpindleOverrideText.Text == "200%" && IsActiveRapid(RapidOverride25)
            && IsPlainRapid(RapidOverride50) && IsPlainRapid(RapidOverride100) && LiveSpindleText.Text == S(800),
            "Override clicks reach the simulator: feed clamps at 10%, spindle at 200% (S 800), and 25% rapid is marked active");
        assert(LogCount("> [Feed override -10% / 0x92]", overrideMark) == 10 && LogCount("> [Rapid override 25% / 0x97]", overrideMark) == 1
            && LogCount("> [Spindle override +10% / 0x9A]", overrideMark) == 11,
            "Each override click sends exactly one real-time byte and nothing is retried");
        click(FeedOverridePlus1);
        click(RapidOverride50);
        click(SpindleOverrideMinus1);
        await waitUntil(() => Controller.Snapshot is { FeedOverride: 11, RapidOverride: 50, SpindleOverride: 199 }
            && FeedOverrideText.Text == "11%" && SpindleOverrideText.Text == "199%" && IsActiveRapid(RapidOverride50)
            && IsPlainRapid(RapidOverride25) && IsPlainRapid(RapidOverride100) && LiveSpindleText.Text == S(796),
            "One-percent steps and the 50% rapid level are applied and shown, with the overridden S value");
        click(FeedOverrideReset);
        click(RapidOverride100);
        click(SpindleOverrideReset);
        await waitUntil(() => Controller.Snapshot is { FeedOverride: 100, RapidOverride: 100, SpindleOverride: 100 }
            && FeedOverrideText.Text == "100%" && SpindleOverrideText.Text == "100%" && IsActiveRapid(RapidOverride100)
            && IsPlainRapid(RapidOverride25) && IsPlainRapid(RapidOverride50) && LiveSpindleText.Text == S(400),
            "The reset buttons restore 100% feed, rapid and spindle overrides");
        act("console M5");
        await Controller.SendConsoleAsync("M5");
        await waitUntil(() => LiveSpindleText.Text == S(0) && Controller.Snapshot.Accessories == ""
            && LiveSpindleText.ToolTip is string tip && tip.Contains("Laser: off (M5).", StringComparison.Ordinal),
            "M5 turns the reported output off in the live strip and its tooltip");

        // Input pins through the simulator's test hook.
        act("simulated input pins");
        simulator.TestInputPins = "XDH";
        await waitUntil(() => Controller.Snapshot.InputPins == "XDH" && HasFill(PinX, "#FFEAEA") && HasFill(PinD, "#FFEAEA")
            && HasFill(PinH, "#FFF3D8") && new[] { PinY, PinZ, PinP, PinR, PinS }.All(chip => HasFill(chip, "#EEF2F8")),
            "Reported X limit and door inputs show red, the feed hold input amber, and the other chips not triggered");
        assert(Equals(PinX.ToolTip, "X limit switch: TRIGGERED.") && Equals(PinD.ToolTip, "Safety door: OPEN.")
            && Equals(PinH.ToolTip, "Feed hold input: PRESSED.") && Equals(PinY.ToolTip, "Y limit switch: not triggered.")
            && AutomationProperties.GetName(PinX) == "X limit switch: TRIGGERED.",
            "Each pin chip names its input and state in its tooltip and accessible name");
        simulator.TestInputPins = "";
        await waitUntil(() => Controller.Snapshot.InputPins == "" && PinChipBorders.All(chip => HasFill(chip, "#EEF2F8")),
            "Released inputs return every pin chip to not triggered");

        // Keyboard jogging. A 3 mm step is distinguishable from the 2 mm continuous segments at 600 mm/min.
        DistancePicker.Text = "3"; FeedPicker.Text = "600";
        act("keyboard jog off");
        assert(KeyboardJogToggle.IsChecked != true && !HandleJogKeyDown(Key.Right) && !IsJogPressActive,
            "With Keyboard jog off, an arrow key starts no jog");
        KeyboardJogToggle.IsChecked = true;
        await waitUntil(() => UserPreferences.Load(_settingsPath).KeyboardJog, "Turning Keyboard jog on is saved to the settings file");
        var tapStart = Controller.Snapshot.MachinePosition!;
        int tapMark = LogMark();
        act("keyboard tap Right");
        assert(HandleJogKeyDown(Key.Right) && IsJogPressActive && HandleJogKeyUp(Key.Right) && !IsJogPressActive,
            "A Right-arrow press released before the hold threshold is a tap");
        await waitReady(false);
        await waitUntil(() => Controller.Snapshot.CanMutate, "The keyboard tap step finishes");
        var tapEnd = Controller.Snapshot.MachinePosition!;
        assert(LogCount("> $J=G91 G21 X3 F600", tapMark) == 1 && !LogSince(tapMark).Contains("> $J=G91 G21 X2 F600", StringComparison.Ordinal)
            && SamePosition(tapEnd, tapStart with { X = tapStart.X + 3 }, .003),
            "A Right-arrow tap sends one ordinary X+ step at the XY step and feed");

        int holdMark = LogMark();
        act("keyboard hold Up");
        assert(HandleJogKeyDown(Key.Up), "An Up-arrow press starts");
        await waitUntil(() => IsHoldJogActive && Controller.Snapshot.IsContinuousJogging && LogCount("> $J=G91 G21 Y2 F600", holdMark) >= 3
            && LiveFeedText.Text == Mm(600) && Controller.Snapshot.LiveFeedRate == 600,
            "Holding Up past the threshold streams continuous Y+ segments, and the live strip shows the 600 mm/min jog feed");
        assert(!JogPad.IsEnabled && !LaserButton.IsEnabled && !ProbeZButton.IsEnabled && !SetDatumButton.IsEnabled
            && StopButton.IsEnabled && CancelJogButton.IsEnabled,
            "A keyboard hold disables the jog pad and other mutations while both stops stay available");
        act("keyboard release Up");
        assert(HandleJogKeyUp(Key.Up) && !IsJogPressActive, "Releasing Up ends the press");
        await waitUntil(() => !IsHoldJogActive && !_uiBusy && Controller.Snapshot is { CanMutate: true, IsContinuousJogging: false },
            "The released keyboard hold stops at a confirmed Idle");
        var holdEnd = Controller.Snapshot.MachinePosition!;
        string holdLog = LogSince(holdMark);
        assert(holdLog.Contains("> [Continuous jog cancel 0x85]", StringComparison.Ordinal) && !holdLog.Contains("> $J=G91 G21 Y3 F600", StringComparison.Ordinal)
            && Controller.Snapshot.Message == "Continuous jog stopped. Controller is Idle." && holdEnd.Y > tapEnd.Y + .05
            && Near(holdEnd.X, tapEnd.X, .003) && Near(holdEnd.Z, tapEnd.Z, .003),
            "Releasing the key sends the jog cancel and no step; the hold moved only Y+");

        act("Esc during a keyboard hold");
        assert(!HandleJogEscape(), "Esc does nothing while no jog is running");
        int escapeMark = LogMark();
        assert(HandleJogKeyDown(Key.Right), "A Right-arrow press starts");
        await waitUntil(() => IsHoldJogActive && LogCount("> $J=G91 G21 X2 F600", escapeMark) >= 1, "Holding Right streams continuous X+ segments");
        assert(HandleJogEscape() && !IsJogPressActive, "Esc during the hold acts as the jog panel Stop and ends the key press");
        await waitUntil(() => !IsHoldJogActive && !_uiBusy && Controller.Snapshot is { CanMutate: true, IsContinuousJogging: false },
            "Esc stops the continuous jog at a confirmed Idle");
        string escapeLog = LogSince(escapeMark);
        assert(!HandleJogKeyUp(Key.Right) && escapeLog.Contains("> [Jog cancel 0x85]", StringComparison.Ordinal)
            && !escapeLog.Contains("> $J=G91 G21 X3 F600", StringComparison.Ordinal)
            && Controller.Snapshot.Message == "Continuous jog stopped. Controller is Idle.",
            "Esc sends the jog panel's cancel, and releasing the key afterwards sends no step");

        // The window's own key handlers: no jog while typing in the command input (or while inactive).
        act("arrow key in the command input");
        int gateMark = LogMark();
        bool active = IsActive;
        bool typing = CommandInput.Focus() && CommandInput.IsKeyboardFocused;
        assert(!active || typing, "The command input takes keyboard focus in the active window");
        CommandInput.RaiseEvent(SyntheticKey(Key.Left, Keyboard.PreviewKeyDownEvent));
        CommandInput.RaiseEvent(SyntheticKey(Key.Left, Keyboard.PreviewKeyUpEvent));
        assert(!IsJogPressActive && !_uiBusy && !LogSince(gateMark).Contains("$J=", StringComparison.Ordinal),
            active ? "With Keyboard jog on, an arrow key typed in the command input stays there and does not jog"
                : "With Keyboard jog on, arrow keys do not jog while the window is inactive or focus is in the command input");
        if (active)
        {
            // With focus outside text entry the same key path jogs: one tap, one X- step.
            KeyboardJogToggle.Focus();
            var press = SyntheticKey(Key.Left, Keyboard.PreviewKeyDownEvent);
            KeyboardJogToggle.RaiseEvent(press);
            assert(press.Handled && IsJogPressActive, "Outside text entry the window takes the arrow key for keyboard jogging");
            var release = SyntheticKey(Key.Left, Keyboard.PreviewKeyUpEvent);
            KeyboardJogToggle.RaiseEvent(release);
            assert(release.Handled && !IsJogPressActive, "The real key release ends the tap");
            await waitReady(false);
            await waitUntil(() => Controller.Snapshot.CanMutate, "The real Left-arrow tap step finishes");
            assert(LogCount("> $J=G91 G21 X-3 F600", gateMark) == 1, "A real Left-arrow tap through the window's key handlers sends one X- step");
        }
        else
        {
            var ignored = SyntheticKey(Key.Left, Keyboard.PreviewKeyDownEvent);
            RaiseEvent(ignored);
            assert(!ignored.Handled && !IsJogPressActive, "An inactive window leaves arrow keys alone even with Keyboard jog on");
        }
        KeyboardJogToggle.IsChecked = false;
        var offKey = SyntheticKey(Key.Right, Keyboard.PreviewKeyDownEvent);
        RaiseEvent(offKey);
        assert(!offKey.Handled && !HandleJogKeyDown(Key.Right) && !IsJogPressActive,
            "Turning Keyboard jog off leaves arrow keys to the window and the 3D view again");
        await waitUntil(() => !UserPreferences.Load(_settingsPath).KeyboardJog, "Turning Keyboard jog off is saved to the settings file");

        // Hold-to-jog on the jog buttons.
        var xPlus = JogButtons.Single(button => (string)button.Tag == "X+");
        act("mouse tap on X+");
        int mouseMark = LogMark();
        PressJogButton(xPlus);
        assert(IsJogPressActive && !ReleaseJogButton(xPlus) && !IsJogPressActive && !IsHoldJogActive,
            "A jog button released before the threshold is a tap: no hold starts and the button's own click is left to step");
        var mouseStart = Controller.Snapshot.MachinePosition!;
        act("mouse hold on X+");
        PressJogButton(xPlus);
        // The first two 2 mm segments go out at once, before the machine moves. A third fits the 5 mm
        // lead only after a status report shows at least 1 mm of travel, so the release follows real motion.
        await waitUntil(() => IsHoldJogActive && LogCount("> $J=G91 G21 X2 F600", mouseMark) >= 3 && JogPad.IsEnabled && !LaserButton.IsEnabled,
            "Holding the X+ button past the threshold streams segments while the held pad stays enabled");
        assert(ReleaseJogButton(xPlus) && !IsJogPressActive, "Releasing a held jog button reports a hold, so its click is suppressed");
        await waitUntil(() => !IsHoldJogActive && !_uiBusy && Controller.Snapshot is { CanMutate: true, IsContinuousJogging: false },
            "The released button hold stops at a confirmed Idle");
        var mouseEnd = Controller.Snapshot.MachinePosition!;
        assert(!LogSince(mouseMark).Contains("> $J=G91 G21 X3 F600", StringComparison.Ordinal) && mouseEnd.X > mouseStart.X + .05
            && Near(mouseEnd.Y, mouseStart.Y, .003) && Near(mouseEnd.Z, mouseStart.Z, .003) && JogPad.IsEnabled,
            "The button hold moved only X+ and never added a step jog");
        bool unknownDirection = false;
        try { _ = BeginHoldJog("Q+"); }
        catch (ArgumentException) { unknownDirection = true; }
        assert(unknownDirection && !IsHoldJogActive && !_uiBusy, "BeginHoldJog accepts only jog button directions");
        act("BeginHoldJog X+Y-");
        int diagonalMark = LogMark();
        var diagonalStart = Controller.Snapshot.MachinePosition!;
        var diagonal = BeginHoldJog("X+Y-");
        assert(IsHoldJogActive && Controller.Snapshot.IsContinuousJogging, "BeginHoldJog registers the continuous jog before it returns");
        // As for the button hold, the third segment waits for reported travel, so EndHoldJog follows motion.
        await waitUntil(() => LogCount("> $J=G91 G21 X1.4142 Y-1.4142 F600", diagonalMark) >= 3,
            "A diagonal hold streams unit-vector segments of 1.4142 mm per axis at the XY feed");
        act("EndHoldJog");
        EndHoldJog();
        await diagonal.WaitAsync(TimeSpan.FromSeconds(20));
        await waitReady(false);
        var diagonalEnd = Controller.Snapshot.MachinePosition!;
        double dx = diagonalEnd.X - diagonalStart.X, dy = diagonalEnd.Y - diagonalStart.Y;
        assert(Controller.Snapshot is { CanMutate: true, IsContinuousJogging: false } && !IsHoldJogActive && dx > .05 && Near(dx, -dy, .01)
            && Near(diagonalEnd.Z, diagonalStart.Z, .003) && Controller.Snapshot.Message == "Continuous jog stopped. Controller is Idle.",
            "EndHoldJog stops the diagonal hold at Idle after equal X+ and Y- travel");

        // The probe dialog, shown without a nested loop. It reads the live probe input.
        var showProbeDialog = ShowProbeDialog;
        try
        {
            act("probe dialog");
            var dialog = CreateProbeWindow();
            dialog.ShowActivated = false;
            dialog.Show();
            try
            {
                assert(dialog.IsVisible && ReferenceEquals(dialog.Owner, this) && ReferenceEquals(_probeWindow, dialog),
                    "The probe dialog opens owned by the main window");
                assert(dialog.PlateThicknessInput.Text.Length == 0 && dialog.MaxTravelInput.Text == Num(25) && dialog.ProbeFeedInput.Text == Num(50)
                    && dialog.RetractInput.Text == Num(5) && Equals(dialog.PlateThicknessLabel.Content, "_Plate thickness (mm)")
                    && Equals(dialog.MaxTravelLabel.Content, "Max probe _travel (mm)") && Equals(dialog.ProbeFeedLabel.Content, "Probe _feed (mm/min)"),
                    "The probe dialog starts with no plate thickness and the default 25 mm travel, 50 mm/min feed and 5 mm retract");
                assert(!dialog.StartProbeButton.IsEnabled && dialog.ProbeValidationText.Text == "Enter the measured plate thickness to enable Start probe.",
                    "Start probe is disabled until a plate thickness is entered");
                assert(!dialog.TryAccept() && dialog.IsVisible && dialog.Settings is null,
                    "Start probe is refused without a plate thickness and the dialog stays open");
                dialog.PlateThicknessInput.Text = "abc";
                assert(!dialog.StartProbeButton.IsEnabled && dialog.ProbeValidationText.Text == "Plate thickness must be a number.",
                    "A non-numeric plate thickness blocks Start probe with an explanation");
                dialog.PlateThicknessInput.Text = Num(150);
                assert(!dialog.StartProbeButton.IsEnabled && dialog.ProbeValidationText.Text == "Plate thickness must be between 0 and 100 mm.",
                    "An out-of-range plate thickness blocks Start probe with its range");
                dialog.PlateThicknessInput.Text = Num(10);
                dialog.MaxTravelInput.Text = Num(.5);
                assert(!dialog.StartProbeButton.IsEnabled && dialog.ProbeValidationText.Text == "Max probe travel must be between 1 and 200 mm.",
                    "Every field is validated: too little probe travel blocks Start probe");
                dialog.MaxTravelInput.Text = Num(30);
                assert(dialog.StartProbeButton.IsEnabled
                    && dialog.ProbeValidationText.Text == $"Moves down at most {Num(30)} mm at {Num(50)} mm/min, then retracts up to {Num(5)} mm.",
                    "Valid settings enable Start probe and summarize the motion");
                await waitUntil(() => dialog.ProbeTriggered == false && dialog.ProbeInputText.Text == "Probe input: not triggered",
                    "The dialog reads the probe input as not triggered from the live status");
                simulator.TestInputPins = "P";
                await waitUntil(() => dialog.ProbeTriggered == true && dialog.ProbeInputText.Text == "Probe input: TRIGGERED" && HasFill(PinP, "#D5F8ED"),
                    "Closing the probe circuit shows TRIGGERED in the open dialog and a teal probe chip");
                act("probe with the input already triggered");
                int refusedMark = LogMark();
                var refusedAt = Controller.Snapshot.MachinePosition!;
                await RunProbeAsync(new ZProbeSettings(10, 30, 50, 5));
                await waitReady(true);
                string refused = LogSince(refusedMark);
                assert(!dialog.IsVisible && _probeWindow is null && dialog.Settings is null,
                    "Running a probe closes any open probe dialog first, so nothing covers Software Stop");
                assert(_localError?.Contains("The probe input is already triggered.", StringComparison.Ordinal) == true
                    && refused.Contains("> M5", StringComparison.Ordinal) && !refused.Contains("> G38.2", StringComparison.Ordinal)
                    && SamePosition(Controller.Snapshot.MachinePosition, refusedAt, 1e-9) && UserPreferences.Load(_settingsPath).Probe.PlateThicknessMm == 10,
                    "A probe with the input already triggered is refused after M5 without any motion, and its settings are remembered");
            }
            finally
            {
                simulator.TestInputPins = "";
                if (dialog.IsVisible) dialog.Close();
            }

            act("Probe Z, then Cancel");
            int cancelMark = LogMark();
            ProbeWindow? cancelled = null;
            ShowProbeDialog = probeDialog =>
            {
                cancelled = probeDialog;
                probeDialog.CancelProbeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            };
            click(ProbeZButton);
            assert(cancelled is { Settings: null } && _probeWindow is null && !_uiBusy && !LogSince(cancelMark).Contains("> ", StringComparison.Ordinal),
                "Cancelling the probe dialog from Probe Z sends nothing");

            var probeStart = Controller.Snapshot.MachinePosition!;
            var g54Start = Controller.Snapshot.G54Offset!;
            assert(probeStart.Z > -40 && probeStart.Z - 30 < -40 && simulator.ProbeSurfaceMachineZ == -40,
                "The probe starts above the simulator plate at machine Z -40, within the 30 mm probe travel");
            int probeMark = LogMark();
            ProbeWindow? accepted = null;
            bool remembered = false;
            ShowProbeDialog = probeDialog =>
            {
                accepted = probeDialog;
                // The previous attempt's settings, including the plate thickness, are prefilled.
                remembered = probeDialog.PlateThicknessInput.Text == Num(10) && probeDialog.MaxTravelInput.Text == Num(30)
                    && probeDialog.StartProbeButton.IsEnabled;
                probeDialog.TryAccept();
            };
            act("Probe Z on the simulator plate");
            click(ProbeZButton);
            await waitReady(false);
            var probed = Controller.Snapshot;
            string probeLog = LogSince(probeMark);
            int m5 = probeLog.IndexOf("> M5", StringComparison.Ordinal), g38 = probeLog.IndexOf("> G38.2 Z", StringComparison.Ordinal);
            double expectedRetract = Math.Min(-40 + 5, probeStart.Z);
            assert(accepted is { Settings: not null } && remembered && _probeWindow is null && m5 >= 0 && g38 > m5
                && Regex.IsMatch(probeLog, @"> G38\.2 Z-?[0-9.]+ F50\r?\n") && Regex.IsMatch(probeLog, @"> G10 L2 P1 Z-50\r?\n"),
                "Probe Z remembers the thickness, closes its dialog, switches the output off with M5 before G38.2 at 50 mm/min, then writes G54 Z");
            assert(LastProbeResult is { } result && Near(result.ContactMachine.Z, -40, .002) && Near(result.ContactMachine.X, probeStart.X, .003)
                && Near(result.ContactMachine.Y, probeStart.Y, .003) && result.PlateThickness == 10 && Near(result.NewG54Z, -50, .002),
                "The probe reports the plate contact at machine Z -40 and sets G54 Z = contact - plate thickness = -50");
            assert(probed.G54Offset is { } g54 && Near(g54.Z, -50, .002) && Near(g54.X, g54Start.X, .002) && Near(g54.Y, g54Start.Y, .002)
                && G54Z.Text == Coord(-50), "Only the stored G54 Z changes, and the offset display shows it");
            assert(probed is { IsIdle: true, CanMutate: true } && SamePosition(probed.MachinePosition, probeStart with { Z = expectedRetract }, .003)
                && probed.WorkPosition is { } retracted && Near(retracted.Z, expectedRetract + 50, .003) && WorkZ.Text == Coord(expectedRetract + 50),
                "The bit retracts straight up 5 mm from the contact, so work Z is the plate thickness plus the retract");
            assert(probed.Message == "Z probed: work Z zero set from the 10 mm plate; retracted 5 mm. Remove the probe clip and plate before cutting."
                && ConsoleOutput.Text.Contains(probed.Message, StringComparison.Ordinal) && probed.InputPins == "" && HasFill(PinP, "#EEF2F8"),
                "The probe result is reported in the console, and off the plate the probe input reads not triggered");

            act("Probe Z without contact");
            var g54Kept = probed.G54Offset!;
            var failureStart = probed.MachinePosition!;
            simulator.ProbeSurfaceMachineZ = -100;
            try { await RunProbeAsync(new ZProbeSettings(10, 2, 100, 5)); }
            finally { simulator.ProbeSurfaceMachineZ = -40; }
            await waitReady(true);
            var alarm = Controller.Snapshot;
            string alarmText = $"ALARM:5 ({GrblCodes.DescribeAlarm(5)})";
            assert(alarm.State == "Alarm" && ControllerStateText.Text == "ALARM" && LastProbeResult is null
                && _localError?.Contains(alarmText, StringComparison.Ordinal) == true
                && _localError.Contains("Work zero was not changed.", StringComparison.Ordinal),
                "A probe that finds no plate within its travel ends in ALARM:5, explained in words");
            assert(UnlockButton.Visibility == Visibility.Visible && UnlockButton.IsEnabled && WorkButton.Visibility == Visibility.Collapsed
                && HomeButton.IsEnabled && !ProbeZButton.IsEnabled && !SetDatumButton.IsEnabled && !JogPad.IsEnabled,
                "In Alarm the Unlock button takes Work's place, Home stays available, and probing, datum and jog controls are locked");
            assert(ControllerStateText.ToolTip is string alarmTip && alarmTip.EndsWith(" " + GrblCodes.DescribeState("Alarm"), StringComparison.Ordinal),
                "The state badge tooltip adds GRBL's explanation of the Alarm state");
            assert(alarm.G54Offset is { } unchanged && SamePosition(unchanged, g54Kept, .0005)
                && SamePosition(alarm.MachinePosition, failureStart with { Z = failureStart.Z - 2 }, .003)
                && ConsoleOutput.Text.Contains("< " + alarmText, StringComparison.Ordinal),
                "The failed probe keeps G54 unchanged after its full 2 mm travel, and the console shows the annotated ALARM:5");
            act("Unlock after the probe alarm");
            // Unlock_Click asks for confirmation in a message box first; this is the action it then runs.
            await RunUiAsync(() => Controller.UnlockAlarmAsync());
            await waitReady(false);
            assert(Controller.Snapshot is { CanMutate: true, State: "Idle" } && UnlockButton.Visibility == Visibility.Collapsed
                && WorkButton.Visibility == Visibility.Visible && ProbeZButton.IsEnabled,
                "Unlocking returns Idle; Work replaces Unlock and Probe Z is available again");
        }
        finally
        {
            ShowProbeDialog = showProbeDialog;
            simulator.ProbeSurfaceMachineZ = -40;
            simulator.TestInputPins = "";
        }
        assert(KeyboardJogToggle.IsChecked != true && simulator.TestInputPins.Length == 0 && simulator.ProbeSurfaceMachineZ == -40
            && Controller.Snapshot is { FeedOverride: 100, RapidOverride: 100, SpindleOverride: 100, CanMutate: true },
            "Feature checks leave keyboard jog off, no simulated inputs, the default plate and 100% overrides at Idle");
    }

    /// <summary>
    /// Saved settings across windows on a separate settings file: change, save, reopen; then a
    /// damaged file, duplicate keys, wrong or out-of-range values, and a file that cannot be read at
    /// startup. The windows are never shown.
    /// </summary>
    private async Task RunSavedSettingsSmokeTestsAsync(string folder, Action<bool, string> assert)
    {
        string path = Path.Combine(folder, "saved-settings-" + Guid.NewGuid().ToString("N"), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string Number(double value) => value.ToString("0.########", CultureInfo.CurrentCulture);
        string Num(double value) => value.ToString("0.####", CultureInfo.CurrentCulture);
        File.WriteAllText(path, """{"graphicsDriver":"OpenGL","otherSetting":{"nested":7}}""");
        var placement = new WindowPlacement(SystemParameters.VirtualScreenLeft + 40, SystemParameters.VirtualScreenTop + 30, 1000, 600, false);

        var first = new MainWindow(path);
        try
        {
            assert(first.JobViewer.RequestedGraphicsDriver == "OpenGL" && !first._displayInches && first.CommandHistory.Count == 0
                && first.DistancePicker.PresetIndex == 0 && first.FeedPicker.PresetIndex == 2,
                "A settings file without UI choices keeps its graphics driver and starts the UI at its defaults");
            // A successful connection records its port; this window is never connected.
            first._preferences.Port = SimulatorPort;
            first.UnitsButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            // A chosen menu row and typed custom text, as the pickers record them.
            first.DistancePicker.SelectedIndex = 3;
            first.FeedPicker.RestoreInput(Number(33), null);
            first.ZDistancePicker.RestoreInput(Number(.04), null);
            first.ZFeedPicker.SelectedIndex = 4;
            first.WorkClearance.Text = Number(12.5);
            first.CutDepthColor.IsChecked = first.ReverseZoom.IsChecked = first.ShowStatusCheck.IsChecked = first.KeyboardJogToggle.IsChecked = true;
            first.ConsoleExpander.IsExpanded = true;
            foreach (var command in new[] { "G0 X1", "$$", "$$", "G1 Y2 F100" }) first.AddCommandHistory(command);
            var dialog = first.CreateProbeWindow();
            assert(Equals(dialog.PlateThicknessLabel.Content, "_Plate thickness (in)") && Equals(dialog.ProbeFeedLabel.Content, "Probe _feed (in/min)"),
                "With inch display the probe dialog asks for inches");
            dialog.PlateThicknessInput.Text = Num(.5);
            dialog.MaxTravelInput.Text = Num(1.2);
            dialog.ProbeFeedInput.Text = Num(3);
            dialog.RetractInput.Text = Num(.2);
            assert(dialog.TryAccept() && dialog.Settings is { } probe && Near(probe.PlateThickness, 12.7, 1e-9) && Near(probe.MaxTravel, 1.2 * 25.4, 1e-9)
                && Near(probe.FeedRate, 3 * 25.4, 1e-9) && Near(probe.Retract, .2 * 25.4, 1e-9) && first._probeWindow is null,
                "Inch probe entries are accepted as millimetres and the dialog closes");
            first.RememberProbeSettings(dialog.Settings!);
            // Placement is captured only from a shown, on-screen window; record one as a shown window would.
            first._preferences.Window = placement;
            first.SavePreferences();
            var saved = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var ui = saved["ui"]!.AsObject();
            assert(saved["graphicsDriver"]?.GetValue<string>() == "OpenGL" && saved["otherSetting"]?["nested"]?.GetValue<int>() == 7,
                "Saving UI preferences keeps graphicsDriver and an unknown setting in the shared file");
            assert(ui["port"]?.GetValue<string>() == SimulatorPort && ui["displayInches"]?.GetValue<bool>() == true
                && ui["xyStep"]?["preset"]?.GetValue<int>() == 3 && ui["xyFeed"]?["preset"] is null
                && ui["xyFeed"]?["mm"]?.GetValue<double>() is double feed && Near(feed, 33 * 25.4, 1e-9)
                && ui["workClearanceMm"]?.GetValue<double>() == 12.5 && ui["keyboardJog"]?.GetValue<bool>() == true
                && ui["commandHistory"]?.AsArray().Count == 3 && ui["probe"]?["plateThicknessMm"]?.GetValue<double>() is double plate
                && Near(plate, 12.7, 1e-9) && ui["window"]?["width"]?.GetValue<double>() == 1000,
                "The ui object records port, units, preset and custom jog inputs, clearance, keyboard jog, history, probe and window");
        }
        finally { first.Close(); }

        var restored = new MainWindow(path);
        try
        {
            assert(Equals(restored.PortPicker.SelectedItem, SimulatorPort) && restored._preferences.Port == SimulatorPort,
                "The saved simulator port is preselected at the next start");
            assert(restored._displayInches && Equals(restored.UnitsButton.Content, "Units: inches")
                && restored.DistancePicker.PresetIndex == 3 && restored.DistancePicker.Text == ((UnitPreset)restored.DistancePicker.Items[3]).DisplayText
                && Near(restored.ReadMillimeters(restored.DistancePicker, "restored XY step", 100), .25 * 25.4, 1e-12)
                && restored.FeedPicker.PresetIndex is null && restored.FeedPicker.Text == Number(33)
                && Near(restored.ReadMillimeters(restored.FeedPicker, "restored XY feed", 10000), 33 * 25.4, 1e-9)
                && restored.ZDistancePicker.PresetIndex is null && restored.ZDistancePicker.Text == Number(.04)
                && Near(restored.ReadMillimeters(restored.ZDistancePicker, "restored Z step", 100), .04 * 25.4, 1e-9)
                && restored.ZFeedPicker.PresetIndex == 4 && Near(restored.ReadMillimeters(restored.ZFeedPicker, "restored Z feed", 10000), 60 * 25.4, 1e-9),
                "Inch display and all four jog inputs are restored: presets as their menu rows, custom values exactly");
            assert(restored.WorkClearance.Text == Number(12.5) && restored.CutDepthColor.IsChecked == true && restored.ReverseZoom.IsChecked == true
                && restored.ShowStatusCheck.IsChecked == true && restored.ConsoleExpander.IsExpanded && restored.KeyboardJogToggle.IsChecked == true,
                "Clearance Z, Color by Z, reverse wheel zoom, status reports, the expanded console and keyboard jog are restored");
            assert(restored.CommandHistory.SequenceEqual(new[] { "G0 X1", "$$", "G1 Y2 F100" }) && restored.NavigateCommandHistory(-1)
                && restored.CommandInput.Text == "G1 Y2 F100",
                "Saved console history, with the repeated command collapsed, is restored and recalled with Up");
            var probe = restored._preferences.Probe;
            assert(probe.PlateThicknessMm is double thickness && Near(thickness, 12.7, 1e-9) && Near(probe.MaxTravelMm, 1.2 * 25.4, 1e-9)
                && Near(probe.FeedMmPerMin, 3 * 25.4, 1e-9) && Near(probe.RetractMm, .2 * 25.4, 1e-9),
                "Probe settings, including the plate thickness, are restored in millimetres");
            var dialog = restored.CreateProbeWindow();
            try
            {
                assert(dialog.PlateThicknessInput.Text == Num(.5) && dialog.MaxTravelInput.Text == Num(1.2) && dialog.ProbeFeedInput.Text == Num(3)
                    && dialog.RetractInput.Text == Num(.2) && dialog.StartProbeButton.IsEnabled,
                    "The probe dialog prefills the remembered settings in inches, ready to start");
            }
            finally { dialog.Close(); }
            assert(restored.WindowStartupLocation == WindowStartupLocation.Manual && restored.Left == placement.Left && restored.Top == placement.Top
                && restored.Width == placement.Width && restored.Height == placement.Height && restored.WindowState == WindowState.Normal,
                "The saved on-screen window placement is restored");
        }
        finally { restored.Close(); }
        var afterRestore = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        assert(afterRestore["graphicsDriver"]?.GetValue<string>() == "OpenGL" && afterRestore["otherSetting"]?["nested"]?.GetValue<int>() == 7
            && afterRestore["ui"]?["displayInches"]?.GetValue<bool>() == true,
            "Closing the restored window saves the same choices and still keeps the other settings");

        File.WriteAllText(path, """{"graphicsDriver":"OpenGL","ui":{"displayInches":true,""");
        var damaged = new MainWindow(path);
        try
        {
            assert(!damaged._displayInches && Equals(damaged.UnitsButton.Content, "Units: mm") && damaged.DistancePicker.PresetIndex == 0
                && damaged.FeedPicker.PresetIndex == 2 && damaged.ZDistancePicker.PresetIndex == 0 && damaged.ZFeedPicker.PresetIndex == 2
                && damaged.WorkClearance.Text == "5" && damaged.CutDepthColor.IsChecked != true && damaged.ReverseZoom.IsChecked != true
                && damaged.ShowStatusCheck.IsChecked != true && !damaged.ConsoleExpander.IsExpanded && damaged.KeyboardJogToggle.IsChecked != true
                && damaged.CommandHistory.Count == 0 && damaged._preferences.Port is null
                && damaged._preferences.Probe is { PlateThicknessMm: null, MaxTravelMm: 25d, FeedMmPerMin: 50d, RetractMm: 5d }
                && damaged.WindowStartupLocation == WindowStartupLocation.CenterScreen
                && damaged.JobViewer.RequestedGraphicsDriver == GraphicsPreferences.DefaultDriver,
                "A damaged settings file starts every saved setting at its default");
        }
        finally { damaged.Close(); }

        File.WriteAllText(path, """{"graphicsDriver":"D3D11","ui":{"displayInches":true,"displayInches":false,"keyboardJog":true}}""");
        var duplicate = UserPreferences.Load(path);
        assert(!duplicate.DisplayInches && !duplicate.KeyboardJog && duplicate.CommandHistory.Count == 0 && GraphicsPreferences.Load(path) == "D3D11",
            "Duplicate keys in the saved UI object reset the UI settings to defaults without affecting the graphics driver");

        File.WriteAllText(path, """
            {"graphicsDriver":"OpenGL","futureFeature":{"enabled":true},
             "ui":{"port":"COM-MILLBEAM-MISSING","displayInches":"yes","keyboardJog":true,"workClearanceMm":-3,
                   "xyStep":{"preset":99,"mm":5},"zFeed":{"preset":null,"mm":250},
                   "probe":{"plateThicknessMm":500,"maxTravelMm":40,"feedMmPerMin":"fast","retractMm":2},
                   "commandHistory":["G0 X1",7,"$$"],
                   "window":{"left":-50000,"top":-50000,"width":1000,"height":600,"maximized":false}}}
            """);
        var mixed = new MainWindow(path);
        try
        {
            assert(mixed.JobViewer.RequestedGraphicsDriver == "OpenGL" && !mixed._displayInches && mixed.KeyboardJogToggle.IsChecked == true
                && mixed.WorkClearance.Text == "5" && mixed.DistancePicker.PresetIndex == 0
                && mixed.ZFeedPicker.PresetIndex is null && mixed.ZFeedPicker.Text == Number(250)
                && Near(mixed.ReadMillimeters(mixed.ZFeedPicker, "restored Z feed", 10000), 250, 1e-9),
                "A wrong type or out-of-range value resets only its own field; the valid keyboard jog and custom Z feed are kept");
            assert(mixed._preferences.Probe is { PlateThicknessMm: null, MaxTravelMm: 40d, RetractMm: 2d } savedProbe
                && savedProbe.FeedMmPerMin == ProbePreferences.DefaultFeedMmPerMin && mixed.CommandHistory.SequenceEqual(new[] { "G0 X1", "$$" }),
                "An out-of-range plate thickness is forgotten and a non-numeric probe feed and history entry are dropped");
            assert(mixed.WindowStartupLocation == WindowStartupLocation.CenterScreen && !Equals(mixed.PortPicker.SelectedItem, "COM-MILLBEAM-MISSING"),
                "An off-screen window placement and a port that is not present are ignored at startup");
            mixed.SavePreferences();
            var rewritten = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            assert(rewritten["graphicsDriver"]?.GetValue<string>() == "OpenGL" && rewritten["futureFeature"]?["enabled"]?.GetValue<bool>() == true
                && rewritten["ui"]?["displayInches"]?.GetValue<bool>() == false && rewritten["ui"]?["workClearanceMm"]?.GetValue<double>() == 5
                && rewritten["ui"]?["probe"]?["plateThicknessMm"] is null,
                "Saving rewrites only the UI object, with valid values, and keeps graphicsDriver and unknown keys");
        }
        finally { mixed.Close(); }

        // A file that exists but cannot be read at startup, here held open without sharing as another
        // program might, keeps its saved choices: the session never overwrites them with defaults.
        const string unreadableSettings = """{"graphicsDriver":"OpenGL","ui":{"displayInches":true,"keyboardJog":true}}""";
        File.WriteAllText(path, unreadableSettings);
        MainWindow locked;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            locked = new MainWindow(path);
        try
        {
            assert(locked._preferences.ReadFailure is not null && !locked._displayInches && locked.KeyboardJogToggle.IsChecked != true
                && locked._log.ToString().Contains("[Settings] Saved preferences could not be read, so defaults are used and the file is not overwritten this session: ", StringComparison.Ordinal),
                "A settings file that cannot be read at startup gives the defaults and the console says it will not be overwritten");
            locked.SavePreferences();
            assert(File.ReadAllText(path) == unreadableSettings, "Once readable again, that file is not overwritten by a save from the same session");
        }
        finally { locked.Close(); }
        assert(File.ReadAllText(path) == unreadableSettings && UserPreferences.Load(path) is { ReadFailure: null, DisplayInches: true, KeyboardJog: true },
            "Closing that window leaves the saved settings as they were");
        // Each window finishes closing on the dispatcher; let that happen before the test ends.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }
}
