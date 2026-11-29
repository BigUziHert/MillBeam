using System.Runtime.ExceptionServices;

namespace GenmitsuControl.Core;

public sealed partial class GrblController
{
    // The UI confirms a held key or button about every 100 ms. A gap this long
    // means the application stopped responding, so the jog is stopped.
    private const long ContinuousJogHeartbeatMilliseconds = 750;
    // With homing enabled, travel is kept this far from each machine boundary.
    private const double ContinuousJogLimitMargin = 0.5;
    // GRBL accumulates incremental jog targets in single precision floats.
    private const double ContinuousJogPathAllowance = 0.001;
    // One Idle report may answer a status request sent before the latest
    // segment; only repeated Idle reports short of the target mean that the
    // controller itself flushed the jog.
    private const int ContinuousJogIdleShortReports = 3;
    private const string ContinuousJogHeartbeatMessage = "Continuous jog stopped: the application stopped confirming the held key/button.";
    // Threads: the UI calls KeepContinuousJogAlive/StopContinuousJogAsync/CancelJogAsync, the
    // operation streams segments and requests every status report (the poll loop pauses while a
    // hold is active), and OnLine completes responses and status. All hold state is under _sync.
    // A release sets the flag under _sync before its 0x85; WriteBytesAsync re-checks the flag
    // under _sync as it starts a segment write, so no segment follows a release. Segments go one
    // at a time, each awaiting its response, so at most one can be parsed after a cancel, and the
    // stop sequence cancels again for it. A disconnect or reset clears the hold with the session;
    // GRBL then runs out at most the bounded lead.
    private ContinuousJog? _continuousJog;

    private enum ContinuousJogStop { None, Released, Heartbeat, Limit }

    /// <summary>Session-only hold state. Every member is read and written under _sync.</summary>
    private sealed class ContinuousJog(long generation)
    {
        public long Generation { get; } = generation;
        public long Heartbeat { get; set; } = Environment.TickCount64;
        public bool StopRequested { get; set; }
        public ContinuousJogStop Reason { get; set; }
        /// <summary>A 0x85 for this stop has been written, or its writer owns it.</summary>
        public bool CancelClaimed { get; set; }
        public bool SegmentInFlight { get; set; }
        /// <summary>A segment was in flight when the claimed 0x85 was requested, so GRBL may parse it after that cancel.</summary>
        public bool LateSegmentPossible { get; set; }
    }

    /// <summary>
    /// Start, direction signs, unit vector u, per-axis machine bound, full segment magnitude per moving
    /// axis (every moving axis has |u| = Share), lead and path tolerance in millimetres; the time
    /// GRBL needs to decelerate from the jog speed.
    /// </summary>
    private sealed record ContinuousJogPlan(AxisPosition Start, AxisPosition Direction, AxisPosition Unit, double Share,
        AxisPosition Bound, double Step, double Lead, AxisPosition Tolerance, TimeSpan StoppingTime);

    private sealed class ContinuousJogStoppedException() : InvalidOperationException("The continuous jog is stopping; the segment was not sent.");

    /// <summary>
    /// Hold-to-jog. Streams short incremental <c>$J=G91 G21</c> segments along the unit vector of
    /// the given directions (each -1, 0 or 1) at <paramref name="feed"/> mm/min path speed, as for
    /// diagonal jogs, until <see cref="StopContinuousJogAsync"/> or <see cref="CancelJogAsync"/>, the
    /// travel limit, a controller error, or a missed <see cref="KeepContinuousJogAlive"/> heartbeat.
    /// GRBL never holds more than a bounded lead (about half a second of travel plus the stopping
    /// distance), so the machine stops by itself if the application hangs or the link is lost. The
    /// task completes after the motion has stopped and a fresh Idle report confirms it. Cancelling
    /// <paramref name="ct"/> requests the same stop as StopContinuousJogAsync.
    /// </summary>
    public Task ContinuousJogAsync(int xDirection, int yDirection, int zDirection, double feed, CancellationToken ct = default)
    {
        if (xDirection is < -1 or > 1) throw new ArgumentOutOfRangeException(nameof(xDirection), "Each jog direction must be -1, 0 or 1.");
        if (yDirection is < -1 or > 1) throw new ArgumentOutOfRangeException(nameof(yDirection), "Each jog direction must be -1, 0 or 1.");
        if (zDirection is < -1 or > 1) throw new ArgumentOutOfRangeException(nameof(zDirection), "Each jog direction must be -1, 0 or 1.");
        if (xDirection == 0 && yDirection == 0 && zDirection == 0) throw new ArgumentException("At least one jog axis must have a direction.");
        // Written this way the comparison also rejects NaN.
        if (!(feed >= 1 && feed <= 100000)) throw new ArgumentOutOfRangeException(nameof(feed), "Continuous jog feed must be between 1 and 100,000 mm/min.");
        ct.ThrowIfCancellationRequested();
        // Track exactly the feed sent on the wire.
        double sentFeed = double.Parse(feed.ToString("0.###", Invariant), Invariant);
        var direction = new AxisPosition(xDirection, yDirection, zDirection);
        ContinuousJog? hold = null;
        // The caller's token is a release request, not an abort: the operation itself only
        // ends with the session, so the stop sequence always runs while connected.
        return RunOperationAsync("Continuous jog", token => RunContinuousJogAsync(hold!, direction, sentFeed, token, ct),
            CancellationToken.None, startedLocked: () => _continuousJog = hold = new ContinuousJog(_generation));
    }

    /// <summary>Confirm that the key or button holding a continuous jog is still held. Thread-safe; does nothing when no continuous jog is active.</summary>
    public void KeepContinuousJogAlive()
    {
        lock (_sync)
            if (_continuousJog is { StopRequested: false } hold) hold.Heartbeat = Environment.TickCount64;
    }

    /// <summary>
    /// Release a continuous jog: no further segment is sent and GRBL's jog cancel (0x85) is written
    /// now. Idempotent, and safe when nothing is jogging. The <see cref="ContinuousJogAsync"/> task
    /// completes once the controller reports Idle.
    /// </summary>
    public async Task StopContinuousJogAsync()
    {
        long generation;
        CancellationToken session;
        lock (_sync)
        {
            if (_continuousJog is not { } hold || !_connected || _session is null) return;
            // Setting the flag under _sync is the linearization point: a segment that has not
            // reached the transport by now never will (see WriteBytesAsync).
            if (!RequestContinuousJogStopLocked(hold, ContinuousJogStop.Released, claimCancel: true)) return;
            generation = _generation;
            session = _session.Token;
            _message = "Stopping continuous jog…";
        }
        Changed();
        WriteLog("> [Continuous jog cancel 0x85]");
        try { await WriteBytesAsync([0x85], session).ConfigureAwait(false); }
        // Stop or disconnect ended the session; the stream ends with it and its lead is bounded.
        catch (OperationCanceledException) when (!IsCurrent(generation)) { }
        catch (Exception ex)
        {
            if (IsCurrent(generation)) await TerminateAsync(ContinuousJogCancelFailure(ex), false).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Set the stop flag (first reason wins). Returns true when the caller now owns writing the 0x85.</summary>
    private static bool RequestContinuousJogStopLocked(ContinuousJog hold, ContinuousJogStop reason, bool claimCancel)
    {
        hold.StopRequested = true;
        if (hold.Reason == ContinuousJogStop.None) hold.Reason = reason;
        if (!claimCancel || hold.CancelClaimed) return false;
        hold.CancelClaimed = true;
        hold.LateSegmentPossible = hold.SegmentInFlight;
        return true;
    }

    private void RequireContinuousJogLocked(ContinuousJog hold)
    {
        if (!_connected || !ReferenceEquals(_continuousJog, hold) || hold.Generation != _generation)
            throw new OperationCanceledException("The connection closed during the continuous jog. No further movement was sent.");
    }

    private async Task RunContinuousJogAsync(ContinuousJog hold, AxisPosition direction, double feed, CancellationToken token, CancellationToken release)
    {
        using var registration = release.Register(() =>
        {
            lock (_sync) if (ReferenceEquals(_continuousJog, hold)) RequestContinuousJogStopLocked(hold, ContinuousJogStop.Released, claimCancel: false);
        });
        try
        {
            await RequireStateAsync(token).ConfigureAwait(false);
            ContinuousJogPlan plan;
            lock (_sync)
            {
                RequireContinuousJogLocked(hold);
                if (Environment.TickCount64 - hold.Heartbeat > ContinuousJogHeartbeatMilliseconds)
                    RequestContinuousJogStopLocked(hold, ContinuousJogStop.Heartbeat, claimCancel: false);
                if (hold.StopRequested)
                {
                    // Released before the first segment: nothing was sent, so nothing needs stopping.
                    _message = hold.Reason == ContinuousJogStop.Heartbeat ? ContinuousJogHeartbeatMessage + " No movement was sent." : "Continuous jog stopped before any movement was sent.";
                    return;
                }
                if (!_unitsKnown || _machine is null)
                    throw new InvalidOperationException("Jogging requires a fresh machine position in known units. Refresh controller state first.");
                plan = PlanContinuousJogLocked(direction, feed, _machine);
                _message = "Continuous jog: release to stop.";
            }
            Changed();
            string label = string.Join(" ", "XYZ".Where(axis => AxisValue(direction, axis) != 0).Select(axis => $"{axis}{(AxisValue(direction, axis) > 0 ? '+' : '-')}"));
            double available = "XYZ".Where(axis => AxisValue(direction, axis) != 0)
                .Min(axis => AxisValue(direction, axis) * (AxisValue(plan.Bound, axis) - AxisValue(plan.Start, axis))) / plan.Share;
            WriteLog(string.Create(Invariant, $"Continuous jog {label} at {feed:0.###} mm/min: {plan.Step / plan.Share:0.###} mm segments, at most {plan.Lead:0.###} mm queued, {available:0.###} mm of travel available."));

            var outcome = ContinuousJogStop.None;
            Exception? failure = null;
            try { (outcome, failure) = await StreamContinuousJogAsync(hold, plan, feed, token).ConfigureAwait(false); }
            // A rejected segment (error:15 …) or any other failure while the session lives:
            // stop the motion first, then report it. A closed session just ends.
            catch (Exception ex) when (ex is not OperationCanceledException && IsCurrent(hold.Generation))
            {
                // An alarm failed the segment; GRBL may still send that block's own response.
                if (ex is GrblCommandException alarm && alarm.Response.StartsWith("ALARM:", StringComparison.OrdinalIgnoreCase))
                    await AwaitAlarmedCommandResponseAsync(alarm.Command, token).ConfigureAwait(false);
                failure = ex;
            }
            string final = await StopContinuousMotionAsync(hold, plan.StoppingTime, token).ConfigureAwait(false);
            if (final != "Idle") throw new InvalidOperationException($"Continuous jog interrupted; controller state is {final}.", failure);
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            SetMessage(outcome switch
            {
                ContinuousJogStop.Limit => "Continuous jog reached the travel limit.",
                ContinuousJogStop.Heartbeat => ContinuousJogHeartbeatMessage,
                _ => "Continuous jog stopped. Controller is Idle."
            });
        }
        finally
        {
            lock (_sync) if (ReferenceEquals(_continuousJog, hold)) _continuousJog = null;
        }
    }

    private ContinuousJogPlan PlanContinuousJogLocked(AxisPosition direction, double feed, AxisPosition start)
    {
        // The same homing and travel conventions as CheckTravelLocked.
        if (!_settings.TryGetValue(22, out double homing) || homing is not (0 or 1) ||
            _homingOriginAtSwitch && !_settings.ContainsKey(23))
            throw new InvalidOperationException("Cannot check travel without the GRBL homing configuration.");
        int moving = "XYZ".Count(axis => AxisValue(direction, axis) != 0);
        double share = 1 / Math.Sqrt(moving);
        double rate = feed, acceleration = double.PositiveInfinity, available = double.PositiveInfinity;
        var bounds = new double[3];
        var tolerance = new double[3];
        for (int i = 0; i < 3; ++i)
        {
            char axis = "XYZ"[i];
            double sign = AxisValue(direction, axis);
            tolerance[i] = PositionToleranceLocked() + ContinuousJogPathAllowance;
            if (sign == 0) continue;
            tolerance[i] += StepResolutionLocked(axis);
            if (!_settings.TryGetValue(130 + i, out double travel) || !(travel > 0))
                throw new InvalidOperationException($"Cannot check {axis} travel. Verify GRBL setting ${130 + i}.");
            double position = AxisValue(start, axis);
            if (homing == 1)
            {
                // Standard GRBL homes into negative machine space; a forced origin
                // with the axis homing in negative direction ($23) is positive.
                bool positive = _homingOriginAtSwitch && (((int)_settings.GetValueOrDefault(23) & (1 << i)) != 0);
                bounds[i] = sign > 0 ? (positive ? travel : 0) - ContinuousJogLimitMargin : (positive ? 0 : -travel) + ContinuousJogLimitMargin;
            }
            // With homing disabled the power-on origin is arbitrary; only the span is known.
            else bounds[i] = position + sign * travel;
            available = Math.Min(available, sign * (bounds[i] - position));
            // GRBL limits the path speed so no axis exceeds its maximum rate ($110–$112).
            if (_settings.TryGetValue(110 + i, out double maximumRate) && maximumRate > 0) rate = Math.Min(rate, maximumRate / share);
            acceleration = Math.Min(acceleration, _settings.TryGetValue(120 + i, out double axisAcceleration) && axisAcceleration > 0 ? axisAcceleration : 10);
        }
        if (FloorToJogWord(available) <= 0) throw new InvalidOperationException("Already at the configured travel limit in this direction.");
        double speed = rate / 60;
        double segment = Math.Max(speed * 0.2, 0.001);
        // Enough queued to cover a status cycle and the stopping distance, so the planner never
        // brakes between refills, and never more than about this much if the app stops sending.
        double lead = Math.Max(speed * 0.5, speed * 0.25 + 1.2 * speed * speed / (2 * acceleration) + segment);
        var unit = new AxisPosition(direction.X * share, direction.Y * share, direction.Z * share);
        return new(start, direction, unit, share, new(bounds[0], bounds[1], bounds[2]), FloorToJogWord(segment * share), lead,
            new(tolerance[0], tolerance[1], tolerance[2]), TimeSpan.FromSeconds(1.2 * speed / acceleration));
    }

    /// <summary>
    /// Keep at most the lead queued in GRBL until a stop condition. Returns why the stream ended,
    /// or the error to report once the stop sequence has stopped the motion.
    /// </summary>
    private async Task<(ContinuousJogStop Outcome, Exception? Failure)> StreamContinuousJogAsync(ContinuousJog hold, ContinuousJogPlan plan, double feed, CancellationToken token)
    {
        // The commanded machine target, accumulated from the words actually sent.
        AxisPosition target = plan.Start;
        bool atLimit = false;
        int idleShort = 0;
        while (true)
        {
            bool send;
            double queued;
            lock (_sync)
            {
                RequireContinuousJogLocked(hold);
                if (Environment.TickCount64 - hold.Heartbeat > ContinuousJogHeartbeatMilliseconds)
                    RequestContinuousJogStopLocked(hold, ContinuousJogStop.Heartbeat, claimCancel: false);
                if (hold.StopRequested) return (hold.Reason, null);
                if (_state is not ("Idle" or "Jog"))
                    return (ContinuousJogStop.None, new InvalidOperationException($"Continuous jog interrupted; controller state is {_state}."));
                if (!_unitsKnown || _machine is not { } machine)
                    return (ContinuousJogStop.None, new InvalidOperationException("Continuous jog stopped: the controller did not report a machine position."));
                if (!IsOnLine(plan.Start, Subtract(target, plan.Start), machine, axis => AxisValue(plan.Tolerance, axis)))
                    return (ContinuousJogStop.None, new InvalidOperationException("Continuous jog stopped: the machine position left the commanded jog line."));
                bool atTarget = "XYZ".All(axis => Math.Abs(AxisValue(machine, axis) - AxisValue(target, axis)) <= AxisValue(plan.Tolerance, axis));
                if (_state == "Idle" && !atTarget)
                {
                    // GRBL plans a jog and enters Jog before acknowledging it, so a persistent Idle
                    // short of the target means it flushed the jog itself (for example a hold input).
                    if (++idleShort >= ContinuousJogIdleShortReports)
                        return (ContinuousJogStop.None, new InvalidOperationException("Continuous jog stopped: the controller ended the jog short of the commanded position."));
                    send = false;
                }
                else
                {
                    idleShort = 0;
                    // Idle at the target after the last segment: everything commanded has been run.
                    if (atLimit && _state == "Idle") return (ContinuousJogStop.Limit, null);
                    send = !atLimit;
                }
                // Commanded distance minus progress along u. The machine only advances after this
                // report, so the true queue is never longer than this estimate.
                queued = Dot(Subtract(target, machine), plan.Unit);
            }
            while (send)
            {
                // Checked again after every response: a release during a segment goes straight to
                // the stop sequence, whose cancel then follows that segment without a status wait.
                lock (_sync) if (hold.StopRequested) return (hold.Reason, null);
                double remaining = "XYZ".Where(axis => AxisValue(plan.Direction, axis) != 0)
                    .Min(axis => AxisValue(plan.Direction, axis) * (AxisValue(plan.Bound, axis) - AxisValue(target, axis)));
                // Rounded down to the 4-decimal wire precision, so no word passes its bound.
                double magnitude = FloorToJogWord(Math.Min(plan.Step, remaining));
                if (magnitude <= 0) { atLimit = true; break; }
                double path = magnitude / plan.Share;
                if (queued + path > plan.Lead + 1e-9) break;
                var delta = new AxisPosition(plan.Direction.X * magnitude, plan.Direction.Y * magnitude, plan.Direction.Z * magnitude);
                string command = string.Create(Invariant, $"$J=G91 G21 {JogAxisWords(delta, plan.Direction)} F{feed:0.###}");
                try
                {
                    // GRBL acknowledges a jog once it is planned, so each 'ok' means queued, not moved.
                    await SendCommandAsync(command, token, hold: hold).ConfigureAwait(false);
                }
                catch (ContinuousJogStoppedException)
                {
                    WriteLog("Continuous jog stop requested; that segment was not sent.");
                    lock (_sync) return (hold.Reason, null);
                }
                finally { lock (_sync) hold.SegmentInFlight = false; }
                target = Add(target, delta);
                queued += path;
            }
            lock (_sync) if (hold.StopRequested) return (hold.Reason, null);
            await RequestStatusAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Cancel the jog and wait for the controller to stop. Returns "Idle", or the state in which
    /// GRBL itself ended the motion (an alarm, a safety door …). Closes the connection with a reset
    /// if the controller still reports Jog at the deadline.
    /// </summary>
    private async Task<string> StopContinuousMotionAsync(ContinuousJog hold, TimeSpan stoppingTime, CancellationToken token)
    {
        bool cancel;
        lock (_sync)
        {
            RequireContinuousJogLocked(hold);
            hold.StopRequested = true;
            // The stream waits for every segment's response, so none is in flight now. Stop or
            // CancelJog may already have sent the cancel; repeat it when a segment was written
            // before that cancel and answered after it: GRBL may have started it as a new jog.
            cancel = !hold.CancelClaimed || hold.LateSegmentPossible;
            hold.CancelClaimed = true;
            _message = "Stopping continuous jog…";
        }
        Changed();
        if (cancel) await WriteContinuousJogCancelAsync(hold, token).ConfigureAwait(false);
        // A low acceleration (GRBL's default is 10 mm/s²) can take seconds to stop a fast jog.
        var deadline = DateTimeOffset.UtcNow + _commandTimeout + TimeSpan.FromSeconds(5) + stoppingTime;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await RequestStatusAsync(token).ConfigureAwait(false);
            string state;
            lock (_sync)
            {
                RequireContinuousJogLocked(hold);
                state = _state;
            }
            if (state != "Jog") return state;
            // Still decelerating, or a late segment started again: a repeated cancel is harmless.
            await WriteContinuousJogCancelAsync(hold, token).ConfigureAwait(false);
        }
        await TerminateAsync("Continuous jog did not reach Idle after jog cancel. Reset sent and connection closed; machine position may be lost. Check the machine before reconnecting.", true).ConfigureAwait(false);
        throw new TimeoutException("Continuous jog cancellation did not reach Idle before the deadline.");
    }

    private async Task WriteContinuousJogCancelAsync(ContinuousJog hold, CancellationToken token)
    {
        WriteLog("> [Continuous jog cancel 0x85]");
        try { await WriteBytesAsync([0x85], token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (IsCurrent(hold.Generation)) await TerminateAsync(ContinuousJogCancelFailure(ex), false).ConfigureAwait(false);
            throw;
        }
    }

    private static string ContinuousJogCancelFailure(Exception ex) =>
        $"Continuous jog cancel could not be delivered: {ex.Message}. The queued jog travel is bounded and ends by itself; connection closed. Check the machine before reconnecting.";

    private static double FloorToJogWord(double value) => Math.Floor(value * 10000 + 1e-6) / 10000;
    private static double Dot(AxisPosition a, AxisPosition b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
}
