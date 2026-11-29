using System.Globalization;
using System.Windows;
using System.Windows.Threading;

namespace GenmitsuControl.Desktop;

public partial class MainWindow
{
    /// <summary>Loaded once in the constructor. Later edits go here, then through <see cref="SavePreferences"/>.</summary>
    private readonly UserPreferences _preferences;
    private bool _preferencesSaveFailed, _preferencesSaveQueued;

    /// <summary>
    /// Applies saved preferences before the inputs and ports are built. Only non-default
    /// choices touch a control, so a missing settings file starts exactly as before.
    /// </summary>
    private void RestorePreferences()
    {
        var saved = _preferences;
        _displayInches = saved.DisplayInches;
        JogInputPreference[] defaults = { UserPreferences.DefaultXyStep, UserPreferences.DefaultXyFeed, UserPreferences.DefaultZStep, UserPreferences.DefaultZFeed };
        JogInputPreference[] inputs = { saved.XyStep, saved.XyFeed, saved.ZStep, saved.ZFeed };
        // Load validated the index; recheck against the actual menu so a changed menu can never break startup.
        for (int i = 0; i < inputs.Length; i++)
            if (inputs[i].Preset is int index && index >= (i % 2 == 1 ? MetricFeedPresets : MetricStepPresets).Length)
                inputs[i] = defaults[i];
        // Built-in defaults are selected presets; only user edits are custom values.
        // Selections restore through the same pairing a units change uses.
        UpdateUnitInputs(inputs.Select(input => input.Millimeters).ToArray(), inputs.Select(input => input.Preset).ToArray());
        if (saved.WorkClearanceMm != UserPreferences.DefaultWorkClearanceMm)
            WorkClearance.Text = saved.WorkClearanceMm.ToString("0.########", CultureInfo.CurrentCulture);
        if (saved.ColorByZ) CutDepthColor.IsChecked = true;
        if (saved.ReverseWheelZoom) ReverseZoom.IsChecked = true;
        if (saved.ShowStatusReports) ShowStatusCheck.IsChecked = true;
        if (saved.ConsoleExpanded) ConsoleExpander.IsExpanded = true;
        _commandHistory.AddRange(saved.CommandHistory);
        // Constructor only: a caller's object initializer (Left, Top, startup location) still wins.
        if (saved.Window is { } window && IsUsablePlacement(new Rect(window.Left, window.Top, window.Width, window.Height)))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = window.Left;
            Top = window.Top;
            Width = window.Width;
            Height = window.Height;
            if (window.Maximized) WindowState = WindowState.Maximized;
        }
    }

    /// <summary>
    /// Saves once the dispatcher has handled pending input. Bursts, such as repeated unit
    /// toggles, coalesce into one small write on the UI thread, so it never races
    /// <see cref="GraphicsPreferences.Save"/> for the shared file.
    /// </summary>
    internal void QueuePreferencesSave()
    {
        if (_preferencesSaveQueued) return;
        _preferencesSaveQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            // Closing saves directly, and an explicit save supersedes this one.
            if (!_preferencesSaveQueued || _closing) return;
            SavePreferences();
        }));
    }

    /// <summary>
    /// Records the current UI choices and writes them now. Never throws: a locked or
    /// read-only settings file must not interrupt machine control or delay closing.
    /// </summary>
    internal void SavePreferences()
    {
        _preferencesSaveQueued = false;
        // Reported at startup: a file that could not be read then may hold choices this session
        // never saw, so it is left as it is even after it becomes readable again.
        if (_preferences.ReadFailure is not null) return;
        try
        {
            CapturePreferences();
            _preferences.Save(_settingsPath);
            _preferencesSaveFailed = false;
        }
        catch (Exception ex)
        {
            // Report once until a save succeeds again, rather than after every command.
            if (!_preferencesSaveFailed) AppendLog("[Settings] Preferences were not saved: " + ex.Message);
            _preferencesSaveFailed = true;
        }
    }

    private void CapturePreferences()
    {
        var inputs = UnitInputs;
        var jog = new[] { _preferences.XyStep, _preferences.XyFeed, _preferences.ZStep, _preferences.ZFeed };
        for (int i = 0; i < inputs.Length; i++)
        {
            var picker = inputs[i];
            if (picker.PresetIndex is int index && picker.Items[index] is UnitPreset preset)
                jog[i] = new JogInputPreference(index, preset.Millimeters);
            else
            {
                // Text being corrected keeps the last saved value instead of a default.
                try { jog[i] = new JogInputPreference(null, ReadMillimeters(picker, "Saved jog input", i % 2 == 0 ? 100 : 10000)); }
                catch (InvalidOperationException) { }
            }
        }
        (_preferences.XyStep, _preferences.XyFeed, _preferences.ZStep, _preferences.ZFeed) = (jog[0], jog[1], jog[2], jog[3]);
        _preferences.DisplayInches = _displayInches;
        try { _preferences.WorkClearanceMm = PositiveNumber(WorkClearance.Text, "Work return clearance Z in mm", UserPreferences.MaximumWorkClearanceMm); }
        catch (InvalidOperationException) { }
        _preferences.ColorByZ = CutDepthColor.IsChecked == true;
        _preferences.ReverseWheelZoom = ReverseZoom.IsChecked == true;
        _preferences.ShowStatusReports = ShowStatusCheck.IsChecked == true;
        _preferences.ConsoleExpanded = ConsoleExpander.IsExpanded;
        // Also recorded on every toggle; read back here so a save always matches the control.
        _preferences.KeyboardJog = KeyboardJogToggle.IsChecked == true;
        _preferences.CommandHistory = _commandHistory.TakeLast(UserPreferences.SavedCommandCount).ToArray();
        // Maximized and minimized windows report their normal bounds through RestoreBounds.
        // An off-screen or never-shown window keeps the placement saved earlier.
        Rect bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (IsUsablePlacement(bounds))
            _preferences.Window = new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized);
    }

    private bool IsUsablePlacement(Rect bounds)
    {
        if (bounds.IsEmpty || !double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top) || !double.IsFinite(bounds.Width)
            || !double.IsFinite(bounds.Height) || bounds.Width < MinWidth || bounds.Height < MinHeight) return false;
        var desktop = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var visible = Rect.Intersect(bounds, desktop);
        // The title bar must be on the desktop, with enough of the window showing to grab it.
        // Bounds from a monitor that is no longer attached fall back to the centered default.
        return !visible.IsEmpty && visible.Width >= 200 && visible.Height >= 100
            && bounds.Top >= desktop.Top - 16 && bounds.Top + 32 <= desktop.Bottom;
    }
}
