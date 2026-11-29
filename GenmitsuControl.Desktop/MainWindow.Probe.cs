using System.Windows;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public partial class MainWindow
{
    private ProbeWindow? _probeWindow;

    /// <summary>
    /// Shows the probe dialog; ShowDialog by default. The smoke test replaces it to show the
    /// dialog without a nested message loop and accept it with <see cref="ProbeWindow.TryAccept"/>.
    /// </summary>
    internal Action<ProbeWindow> ShowProbeDialog { get; set; } = dialog => dialog.ShowDialog();

    /// <summary>The result of the latest probe run here; null until one succeeds, and after one that did not.</summary>
    internal ZProbeResult? LastProbeResult { get; private set; }

    private async void ProbeZ_Click(object sender, RoutedEventArgs e)
    {
        // A modal dialog must never open while the machine may move: require a fresh Idle
        // from Core itself, not only the last rendered button state.
        if (_uiBusy || _closing || _controller is null || !ProbeZButton.IsEnabled || !_controller.Snapshot.CanMutate) return;
        var dialog = CreateProbeWindow();
        ShowProbeDialog(dialog);
        // The dialog only collects settings and has closed by now, so nothing covers
        // Software Stop while the bit moves. Cancel, Esc and the close box leave Settings null.
        if (dialog.Settings is not { } settings) return;
        RememberProbeSettings(settings);
        // The controller kept running while the dialog was open. Re-evaluate now, so an
        // alarm or disconnect in the meantime sends nothing, not even the M5.
        RenderState();
        if (!ProbeZButton.IsEnabled)
        {
            ShowError(new InvalidOperationException("The controller is no longer Idle and ready, so the probe was not started. No command was sent."));
            return;
        }
        await RunProbeAsync(settings);
    }

    /// <summary>
    /// Builds the probe dialog from the saved probe preferences, in the current display
    /// units, reading the probe input from the live controller snapshot.
    /// </summary>
    internal ProbeWindow CreateProbeWindow()
    {
        _probeWindow?.Close();
        var dialog = new ProbeWindow(_preferences.Probe, _displayInches, () => _controller?.Snapshot);
        // Owner requires a shown window; a test window that was never shown centres on screen instead.
        if (PresentationSource.FromVisual(this) is not null) dialog.Owner = this;
        _probeWindow = dialog;
        dialog.Closed += (_, _) => { if (ReferenceEquals(_probeWindow, dialog)) _probeWindow = null; };
        return dialog;
    }

    /// <summary>
    /// Remembers the settings, then probes Z as one UI operation. Core switches the output
    /// off, validates the controller state and refuses before any motion if probing is not
    /// safe; its message explains why. Used by Start probe and directly by the smoke test.
    /// </summary>
    internal async Task RunProbeAsync(ZProbeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // Never leave a dialog over Software Stop while the machine moves.
        _probeWindow?.Close();
        if (_uiBusy || _closing) return;
        RememberProbeSettings(settings);
        await RunUiAsync(async () =>
        {
            // Work zero is about to change; the job confirmation must be given again.
            WorkZeroCheck.IsChecked = false;
            LastProbeResult = null;
            LastProbeResult = await Controller.ProbeZAsync(settings);
        });
    }

    /// <summary>Saved before anything moves, so a refused or failed probe can be retried with the same values.</summary>
    private void RememberProbeSettings(ZProbeSettings settings)
    {
        var probe = new ProbePreferences
        {
            PlateThicknessMm = settings.PlateThickness,
            MaxTravelMm = settings.MaxTravel,
            FeedMmPerMin = settings.FeedRate,
            RetractMm = settings.Retract
        };
        var saved = _preferences.Probe;
        if (saved.PlateThicknessMm == probe.PlateThicknessMm && saved.MaxTravelMm == probe.MaxTravelMm
            && saved.FeedMmPerMin == probe.FeedMmPerMin && saved.RetractMm == probe.RetractMm) return;
        _preferences.Probe = probe;
        SavePreferences();
    }
}
