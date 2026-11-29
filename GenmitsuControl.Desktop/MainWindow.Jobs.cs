using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using GenmitsuControl.Core;
using Microsoft.Win32;

namespace GenmitsuControl.Desktop;

public partial class MainWindow
{
    private GCodeProgram? _program;
    private GCodeProgram? _runProgram;
    private GCodeProgram? _displayedRunProgram;
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _previewClock = new();
    private static readonly double[] PreviewSpeeds = { .25, .5, 1, 2, 4, 8, 16, 32, 64, 128 };
    private static readonly string[] PreviewSpeedLabels = { "1/4x", "1/2x", "1x", "2x", "4x", "8x", "16x", "32x", "64x", "128x" };
    private int _previewSpeedIndex = 2;
    private readonly Stopwatch _jobClock = new();
    private bool _importing, _jobControlPending, _jobWasActive;
    private string? _jobImportError, _confirmedSetup;
    private GrblController? _confirmationController;
    private AxisPosition? _confirmedWorkPosition;
    private CancellationTokenSource? _jobImportCancellation;
    private CancellationTokenSource? _estimateCancellation;
    private (GCodeProgram Program, AxisPosition? Rates, GrblMotionSettings? Limits)? _estimateRequest;

    private void InitializeJobWorkspace()
    {
        _previewTimer.Tick += (_, _) =>
        {
            var elapsed = _previewClock.Elapsed;
            _previewClock.Restart();
            AdvancePreview(elapsed);
        };
    }

    private async void ImportJob_Click(object sender, RoutedEventArgs e)
    {
        if (_importing) { CancelJobImport(); return; }
        if (!CanImportJob) return;
        var dialog = new OpenFileDialog
        {
            Title = "Import G-code", CheckFileExists = true, Multiselect = false,
            Filter = "G-code (*.nc;*.gcode;*.tap;*.ngc)|*.nc;*.gcode;*.tap;*.ngc|Text files (*.txt)|*.txt|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) == true) await ImportJobFileAsync(dialog.FileName);
    }

    private bool CanImportJob => !_closing && !_importing && !_uiBusy && _controller?.Job.IsActive != true;

    private async Task ImportJobFileAsync(string path)
    {
        if (!CanImportJob) return;
        await LoadJobAsync(async () =>
        {
            // Reject before allocating a large file; the parser also enforces
            // character, source-line, command-length and geometry limits.
            if (new FileInfo(path).Length > GCodeParser.MaximumFileCharacters)
                throw new FormatException($"G-code files must be no larger than {GCodeParser.MaximumFileCharacters / (1024 * 1024)} MB.");
            return (await File.ReadAllTextAsync(path, _jobImportCancellation?.Token ?? default), Path.GetFileName(path));
        });
    }

    private async Task LoadJobAsync(Func<Task<(string Text, string Name)>> read)
    {
        if (!CanImportJob) return;
        using var cancellation = new CancellationTokenSource();
        _jobImportCancellation = cancellation;
        _importing = true;
        _jobImportError = null;
        _localError = null;
        StopPreview();
        WorkZeroCheck.IsChecked = false;
        RenderJobState();
        try
        {
            var input = await read();
            // Import is anchored to a neutral origin. Before running it is
            // rebuilt from the actual reported work position.
            var settings = _controller?.Snapshot is { Connected: true } snapshot ? snapshot.Settings : null;
            var rates = settings is null ? null : GCodeParser.GetRapidRates(settings);
            var limits = settings is null ? null : GCodeParser.GetMotionSettings(settings);
            var parsed = await Task.Run(() => GCodeParser.Parse(input.Text, input.Name,
                cancellationToken: cancellation.Token, rapidRates: rates, motionSettings: limits), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!parsed.HasMotion) throw new FormatException("The file contains no supported toolpath moves.");
            if (_closing) return;
            _program = parsed;
            _runProgram = _displayedRunProgram = null;
            _previewSpeedIndex = 2;
            _jobClock.Reset();
            JobViewer.SetProgram(parsed);
            PreviewSlider.Value = 0;
            JobViewer.SetProgress(0);
            AppendLog($"[Job] {parsed.Name} loaded · {parsed.Lines.Count:N0} commands. Preview only; no movement commanded.");
            if (parsed.RequiresInitialToolSetup)
                AppendLog($"[Job] Initial M6 handled as manual setup: install tool T{parsed.ToolNumber} before starting. M6 will not be sent to the controller.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            AppendLog("[Job] Import canceled.");
        }
        catch (Exception ex)
        {
            _jobImportError = ex.Message;
            AppendLog("[Job] Import failed: " + ex.Message);
        }
        finally
        {
            _jobImportCancellation = null;
            _importing = false;
            if (!_closing) RenderJobState();
        }
    }

    private void CancelJobImport() => _jobImportCancellation?.Cancel();

    private void CloseJob_Click(object sender, RoutedEventArgs e) => UnloadJob();

    /// <summary>
    /// Returns the job panel and viewer to the empty workspace. Only the loaded toolpath is
    /// discarded: no controller command is sent and the machine state is unchanged.
    /// </summary>
    internal void UnloadJob()
    {
        // Same gate as importing: never while a file is being read, the UI is busy or a job is active.
        if (_program is null || !CanImportJob) return;
        string name = _program.Name;
        StopPreview();
        _estimateCancellation?.Cancel();
        _program = _runProgram = _displayedRunProgram = null;
        JobViewer.SetProgram(null);
        JobViewer.SetToolPosition(null);
        PreviewSlider.Value = 0;
        _previewSpeedIndex = 2;
        _jobClock.Reset();
        _jobImportError = null;
        WorkZeroCheck.IsChecked = false;
        AppendLog($"[Job] {name} closed. No machine command sent.");
        RenderJobState();
    }

    private async void DemoJob_Click(object sender, RoutedEventArgs e) =>
        await LoadJobAsync(() => Task.FromResult((ExampleProgram(), "pocket-example.nc")));

    // No spindle command is included in the example. Loading it is offline;
    // pressing Start remains an explicit motion action on the selected device.
    private static string ExampleProgram()
    {
        var text = new StringBuilder("(MillBeam pocket toolpath example - output stays off)\nG21 G90 G17 G94 G54\nM5\nG0 Z5\nG0 X10 Y10\n");
        for (int depth = 1; depth <= 3; depth++)
        {
            text.AppendLine($"G1 Z-{depth * 2} F180");
            for (int inset = 0; inset < 5; inset++)
            {
                int low = 10 + inset * 3, right = 110 - inset * 3, top = 70 - inset * 3;
                text.AppendLine($"G1 X{low} Y{low} F600");
                text.AppendLine($"G1 X{right} Y{low}");
                text.AppendLine($"G1 X{right} Y{top}");
                text.AppendLine($"G1 X{low} Y{top}");
                text.AppendLine($"G1 X{low} Y{low}");
            }
            text.AppendLine("G0 Z5\nG0 X10 Y10");
        }
        text.AppendLine("M5\nM30");
        return text.ToString();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = CanImportJob && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (CanImportJob && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths)
            await ImportJobFileAsync(paths[0]);
    }

    private async void StartJob_Click(object sender, RoutedEventArgs e)
    {
        if (_program is null || !StartJobButton.IsEnabled || _controller is null) return;
        var controller = _controller;
        var program = _program;
        StopPreview();
        await RunUiAsync(async () =>
        {
            // The controller validates once in the background against fresh coordinates.
            // RenderJobState adopts its exact run geometry when preparation finishes.
            var execution = controller.StartJobAsync(program, confirmedWorkPosition: _confirmedWorkPosition);
            if (controller.Job.IsActive && !execution.IsFaulted)
            {
                _runProgram = program;
                _displayedRunProgram = null;
                _jobClock.Restart();
            }
            try { await execution; }
            finally
            {
                _jobClock.Stop();
                WorkZeroCheck.IsChecked = false;
                RenderJobState();
            }
        });
    }

    private async void PauseJob_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null || _jobControlPending || !PauseJobButton.IsEnabled) return;
        _jobControlPending = true;
        RenderJobState();
        try
        {
            if (_controller.Job.CanResume) await _controller.ResumeJobAsync();
            else await _controller.PauseJobAsync();
        }
        catch (Exception ex) { ShowError(ex); }
        finally { _jobControlPending = false; RenderJobState(); }
    }

    private async void StopJob_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null || !_controller.Job.IsActive) return;
        try { await _controller.StopJobAsync(); }
        catch (Exception ex) { ShowError(ex); }
        finally { RenderState(); }
    }

    private void WorkZero_Changed(object sender, RoutedEventArgs e)
    {
        if (StartJobButton is null) return;
        if (WorkZeroCheck.IsChecked == true)
        {
            _jobImportError = null;
            _confirmedSetup = SetupFingerprint(_controller?.Snapshot);
            _confirmationController = _controller;
            _confirmedWorkPosition = _controller?.Snapshot.WorkPosition;
        }
        RenderJobState();
    }

    private static string? SetupFingerprint(ControllerSnapshot? s) => s?.Connected == true
        ? FormattableString.Invariant($"{s.Mode}|{s.ActiveCoordinateSystem}|{s.G54Offset?.X:R},{s.G54Offset?.Y:R},{s.G54Offset?.Z:R}|{s.WorkPosition?.X:R},{s.WorkPosition?.Y:R},{s.WorkPosition?.Z:R}") : null;

    private void RenderJobState() => RenderJobState(_controller?.Snapshot);

    private void RenderJobState(ControllerSnapshot? s)
    {
        if (StartJobButton is null) return;
        var job = _controller?.Job;
        bool active = job?.IsActive == true;
        RefreshPreviewEstimate(s, active);
        if (_runProgram is not null && _controller?.JobProgram is { } actualProgram && !ReferenceEquals(actualProgram, _displayedRunProgram))
        {
            if (!ReferenceEquals(_program, actualProgram)) JobViewer.SetProgram(actualProgram);
            _program = _runProgram = _displayedRunProgram = actualProgram;
        }
        bool thisJob = _program is not null && ReferenceEquals(_program, _runProgram) && job is not null && job.State != GCodeJobState.None;
        if (WorkZeroCheck.IsChecked == true && (!ReferenceEquals(_confirmationController, _controller)
            || _confirmedSetup != SetupFingerprint(s) || s?.Connected != true || s?.ModeVerified != true))
            WorkZeroCheck.IsChecked = false;
        if (_jobWasActive && !active) { _jobClock.Stop(); WorkZeroCheck.IsChecked = false; }
        _jobWasActive = active;
        bool ready = _program is not null && s?.CanMutate == true && s.ModeVerified
            && s.ActiveCoordinateSystem == "G54" && s.WorkPosition is not null && !_uiBusy && !_importing;
        ImportJobButton.Content = _importing ? "Cancel import" : "Import G-code";
        ImportJobButton.IsEnabled = !_closing && (_importing || CanImportJob);
        DemoJobButton.IsEnabled = CanImportJob;
        CloseJobButton.IsEnabled = _program is not null && CanImportJob;
        WorkZeroCheck.IsEnabled = ready && !active;
        bool manualToolSetup = _program?.RequiresInitialToolSetup == true;
        WorkZeroCheck.Content = manualToolSetup ? $"Work zero & T{_program!.ToolNumber} installed" : "Work zero & tool checked";
        WorkZeroCheck.ToolTip = manualToolSetup
            ? $"Install tool T{_program!.ToolNumber} manually, then confirm the current G54 work zero and clear travel path before starting."
            : "Confirm the current G54 work zero, tool, and clear travel path before starting this file.";
        StartJobButton.IsEnabled = ready && WorkZeroCheck.IsChecked == true && !active;
        PauseJobButton.IsEnabled = active && !_jobControlPending && (job!.CanPause || job.CanResume);
        PauseJobButton.Content = job?.CanResume == true ? "Resume" : job?.State == GCodeJobState.Pausing ? "Pausing…" : "Pause";
        StopJobButton.IsEnabled = active && s?.Connected == true;
        PreviewPlayButton.IsEnabled = PreviewSlider.IsEnabled = _program is not null && !active && !_importing;
        RenderPreviewControls();
        JobViewer.DisplayInches = _displayInches;
        if (active) JobViewer.SetToolPosition(s?.WorkPosition);
        JobFileName.Text = _program?.Name ?? "No file loaded";
        JobFileName.ToolTip = _program?.Name;
        JobFileSummary.Text = _program is null ? ".nc · .gcode · .tap · .ngc" : $"{_program.Lines.Count:N0} commands · G54";
        if (_program is { } p)
        {
            double unit = _displayInches ? 25.4 : 1;
            string bounds = string.Create(CultureInfo.CurrentCulture, $"{(p.Max.X - p.Min.X) / unit:0.##} × {(p.Max.Y - p.Min.Y) / unit:0.##} × {(p.Max.Z - p.Min.Z) / unit:0.##} {UnitSymbol}");
            JobDetails.Text = $"Path bounds: {bounds}\nEstimated: {Duration(p.EstimatedDuration)}\nUnits: {(p.UsesInches ? "includes inches (G20)" : "millimeters (G21)")}"
                + (p.ToolNumber is int tool ? $"\nTool: T{tool}" + (p.RequiresInitialToolSetup ? " (manual setup)" : "") : "")
                + (p.MotionSettings is not null ? p.RapidRates is not null
                    ? "\nUses controller acceleration, cornering and axis rates at 100% override."
                    : "\nUses controller acceleration and cornering. Rapid estimate: 1,000 mm/min."
                    : p.RapidRates is null ? "\nConstant-speed estimate. Offline rapid: 1,000 mm/min."
                    : "\nUses controller rapid rates. Acceleration settings unavailable.")
                + (p.RequiresStartPosition ? "\nOffline preview assumes a 0,0,0 start. Actual work position is applied before running." : "");
        }
        else JobDetails.Text = "Import a file to inspect its toolpath.";
        JobStateText.Text = _importing ? "Reading file…" : _jobImportError is not null ? "Import failed" : thisJob
            ? job!.State switch
            {
                GCodeJobState.Preparing => "Preparing…", GCodeJobState.Running => "Running",
                GCodeJobState.Pausing => "Pausing…", GCodeJobState.Paused => "Paused",
                GCodeJobState.Draining => "Finishing motion…", GCodeJobState.Completed => "Complete",
                GCodeJobState.Stopped => "Job stopped", GCodeJobState.Failed => "Job failed", _ => "File loaded"
            }
            : _program is null ? "Import a file to begin" : ready && WorkZeroCheck.IsChecked == true ? "Ready to run" : "File loaded";
        JobStateText.Foreground = Brush(_jobImportError is not null || thisJob && job!.State == GCodeJobState.Failed ? "#9B2E3C" : "#087E88");
        JobMessageText.Text = _jobImportError ?? (thisJob ? job!.Message : _program is null
            ? "You can preview files without connecting a machine."
            : s?.Connected != true ? (manualToolSetup ? $"Install tool T{_program.ToolNumber} before starting. " : "") + "Connect a controller or the simulator to run."
            : !ready ? "Wait for Idle with verified mode and G54 work coordinates."
            : WorkZeroCheck.IsChecked != true ? manualToolSetup
                ? $"Install tool T{_program.ToolNumber}, then check the work zero and travel path."
                : "Check the work zero, tool, and travel path before starting."
            : "Start sends this file to the connected controller.");
        if (ready && !active && _jobImportError is null && s!.Settings.TryGetValue(22, out var homing) && homing == 0)
        {
            const string travel = "Homing is off. Only path size is checked. Verify remaining travel from the start.";
            JobMessageText.Text = (manualToolSetup ? $"Install tool T{_program!.ToolNumber}. " : "") + travel;
            WorkZeroCheck.ToolTip += " " + travel;
        }
        JobMessageText.ToolTip = JobMessageText.Text;
        double progress = thisJob ? job!.Progress : 0;
        JobProgressBar.Value = progress * 100;
        JobProgressText.Text = $"{progress * 100:0}%";
        JobProgressBar.ToolTip = "Commands accepted by GRBL. Completion waits for the machine to report Idle.";
        JobLineText.Text = thisJob ? $"{job!.AcknowledgedLines:N0} / {job.TotalLines:N0} accepted · line {job.CurrentSourceLine:N0}" : "No commands sent";
        JobElapsedText.Text = "Elapsed  " + Duration(_jobClock.Elapsed);
        FitLayout();
    }

    private async void RefreshPreviewEstimate(ControllerSnapshot? snapshot, bool active)
    {
        if (_closing || _importing || active || _program is null || snapshot?.Connected != true)
        {
            _estimateCancellation?.Cancel();
            _estimateRequest = null;
            return;
        }
        if (!snapshot.CanMutate) return;
        var program = _program;
        var rates = GCodeParser.GetRapidRates(snapshot.Settings);
        var limits = GCodeParser.GetMotionSettings(snapshot.Settings);
        if (rates == program.RapidRates && limits == program.MotionSettings)
        {
            _estimateCancellation?.Cancel();
            _estimateRequest = null;
            return;
        }
        var request = (program, rates, limits);
        if (_estimateRequest == request) return;
        _estimateCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _estimateCancellation = cancellation;
        _estimateRequest = request;
        try
        {
            var retimed = await Task.Run(() => GCodeParser.Retime(program, rates, limits, cancellation.Token), cancellation.Token);
            if (cancellation.IsCancellationRequested || _closing || !ReferenceEquals(program, _program) || _controller?.Job.IsActive == true) return;
            if (ReferenceEquals(program, _runProgram)) _runProgram = retimed;
            _program = retimed;
            JobViewer.SetProgram(retimed);
            JobViewer.SetProgress(PreviewSlider.Value);
            RenderJobState();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { if (!cancellation.IsCancellationRequested) AppendLog("[Job] Preview estimate: " + ex.Message); }
        finally { if (ReferenceEquals(_estimateCancellation, cancellation)) _estimateCancellation = null; }
    }

    private static string Duration(TimeSpan value) => value.TotalHours >= 1
        ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}" : $"{(int)value.TotalMinutes:00}:{value.Seconds:00}";

    private void PreviewSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (JobViewer is null || _controller?.Job.IsActive == true) return;
        if (_previewTimer.IsEnabled) _previewClock.Restart();
        JobViewer.SetToolPosition(null);
        JobViewer.SetProgress(e.NewValue);
        if (PreviewSlider is not null) UpdatePreviewPositionTip();
    }
    private void PreviewPlay_Click(object sender, RoutedEventArgs e)
    {
        if (_program is null || _controller?.Job.IsActive == true) return;
        if (_previewTimer.IsEnabled) { StopPreview(); return; }
        if (PreviewSlider.Value >= 1) PreviewSlider.Value = 0;
        _previewClock.Restart();
        _previewTimer.Start();
        PreviewPlayButton.Content = "Ⅱ";
        System.Windows.Automation.AutomationProperties.SetName(PreviewPlayButton, "Pause toolpath preview");
    }
    private void StopPreview()
    {
        _previewTimer.Stop();
        _previewClock.Reset();
        if (PreviewPlayButton is not null)
        {
            PreviewPlayButton.Content = "▶";
            System.Windows.Automation.AutomationProperties.SetName(PreviewPlayButton, "Play toolpath preview");
        }
    }

    private void AdvancePreview(TimeSpan elapsed)
    {
        if (_program is null || _controller?.Job.IsActive == true) { StopPreview(); return; }
        // Use measured elapsed time, so a busy render does not slow the timeline.
        // Only the preview marker changes; machine feeds and the estimate stay fixed.
        var duration = _program.EstimatedDuration.TotalSeconds;
        PreviewSlider.Value = duration <= 0 ? 1 : Math.Min(1,
            PreviewSlider.Value + Math.Max(0, elapsed.TotalSeconds) * PreviewSpeeds[_previewSpeedIndex] / duration);
        if (PreviewSlider.Value >= 1) StopPreview();
    }

    private void PreviewSlower_Click(object sender, RoutedEventArgs e) => ChangePreviewSpeed(-1);
    private void PreviewFaster_Click(object sender, RoutedEventArgs e) => ChangePreviewSpeed(1);
    private void ChangePreviewSpeed(int change)
    {
        if (!PreviewSlider.IsEnabled) return;
        if (_previewTimer.IsEnabled)
        {
            var elapsed = _previewClock.Elapsed;
            _previewClock.Restart();
            AdvancePreview(elapsed);
        }
        _previewSpeedIndex = Math.Clamp(_previewSpeedIndex + change, 0, PreviewSpeeds.Length - 1);
        RenderPreviewControls();
    }

    private void PreviewStart_Click(object sender, RoutedEventArgs e)
    {
        if (PreviewSlider.IsEnabled) PreviewSlider.Value = 0;
    }
    private void PreviewEnd_Click(object sender, RoutedEventArgs e)
    {
        if (!PreviewSlider.IsEnabled) return;
        PreviewSlider.Value = 1;
        StopPreview();
    }

    private void RenderPreviewControls()
    {
        bool enabled = PreviewSlider.IsEnabled;
        PreviewSlowerButton.IsEnabled = enabled && _previewSpeedIndex > 0;
        PreviewFasterButton.IsEnabled = enabled && _previewSpeedIndex < PreviewSpeeds.Length - 1;
        PreviewStartButton.IsEnabled = PreviewEndButton.IsEnabled = enabled;
        PreviewSpeedText.Text = PreviewSpeedLabels[_previewSpeedIndex];
        PreviewTimeText.Text = _program is null ? "Est. —" : "Est. " + FriendlyDuration(_program.EstimatedDuration);
        UpdatePreviewPositionTip();
    }

    private void UpdatePreviewPositionTip() => PreviewSlider.ToolTip = _program is null ? "Toolpath preview position"
        : $"{Duration(TimeSpan.FromSeconds(_program.EstimatedDuration.TotalSeconds * PreviewSlider.Value))} / {Duration(_program.EstimatedDuration)}";

    private static string FriendlyDuration(TimeSpan value)
    {
        var seconds = Math.Max(1L, (long)Math.Ceiling(value.TotalSeconds));
        var minutes = (seconds + 59) / 60;
        return seconds >= 3600 ? $"{minutes / 60}h {minutes % 60:0}m"
            : seconds >= 60 ? $"{seconds / 60}m {seconds % 60:00}s" : $"{seconds}s";
    }
    private void Console_ExpandedChanged(object sender, RoutedEventArgs e)
    { if (IsLoaded) Dispatcher.BeginInvoke(new Action(FitLayout)); }
}
