using System.Text;
using System.Text.RegularExpressions;

namespace GenmitsuControl.Core;

public enum GCodeJobState { None, Preparing, Running, Pausing, Paused, Draining, Completed, Stopped, Failed }

/// <summary>Progress counts controller acknowledgements, not physical tool movement.</summary>
public sealed record GCodeJobSnapshot(GCodeJobState State, string FileName, int AcknowledgedLines,
    int TotalLines, int CurrentSourceLine, string Message)
{
    public bool IsActive => State is GCodeJobState.Preparing or GCodeJobState.Running or GCodeJobState.Pausing or GCodeJobState.Paused or GCodeJobState.Draining;
    public bool ControlPending { get; init; }
    public bool CanPause => !ControlPending && State is GCodeJobState.Running or GCodeJobState.Draining;
    public bool CanResume => !ControlPending && State == GCodeJobState.Paused;
    public double Progress => TotalLines == 0 ? 0 : (double)AcknowledgedLines / TotalLines;
}

public sealed partial class GrblController
{
    private GCodeJobSnapshot _job = new(GCodeJobState.None, "", 0, 0, 0, "Import a G-code file to begin.");
    private JobRun? _jobRun;
    private GCodeProgram? _jobProgram;

    private sealed class JobRun(long generation, CancellationToken sessionToken)
    {
        public long Generation { get; } = generation;
        public CancellationToken SessionToken { get; } = sessionToken;
        public bool HasDispatched { get; set; }
        public bool Draining { get; set; }
        public bool Resuming { get; set; }
        public bool PauseInProgress { get; set; }
    }

    public GCodeJobSnapshot Job { get { lock (_sync) return _job with { ControlPending = _jobRun is { PauseInProgress: true } or { Resuming: true } }; } }
    /// <summary>The actual run geometry, reparsed against the freshly verified work position.</summary>
    public GCodeProgram? JobProgram { get { lock (_sync) return _jobProgram; } }

    /// <summary>
    /// Exclusively owns command dispatch until the file is acknowledged AND a
    /// subsequent status confirms Idle. A failed or stopped job is never resumed.
    /// The caller can await this task while invoking the dedicated pause/stop APIs.
    /// </summary>
    public async Task StartJobAsync(GCodeProgram program, CancellationToken ct = default, AxisPosition? confirmedWorkPosition = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        JobRun run;
        CancellationToken session;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_connected || !_ready || _session is null) throw new InvalidOperationException("Connect and read the controller state first.");
            if (_busy || _terminating || _job.IsActive || _jog is not null)
                throw new InvalidOperationException("Finish or stop the current operation before starting a file.");
            run = new(_generation, _session.Token);
            _jobRun = run;
            _jobProgram = null;
            _busy = true;
            session = _session.Token;
            _job = new(GCodeJobState.Preparing, program.Name, 0, program.Lines.Count, 0, "Checking controller and work coordinates…");
            _message = _job.Message;
        }
        Changed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session, ct);
        try
        {
            await RequireStateAsync(linked.Token).ConfigureAwait(false);
            await ReadControllerAsync(linked.Token).ConfigureAwait(false);
            // G92 and tool length offsets must be zero: a G49 startup cancel must
            // not silently change the origin used for the preview.
            var parameters = await SendCommandAsync("$#", linked.Token).ConfigureAwait(false);
            await ReadCoordinatesAsync(linked.Token).ConfigureAwait(false);
            AxisPosition start;
            AxisPosition? rapidRates;
            GrblMotionSettings? motionSettings;
            lock (_sync)
            {
                RequireJobLocked(run);
                RequireJobStartLocked(parameters);
                start = _work!;
                if (confirmedWorkPosition is not null && !SamePosition(confirmedWorkPosition, start, PositionToleranceLocked()))
                    throw new InvalidOperationException("Work position changed after setup confirmation. Check work zero and tool again.");
                rapidRates = GCodeParser.GetRapidRates(_settings);
                motionSettings = GCodeParser.GetMotionSettings(_settings);
            }
            // Validation can cover millions of lines. Keep it cancellable and off the caller's
            // synchronization context; Stop/disconnect must remain responsive while preparing.
            var validated = program.CanReuseAt(start, rapidRates, motionSettings) ? program.WithVerifiedStart() :
                await Task.Run(() => GCodeParser.Parse(program.SourceText, program.Name, start,
                    linked.Token, rapidRates, motionSettings), linked.Token).ConfigureAwait(false);
            if (!validated.HasMotion || validated.Lines.Count == 0)
                throw new InvalidOperationException("The file does not contain a supported toolpath.");
            lock (_sync)
            {
                RequireJobLocked(run);
                CheckTravelLocked(validated.Min, validated.Max);
            }

            // Establish only modal state, never move or write offsets/settings.
            // File validation requires explicit units, distance mode, feed and
            // spindle speed; defaults cannot inherit an earlier console command.
            await SendCommandAsync("M5 M9 G21 G90 G17 G94 G54 G40 G49 G80 S0", linked.Token, job: run).ConfigureAwait(false);
            await RequestStatusAsync(linked.Token).ConfigureAwait(false);
            lock (_sync)
            {
                RequireJobLocked(run);
                if (_state != "Idle" || _work is null || _wco is null || _g54 is null || !SamePosition(_g54, _wco, PositionToleranceLocked()) || !SamePosition(start, _work, PositionToleranceLocked()))
                    throw new InvalidOperationException("The work position changed while preparing the job. Import and check the file again.");
                _jobProgram = validated;
                _job = _job with { State = GCodeJobState.Running, TotalLines = validated.Lines.Count, Message = "Running G-code…" };
                _message = _job.Message;
            }
            Changed();

            await StreamJobAsync(validated, run, linked.Token).ConfigureAwait(false);
            lock (_sync)
            {
                RequireJobLocked(run);
                run.Draining = true;
                if (_job.State == GCodeJobState.Running) _job = _job with { State = GCodeJobState.Draining };
                _job = _job with { Message = "All file lines accepted; waiting for movement to finish…" };
                _message = _job.Message;
            }
            Changed();
            // M5/M9 are planner-synchronized by GRBL. Do not use the ordinary
            // short command timeout while queued motion or feed hold is active.
            await SendCommandAsync("M5 M9", linked.Token, job: run).ConfigureAwait(false);
            while (true)
            {
                await RequestStatusAsync(linked.Token).ConfigureAwait(false);
                lock (_sync)
                {
                    RequireJobLocked(run);
                    if (_job.State == GCodeJobState.Draining && _state == "Idle")
                    {
                        _job = _job with { State = GCodeJobState.Completed, Message = "Job complete. Controller is Idle; spindle/laser and coolant are off." };
                        _jobRun = null;
                        _message = _job.Message;
                        break;
                    }
                }
            }
            WriteLog("Job complete after fresh Idle report.");
        }
        catch (Exception ex)
        {
            bool reset;
            lock (_sync)
            {
                reset = ReferenceEquals(_jobRun, run) && run.HasDispatched;
                if (ReferenceEquals(_jobRun, run) && _job.IsActive)
                {
                    _job = _job with { State = GCodeJobState.Failed, Message = $"Job incomplete: {ex.Message}" };
                    _message = _job.Message;
                }
            }
            if (reset && IsCurrent(run.Generation))
                await TerminateAsync($"Job aborted: {ex.Message}. Reconnect and check machine position before starting again.", true).ConfigureAwait(false);
            throw;
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_jobRun, run)) _jobRun = null;
                if (_generation == run.Generation) _busy = false;
            }
            Changed();
        }
    }

    public async Task PauseJobAsync(CancellationToken ct = default)
    {
        JobRun run;
        lock (_sync)
        {
            if (_jobRun is null || !_job.CanPause) throw new InvalidOperationException("There is no running job to pause.");
            run = _jobRun;
            run.PauseInProgress = true;
            _job = _job with { State = GCodeJobState.Pausing, Message = "Feed hold requested; waiting for the machine to stop…" };
            _message = _job.Message;
        }
        Changed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(run.SessionToken, ct);
        try
        {
            await WriteJobRealtimeAsync((byte)'!', run, linked.Token).ConfigureAwait(false);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await RequestStatusAsync(linked.Token).ConfigureAwait(false);
                lock (_sync)
                {
                    RequireJobLocked(run);
                    if (_state == "Hold:0")
                    {
                        _job = _job with { State = GCodeJobState.Paused, Message = "Paused. Resume continues the queued path; Stop aborts it. The spindle may remain on." };
                        _message = _job.Message;
                        Changed();
                        return;
                    }
                }
            }
            throw new TimeoutException("Feed hold did not reach Hold:0.");
        }
        catch
        {
            if (IsCurrent(run.Generation)) await TerminateAsync("Job pause could not be confirmed. Reset sent; reconnect and check the machine.", true).ConfigureAwait(false);
            throw;
        }
        finally { lock (_sync) run.PauseInProgress = false; Changed(); }
    }

    public async Task ResumeJobAsync(CancellationToken ct = default)
    {
        JobRun run;
        lock (_sync)
        {
            if (_jobRun is null || !_job.CanResume || _jobRun.Resuming || _jobRun.PauseInProgress) throw new InvalidOperationException("There is no confirmed paused job to resume.");
            run = _jobRun;
            run.Resuming = true;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(run.SessionToken, ct);
        try
        {
            await RequestStatusAsync(linked.Token).ConfigureAwait(false);
            await _writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                Task write;
                lock (_sync)
                {
                    RequireJobLocked(run);
                    if (_job.State != GCodeJobState.Paused || _state != "Hold:0")
                        throw new InvalidOperationException("Resume requires a fresh, completed Hold:0 report.");
                    linked.Token.ThrowIfCancellationRequested();
                    write = _transport.WriteAsync([(byte)'~'], linked.Token);
                }
                await write.ConfigureAwait(false);
            }
            finally { _writeGate.Release(); }
            WriteLog("> [Job resume / ~]");
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await RequestStatusAsync(linked.Token).ConfigureAwait(false);
                lock (_sync)
                {
                    RequireJobLocked(run);
                    if (_state is "Run" or "Idle")
                    {
                        _job = _job with { State = run.Draining ? GCodeJobState.Draining : GCodeJobState.Running, Message = "Running G-code…" };
                        _message = _job.Message;
                        return;
                    }
                }
            }
            throw new TimeoutException("The controller did not confirm job resume.");
        }
        catch
        {
            if (IsCurrent(run.Generation)) await TerminateAsync("Job resume could not be confirmed. Reset sent; reconnect and check the machine.", true).ConfigureAwait(false);
            throw;
        }
        finally { lock (_sync) run.Resuming = false; Changed(); }
    }

    public Task StopJobAsync(CancellationToken ct = default) =>
        TerminateAsync("Job stopped. Reconnect and verify position before starting again.", true, stopJob: true);

    private void CheckTravelLocked(AxisPosition min, AxisPosition max)
    {
        if (!_settings.TryGetValue(22, out double homing) || homing is not (0 or 1) ||
            _homingOriginAtSwitch && !_settings.ContainsKey(23))
            throw new InvalidOperationException("Cannot check travel without the GRBL homing configuration.");
        for (int i = 0; i < 3; ++i)
        {
            char axis = "XYZ"[i];
            if (!_settings.TryGetValue(130 + i, out double travel) || travel <= 0)
                throw new InvalidOperationException($"Cannot check {axis} travel. Verify GRBL setting ${130 + i}.");
            var low = AxisValue(min, axis) + AxisValue(_wco!, axis);
            var high = AxisValue(max, axis) + AxisValue(_wco!, axis);
            // Standard GRBL places homed axes in negative machine space. With
            // homing disabled a power-on origin is arbitrary; only span is known.
            // Only allow arithmetic roundoff here. Status-report resolution is
            // much larger and would admit genuinely out-of-travel endpoints.
            const double tolerance = 1e-9;
            bool positive = _homingOriginAtSwitch && (((int)_settings.GetValueOrDefault(23) & (1 << i)) != 0);
            bool outsideMachine = positive ? low < -tolerance || high > travel + tolerance : low < -travel - tolerance || high > tolerance;
            if (high - low > travel + tolerance || homing == 1 && outsideMachine)
                throw new InvalidOperationException($"Path exceeds configured {axis} travel (${130 + i} = {travel:0.###} mm). Check work zero and machine position.");
        }
    }

    private void RequireJobStartLocked(string[] parameters)
    {
        bool verified = !_modeSwitchIncomplete && _settings.TryGetValue(32, out var mode) && mode is 0 or 1 && ProfileMatchesLocked(mode == 1);
        if (_state != "Idle" || !_lastStatus.HasValue || DateTimeOffset.UtcNow - _lastStatus.Value >= TimeSpan.FromSeconds(2))
            throw new InvalidOperationException("Starting a job requires a fresh Idle report.");
        if (!verified) throw new InvalidOperationException("Verify the Milling or Laser profile before starting a file.");
        if (!_unitsKnown || _activeSystem != "G54" || _work is null || _machine is null || _g54 is null || _wco is null)
            throw new InvalidOperationException("Starting a job requires known G54 work coordinates. Refresh the controller first.");
        if (!OffsetsAreG54OnlyLocked(parameters))
            throw new InvalidOperationException("Clear temporary G92 and tool-length offsets before running a file. The job requires an unambiguous G54 origin.");
    }

    /// <summary>True when the $# lines show zero G92 and tool-length offsets and the reported WCO equals G54.</summary>
    private bool OffsetsAreG54OnlyLocked(string[] parameters)
    {
        var g92Line = parameters.FirstOrDefault(x => x.StartsWith("[G92:", StringComparison.Ordinal));
        var tloLine = parameters.FirstOrDefault(x => x.StartsWith("[TLO:", StringComparison.Ordinal));
        var g92 = g92Line is not null && g92Line.EndsWith(']') ? ParseAxesLocked(g92Line[5..^1]) : null;
        bool zeroTlo = tloLine is not null && tloLine.EndsWith(']') &&
            double.TryParse(tloLine[5..^1], System.Globalization.NumberStyles.Float, Invariant, out var tlo) && tlo == 0;
        return g92 is not null && g92.IsZero(ZeroTolerance) && zeroTlo &&
            _g54 is not null && _wco is not null && SamePosition(_g54, _wco, PositionToleranceLocked());
    }

    private void RequireJobLocked(JobRun run)
    {
        if (!_connected || !_ready || !ReferenceEquals(_jobRun, run) || run.Generation != _generation || !_job.IsActive)
            throw new OperationCanceledException("The job was stopped or invalidated. No further lines were queued.");
    }

    private async Task StreamJobAsync(GCodeProgram program, JobRun run, CancellationToken ct)
    {
        // Keep the normal send/response path on mills. Dense laser paths can
        // use a byte-counted window when the device advertises its RX capacity.
        int capacity;
        lock (_sync) capacity = SettingEqualsLocked(32, 1) ? _receiveCapacity : 0;
        bool linearFeed = false;
        var outstanding = new Queue<(PendingCommand Response, int SourceLine, int Bytes)>();
        int occupied = 0;
        void Accepted(int sourceLine)
        {
            lock (_sync)
            {
                RequireJobLocked(run);
                _job = _job with { AcknowledgedLines = _job.AcknowledgedLines + 1, CurrentSourceLine = sourceLine };
            }
            Changed();
        }
        async Task Receive()
        {
            var first = outstanding.Dequeue();
            await WaitForJobAcknowledgementAsync(first.Response, run, ct).ConfigureAwait(false);
            occupied -= first.Bytes;
            Accepted(first.SourceLine);
        }
        foreach (var line in program.Lines)
        {
            ct.ThrowIfCancellationRequested();
            string command = line.Command;
            int bytes = command.Length + 1; // Parser emits ASCII, sender appends LF.
            // Tool, dwell, modal and program-end blocks remain synchronization
            // boundaries. Only verified linear laser blocks can share the window.
            bool buffer = bytes <= capacity && (linearFeed || command.StartsWith('G')) &&
                BufferedLaserLine.IsMatch(command) && command.AsSpan().IndexOfAny('X', 'Y', 'Z') >= 0;
            linearFeed = buffer;
            while (outstanding.Count > 0 && (!buffer || occupied + bytes > capacity || outstanding.Peek().Response.Completion.Task.IsCompleted))
                await Receive().ConfigureAwait(false);
            if (!buffer)
            {
                lock (_sync) { RequireJobLocked(run); _job = _job with { CurrentSourceLine = line.SourceLine }; }
                await SendCommandAsync(command, ct, job: run).ConfigureAwait(false);
                Accepted(line.SourceLine);
            }
            else
            {
                var response = new PendingCommand(command, line.SourceLine);
                await WriteJobCommandAsync(command, run, ct, response).ConfigureAwait(false);
                outstanding.Enqueue((response, line.SourceLine, bytes));
                occupied += bytes;
            }
        }
        while (outstanding.Count > 0) await Receive().ConfigureAwait(false);
    }

    private static readonly Regex BufferedLaserLine = new(@"^(?:G0?1)?(?:[XYZFS][-+]?(?:\d+(?:\.\d*)?|\.\d+))+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly Queue<PendingCommand> _streamResponses = new();

    private async Task WriteJobCommandAsync(string command, JobRun run, CancellationToken ct, PendingCommand? response = null)
    {
        while (true)
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Task? write = null;
                lock (_sync)
                {
                    RequireJobLocked(run);
                    if (_job.State is not (GCodeJobState.Pausing or GCodeJobState.Paused))
                    {
                        if (_state is not ("Idle" or "Run"))
                            throw new InvalidOperationException($"Job dispatch requires Idle or Run; controller is {_state}.");
                        ct.ThrowIfCancellationRequested();
                        if (response is not null) _streamResponses.Enqueue(response);
                        run.HasDispatched = true;
                        write = _transport.WriteAsync(Encoding.ASCII.GetBytes(command + "\n"), ct);
                    }
                }
                if (write is not null)
                {
                    await write.ConfigureAwait(false);
                    if (response is not null) WriteLog($"> {command}");
                    return;
                }
            }
            finally { _writeGate.Release(); }
            await Task.Delay(30, ct).ConfigureAwait(false);
        }
    }

    private async Task WriteJobRealtimeAsync(byte value, JobRun run, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Task write;
            lock (_sync)
            {
                RequireJobLocked(run);
                ct.ThrowIfCancellationRequested();
                write = _transport.WriteAsync([value], ct);
            }
            await write.ConfigureAwait(false);
            WriteLog("> [Job feed hold / !]");
        }
        finally { _writeGate.Release(); }
    }

    private async Task<string[]> WaitForJobAcknowledgementAsync(PendingCommand pending, JobRun run, CancellationToken ct)
    {
        if (pending.Completion.Task.IsCompleted) return await pending.Completion.Task.ConfigureAwait(false);
        // Planner-full, synchronization commands and feed hold can legitimately
        // delay 'ok' indefinitely. The independent status poll remains a liveness
        // watchdog. An unacknowledged command at Idle still times out and closes
        // the session, preventing its late unnumbered 'ok' from acknowledging a
        // different command. A dwell may report Idle, so budget its explicit P.
        double dwellSeconds = 0;
        var words = Regex.Matches(pending.Command.ToUpperInvariant(), @"([A-Z])([-+]?(?:\d+(?:\.\d*)?|\.\d+))");
        if (words.Any(w => w.Groups[1].Value == "G" && double.TryParse(w.Groups[2].Value, System.Globalization.NumberStyles.Float, Invariant, out var g) && g == 4))
        {
            var p = words.FirstOrDefault(w => w.Groups[1].Value == "P");
            if (p is not null) double.TryParse(p.Groups[2].Value, System.Globalization.NumberStyles.Float, Invariant, out dwellSeconds);
        }
        var allowedIdle = _commandTimeout + TimeSpan.FromSeconds(Math.Max(0, dwellSeconds));
        var idleSince = DateTimeOffset.UtcNow;
        while (!pending.Completion.Task.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            lock (_sync)
            {
                RequireJobLocked(run);
                if (_state == "Run" || _state.StartsWith("Hold", StringComparison.Ordinal) || _job.State is GCodeJobState.Pausing or GCodeJobState.Paused)
                    idleSince = DateTimeOffset.UtcNow;
            }
            if (DateTimeOffset.UtcNow - idleSince > allowedIdle) throw new TimeoutException("The job command did not receive an acknowledgement while Idle.");
            await Task.WhenAny(pending.Completion.Task, Task.Delay(30, ct)).ConfigureAwait(false);
        }
        return await pending.Completion.Task.ConfigureAwait(false);
    }

    private bool FailActiveJobLocked(string message)
    {
        if (_jobRun is null || !_job.IsActive) return false;
        _job = _job with { State = GCodeJobState.Failed, Message = message };
        return true;
    }

    private bool ValidateJobStatusLocked()
    {
        if (_jobRun is null || !_job.IsActive) return false;
        if (_state is not ("Idle" or "Run" or "Hold:0" or "Hold:1"))
            return FailActiveJobLocked($"Job interrupted by controller state {_state}.");
        if (_job.State == GCodeJobState.Paused && !_jobRun.Resuming && _state is "Idle" or "Run")
            return FailActiveJobLocked("The controller left feed hold without an explicit job resume.");
        if (_state is "Hold:0" or "Hold:1" && _job.State is GCodeJobState.Running or GCodeJobState.Draining)
            _job = _job with { State = _state == "Hold:0" ? GCodeJobState.Paused : GCodeJobState.Pausing, Message = "Controller feed hold. Resume explicitly when Hold:0 is confirmed." };
        else if (_state == "Hold:0" && _job.State == GCodeJobState.Pausing)
            _job = _job with { State = GCodeJobState.Paused };
        return false;
    }
}
