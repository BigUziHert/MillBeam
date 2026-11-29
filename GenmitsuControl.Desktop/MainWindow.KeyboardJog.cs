using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>
/// Keyboard jogging and hold-to-jog. Keys (with <see cref="KeyboardJogToggle"/> on) and the jog
/// buttons share one press model: a release before <see cref="JogHoldThreshold"/> is one ordinary
/// step through <c>Jog_Click</c>; a longer press is a continuous jog that stops on release. While
/// the toggle is on, the window's PreviewKeyDown takes the arrow keys before the 3D viewer, so they
/// jog instead of orbiting the view; Home and F still work there.
/// </summary>
public partial class MainWindow
{
    /// <summary>A press released sooner than this is a tap (one step); a longer one is a hold.</summary>
    internal TimeSpan JogHoldThreshold = TimeSpan.FromMilliseconds(350);
    /// <summary>Well inside Core's 750 ms limit, so a held key keeps the jog alive while the UI is responsive.</summary>
    internal static readonly TimeSpan JogHeartbeatInterval = TimeSpan.FromMilliseconds(100);
    private const ModifierKeys KeyboardJogBlockingModifiers = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows;

    // Input priority: the threshold and heartbeat are part of input handling, and a UI thread too
    // busy to run them lets Core's own heartbeat timeout stop the jog.
    private readonly DispatcherTimer _jogPressTimer = new(DispatcherPriority.Input);
    private readonly DispatcherTimer _jogHeartbeat = new(DispatcherPriority.Input) { Interval = JogHeartbeatInterval };
    private JogPress? _jogPress;
    private HeldJog? _heldJog;

    /// <summary>One key or jog-button press, from press to release. Only one exists at a time.</summary>
    private sealed class JogPress(string direction, Key? keyboardKey, Button? button, bool physical)
    {
        public string Direction { get; } = direction;
        public Key? KeyboardKey { get; } = keyboardKey;
        public Button? Button { get; } = button;
        /// <summary>From real input: also checked against the live key or button state, so a release this window never sees still stops.</summary>
        public bool Physical { get; } = physical;
        /// <summary>Held past the threshold: its release never steps.</summary>
        public bool PastThreshold { get; set; }
    }

    /// <summary>A continuous jog started here. It stays until Core confirms Idle, after its release.</summary>
    private sealed class HeldJog(GrblController controller, JogPress? press)
    {
        public GrblController Controller { get; } = controller;
        public JogPress? Press { get; } = press;
        public bool Released { get; set; }
    }

    /// <summary>A key or jog-button press is being tracked.</summary>
    internal bool IsJogPressActive => _jogPress is not null;
    /// <summary>A continuous jog started from this window has not finished yet (it may already be released and stopping).</summary>
    internal bool IsHoldJogActive => _heldJog is not null;

    /// <summary>
    /// A jog button held past the threshold keeps the pad enabled while the UI is busy with its jog:
    /// disabling the button that has mouse capture would release the capture and end the hold at once.
    /// </summary>
    private bool IsJogButtonHeld => _jogPress is { Button: not null, PastThreshold: true };

    private IEnumerable<Button> JogButtons => JogPad.Children.OfType<Button>().Concat(ZJogPad.Children.OfType<Button>());

    private bool CanAcceptJog => !_closing && !_uiBusy && !_pauseResumeInProgress
        && _controller?.Snapshot is { Connected: true, Busy: false, CanMutate: true };

    private void InitializeKeyboardJog()
    {
        // Restored before the handlers are attached, so startup does not rewrite the settings file.
        if (_preferences.KeyboardJog) KeyboardJogToggle.IsChecked = true;
        KeyboardJogToggle.Checked += KeyboardJogToggle_Changed;
        KeyboardJogToggle.Unchecked += KeyboardJogToggle_Changed;
        PreviewKeyDown += Window_PreviewKeyDown;
        PreviewKeyUp += Window_PreviewKeyUp;
        // The release of a held key or button goes to the newly active window.
        Deactivated += (_, _) => CancelJogInput();
        _jogPressTimer.Tick += JogPressTimer_Tick;
        _jogHeartbeat.Tick += JogHeartbeat_Tick;
        foreach (var button in JogButtons)
        {
            // A long touch would otherwise become the right-click gesture instead of a hold.
            Stylus.SetIsPressAndHoldEnabled(button, false);
            button.PreviewMouseLeftButtonDown += JogButton_PreviewMouseLeftButtonDown;
            button.PreviewMouseLeftButtonUp += JogButton_PreviewMouseLeftButtonUp;
            button.LostMouseCapture += JogButton_LostMouseCapture;
            string tip = button.ToolTip as string ?? "";
            button.ToolTip = (tip.EndsWith('.') ? tip : tip + ".") + " Hold for continuous motion; release to stop.";
        }
        CancelJogButton.ToolTip = $"{CancelJogButton.ToolTip} Esc does the same while a jog is running.";
    }

    private void KeyboardJogToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool on = KeyboardJogToggle.IsChecked == true;
        // Switching off while a key is held is that key's release.
        if (!on && _jogPress is { KeyboardKey: not null } press) CancelJogPress(press);
        _preferences.KeyboardJog = on;
        QueuePreferencesSave();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = ActualKey(e);
        if (key == Key.Escape)
        {
            // Any focus, like the jog panel Stop. A held Esc does not repeat the cancel.
            if (e.IsRepeat ? IsJogRunning() : HandleJogEscape()) e.Handled = true;
            return;
        }
        if (KeyboardJogToggle.IsChecked != true || JogDirectionForKey(key) is null || !IsActive
            || (e.KeyboardDevice.Modifiers & KeyboardJogBlockingModifiers) != 0 || IsTextEntryFocused()) return;
        // While the toggle is on these keys belong to jogging even when no jog can start, so the
        // view never orbits and focus never moves instead. Auto-repeat is absorbed.
        e.Handled = true;
        if (!e.IsRepeat) HandleJogKeyDown(key, physicalInput: true);
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        // Never gated by the toggle, focus or modifiers: every release of the held key must end its jog.
        if (HandleJogKeyUp(ActualKey(e))) e.Handled = true;
    }

    /// <summary>
    /// Key press for keyboard jogging, after the window's focus, modifier and active-window checks.
    /// Returns true when a press started. Ignored without an error while the toggle is off, another
    /// press is active, or the controller cannot accept a jog now. <paramref name="physicalInput"/>
    /// is set only for real key events, whose key state can be verified while the press lasts.
    /// </summary>
    internal bool HandleJogKeyDown(Key key, bool physicalInput = false)
    {
        if (KeyboardJogToggle.IsChecked != true || JogDirectionForKey(key) is not { } direction) return false;
        // A key whose release never arrived (an input method took it …) must not block later keys.
        if (_jogPress is { Physical: true, KeyboardKey: { } held } stale && !Keyboard.IsKeyDown(held))
            CancelJogPress(stale);
        if (_jogPress is not null || _heldJog is not null || !CanAcceptJog) return false;
        StartJogPress(new JogPress(direction, key, null, physicalInput));
        return true;
    }

    /// <summary>
    /// Key release. Before the threshold this is one step through the jog button's own Click path
    /// (skipped silently if a jog cannot start now); after it, the release stops the continuous jog.
    /// Returns true when the key was the active press.
    /// </summary>
    internal bool HandleJogKeyUp(Key key)
    {
        if (_jogPress is not { KeyboardKey: { } held } press || held != key) return false;
        ReleaseJogPress(press);
        return true;
    }

    /// <summary>
    /// Esc while connected and a jog, paused jog, hold or press is active: the jog panel Stop
    /// (CancelJogAsync, whose 0x85 also ends a continuous jog). Returns false otherwise, so Esc
    /// keeps its normal meaning.
    /// </summary>
    internal bool HandleJogEscape()
    {
        if (!IsJogRunning()) return false;
        // The press ends without a step and the heartbeat stops; the cancel below is the release.
        if (_jogPress is { } press) CancelJogPress(press, sendStop: false);
        ReleaseHeldJog(sendStop: false);
        CancelJogButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, CancelJogButton));
        return true;
    }

    private bool IsJogRunning()
    {
        if (_controller is not { } controller || controller.Job.IsActive) return false;
        var s = controller.Snapshot;
        return s.Connected && (_jogPress is not null || _heldJog is not null || s.IsContinuousJogging || s.IsJogPaused
            || s.JogPausing || s.State.StartsWith("Jog", StringComparison.OrdinalIgnoreCase));
    }

    private void JogButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Not handled: the Button still captures the mouse and shows its pressed state.
        if (sender is Button { IsEnabled: true } button) PressJogButton(button, physicalInput: true);
    }

    private void JogButton_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // After a hold the Button also skips its own release handling, a second guard against a step.
        if (sender is Button button && ReleaseJogButton(button)) e.Handled = true;
    }

    private void JogButton_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // Deactivation, a disabled pad or another capture: this button's release will not arrive.
        if (_jogPress is { } press && ReferenceEquals(press.Button, sender)) CancelJogPress(press);
    }

    /// <summary>
    /// Mouse press on a jog button. Its tap is the Button's own Click (Jog_Click, unchanged); held past
    /// the threshold it becomes a continuous jog in the button's direction.
    /// </summary>
    internal void PressJogButton(Button button, bool physicalInput = false)
    {
        if (_jogPress is not null || button.Tag is not string direction) return;
        StartJogPress(new JogPress(direction, null, button, physicalInput));
    }

    /// <summary>
    /// Mouse release on a jog button. A tap leaves the following Click to step (a caller driving this
    /// without a real mouse raises that Click itself). After a hold the capture is released first,
    /// which clears the Button's pressed state so no Click (and no step) follows; a programmatic
    /// Click raised later still steps. Returns true when the press was a hold.
    /// </summary>
    internal bool ReleaseJogButton(Button button)
    {
        if (_jogPress is not { } press || !ReferenceEquals(press.Button, button)) return false;
        bool hold = press.PastThreshold;
        ReleaseJogPress(press);
        return hold;
    }

    private void StartJogPress(JogPress press)
    {
        _jogPress = press;
        _jogPressTimer.Stop();
        _jogPressTimer.Interval = JogHoldThreshold;
        _jogPressTimer.Start();
    }

    private void JogPressTimer_Tick(object? sender, EventArgs e)
    {
        _jogPressTimer.Stop();
        if (_jogPress is not { PastThreshold: false } press) return;
        press.PastThreshold = true;
        // A release this window never saw (focus or capture moved elsewhere) must not start motion.
        if (press.Physical && !IsStillHeld(press)) { CancelJogPress(press); return; }
        // Like taps, key holds that cannot jog now are ignored; the press still absorbs its release.
        // A held button reports errors like its click does.
        if (press.KeyboardKey is not null && !CanAcceptJog) return;
        _ = StartHeldJog(press.Direction, press);
    }

    /// <summary>
    /// Start a continuous jog in a jog button's direction (its Tag, for example "X+" or "X-Y+") at
    /// the XY feed, or the Z feed for Z, as a UI operation. Returns that operation, which completes
    /// after <see cref="EndHoldJog"/> once Core reports Idle. A busy UI ignores it.
    /// </summary>
    internal Task BeginHoldJog(string directionTag)
    {
        if (!JogButtons.Any(button => (string)button.Tag == directionTag))
            throw new ArgumentException($"'{directionTag}' is not a jog button direction.", nameof(directionTag));
        return StartHeldJog(directionTag, null);
    }

    private Task StartHeldJog(string direction, JogPress? press)
    {
        if (_heldJog is not null) return Task.CompletedTask;
        int Sign(char axis) => direction.Contains($"{axis}+") ? 1 : direction.Contains($"{axis}-") ? -1 : 0;
        return RunUiAsync(async () =>
        {
            WorkZeroCheck.IsChecked = false;
            bool z = direction.StartsWith('Z');
            double feed = ReadMillimeters(z ? ZFeedPicker : FeedPicker, z ? "Z jog feed" : "XY jog feed", 10000);
            var controller = Controller;
            // Core registers the hold before this returns, so any later release is honoured.
            var jog = controller.ContinuousJogAsync(Sign('X'), Sign('Y'), Sign('Z'), feed);
            var hold = new HeldJog(controller, press);
            _heldJog = hold;
            _jogHeartbeat.Start();
            try { await jog; }
            finally
            {
                if (ReferenceEquals(_heldJog, hold))
                {
                    _heldJog = null;
                    _jogHeartbeat.Stop();
                }
            }
        });
    }

    /// <summary>
    /// Release the continuous jog: stop confirming it and send its stop now, directly rather than
    /// through RunUiAsync, whose operation stays busy until Core confirms Idle.
    /// </summary>
    internal void EndHoldJog() => ReleaseHeldJog(sendStop: true);

    private void ReleaseHeldJog(bool sendStop)
    {
        if (_heldJog is not { Released: false } hold) return;
        hold.Released = true;
        _jogHeartbeat.Stop();
        if (sendStop) _ = StopHeldJogAsync(hold.Controller);
    }

    private async Task StopHeldJogAsync(GrblController controller)
    {
        try { await controller.StopContinuousJogAsync(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void JogHeartbeat_Tick(object? sender, EventArgs e)
    {
        if (_heldJog is not { Released: false } hold) { _jogHeartbeat.Stop(); return; }
        // Confirm only while the key or button is still observed down, so a release that never
        // reached this window stops the jog here instead of after Core's heartbeat timeout.
        if (_closing || hold.Press is { Physical: true } held && !IsStillHeld(held))
        {
            if (hold.Press is { } press) CancelJogPress(press);
            EndHoldJog();
            return;
        }
        hold.Controller.KeepContinuousJogAlive();
    }

    /// <summary>Deactivation: end any press without a step and release any hold.</summary>
    private void CancelJogInput()
    {
        if (_jogPress is { } press) CancelJogPress(press);
        EndHoldJog();
    }

    /// <summary>
    /// The key or button was let go. A key tap steps through the jog button's own Click path
    /// (silently skipped when a jog cannot start now); a tapped button's own Click follows by
    /// itself. After the threshold the release stops the hold and never steps.
    /// </summary>
    private void ReleaseJogPress(JogPress press)
    {
        bool tap = !press.PastThreshold;
        if (!FinishJogPress(press, releaseCapture: !tap, sendStop: true)) return;
        if (tap && press.KeyboardKey is not null && CanAcceptJog)
            JogButtons.First(button => (string)button.Tag == press.Direction).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    /// <summary>The press is abandoned: nothing steps, a hold is released, and a pressed button lets go so its Click cannot step either.</summary>
    private void CancelJogPress(JogPress press, bool sendStop = true) => FinishJogPress(press, releaseCapture: true, sendStop);

    private bool FinishJogPress(JogPress press, bool releaseCapture, bool sendStop)
    {
        if (!ReferenceEquals(_jogPress, press)) return false;
        _jogPress = null;
        _jogPressTimer.Stop();
        if (ReferenceEquals(_heldJog?.Press, press)) ReleaseHeldJog(sendStop);
        if (press.Button is { } button)
        {
            // Losing capture clears the Button's IsPressed, so no Click (and no step) follows.
            if (releaseCapture && button.IsMouseCaptured) button.ReleaseMouseCapture();
            // The pad was kept enabled only while this press was a hold.
            if (press.PastThreshold && !_closing) RenderState();
        }
        return true;
    }

    private static bool IsStillHeld(JogPress press) => press.KeyboardKey is { } key
        ? Keyboard.IsKeyDown(key)
        : press.Button is { IsPressed: true, IsMouseCaptured: true };

    private static string? JogDirectionForKey(Key key) => key switch
    {
        Key.Left => "X-", Key.Right => "X+", Key.Up => "Y+", Key.Down => "Y-", Key.PageUp => "Z+", Key.PageDown => "Z-", _ => null
    };

    // With Alt held (or pressed during a hold) the arrow arrives as a system key.
    private static Key ActualKey(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey, Key.ImeProcessed => e.ImeProcessedKey, Key.DeadCharProcessed => e.DeadCharProcessedKey, _ => e.Key
    };

    /// <summary>Typing or choosing in a text box, an editable jog picker or an open list keeps its keys.</summary>
    private bool IsTextEntryFocused()
    {
        if (Mouse.Captured is ComboBox { IsDropDownOpen: true }) return true;
        for (var element = Keyboard.FocusedElement as DependencyObject; element is not null && !ReferenceEquals(element, this); element = InputParent(element))
        {
            if (element is TextBoxBase or PasswordBox) return true;
            if (element is ComboBox combo && (combo.IsEditable || combo.IsDropDownOpen)) return true;
        }
        return false;
    }

    // Items in an open dropdown live in a popup, outside the window's visual tree.
    private static DependencyObject? InputParent(DependencyObject element) => element switch
    {
        ComboBoxItem item => ItemsControl.ItemsControlFromItemContainer(item),
        Visual or Visual3D when VisualTreeHelper.GetParent(element) is { } parent => parent,
        FrameworkElement { Parent: { } logical } => logical,
        FrameworkElement { TemplatedParent: { } templated } => templated,
        _ => LogicalTreeHelper.GetParent(element)
    };
}
