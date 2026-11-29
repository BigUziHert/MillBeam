namespace GenmitsuControl.Core;

/// <summary>Touch-plate probe settings: plate thickness, maximum travel and retract in mm; feed in mm/min.</summary>
public sealed record ZProbeSettings(double PlateThickness, double MaxTravel, double FeedRate, double Retract);

/// <summary>The machine-coordinate trigger point (mm) and the G54 Z offset written from it (mm).</summary>
public sealed record ZProbeResult(AxisPosition ContactMachine, double PlateThickness, double NewG54Z);

public sealed partial class GrblController
{
    // GRBL finishes the probe block within microseconds of its alarm; this only
    // bounds the wait when the controller never sends it.
    private static readonly TimeSpan MinimumAlarmResponseWait = TimeSpan.FromMilliseconds(500);
    private ProbeReport? _lastProbe;
    // Every ok/error line, and the count when an ALARM failed a pending command.
    private long _responseCount, _alarmResponseMark;

    /// <summary>A [PRB:x,y,z:s] report in machine millimetres.</summary>
    private sealed record ProbeReport(AxisPosition Machine, bool Succeeded);

    /// <summary>
    /// Probe down with G38.2 until the bit touches the plate, then set only the G54 Z
    /// offset so the contact point is work Z = plate thickness, and retract. The
    /// spindle/laser is switched off first. A probe that does not touch within
    /// MaxTravel leaves GRBL in ALARM:5; work zero is then unchanged.
    /// </summary>
    public Task<ZProbeResult> ProbeZAsync(ZProbeSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // Comparisons written this way also reject NaN.
        if (!(settings.PlateThickness >= 0 && settings.PlateThickness <= 100))
            throw new ArgumentOutOfRangeException(nameof(settings.PlateThickness), "Plate thickness must be between 0 and 100 mm.");
        if (!(settings.MaxTravel >= 1 && settings.MaxTravel <= 200))
            throw new ArgumentOutOfRangeException(nameof(settings.MaxTravel), "Maximum probe travel must be between 1 and 200 mm.");
        if (!(settings.FeedRate >= 1 && settings.FeedRate <= 1000))
            throw new ArgumentOutOfRangeException(nameof(settings.FeedRate), "Probe feed must be between 1 and 1,000 mm/min.");
        if (!(settings.Retract >= 0.5 && settings.Retract <= 50))
            throw new ArgumentOutOfRangeException(nameof(settings.Retract), "Probe retract must be between 0.5 and 50 mm.");
        return ProbeZCoreAsync(settings, ct);
    }

    private async Task<ZProbeResult> ProbeZCoreAsync(ZProbeSettings settings, CancellationToken ct)
    {
        ZProbeResult? result = null;
        await RunOperationAsync("Probe Z", async token =>
        {
            await MutateAsync("M5", token).ConfigureAwait(false);
            // G94: inverse-time G93 would reinterpret F and could drive the bit into the plate fast.
            await MutateAsync("G21 G90 G94 G54", token).ConfigureAwait(false);
            InvalidateCoordinates();
            await ReadModalAsync(token).ConfigureAwait(false);
            string[] parameters = await ReadParametersAsync(token).ConfigureAwait(false);
            await ReadCoordinatesAsync(token).ConfigureAwait(false);
            AxisPosition startMachine, startWork, startG54;
            double targetWorkZ, targetMachineZ, probeFeed;
            string command;
            lock (_sync)
            {
                if (_state != "Idle" || !_lastStatus.HasValue || DateTimeOffset.UtcNow - _lastStatus.Value >= TimeSpan.FromSeconds(2) ||
                    !_unitsKnown || _activeSystem != "G54" || _machine is null || _work is null || _wco is null || _g54 is null)
                    throw new InvalidOperationException("Probing requires fresh G54 work coordinates at Idle. Refresh the controller first; no movement commanded.");
                // The new G54 Z is computed from machine coordinates; that is only the
                // work origin when no temporary or tool-length offset also applies.
                if (!OffsetsAreG54OnlyLocked(parameters))
                    throw new InvalidOperationException("Clear temporary G92 and tool-length offsets before probing.");
                // GRBL would raise ALARM:4. Unknown pins are left to that controller check.
                if (_inputPins?.Contains('P') == true)
                    throw new InvalidOperationException("The probe input is already triggered. Check the clip and plate before probing.");
                (startMachine, startWork, startG54) = (_machine, _work, _g54);
                // Track the target exactly as sent on the wire.
                targetWorkZ = double.Parse((startWork.Z - settings.MaxTravel).ToString("0.###", Invariant), Invariant);
                targetMachineZ = targetWorkZ + _wco.Z;
                CheckTravelLocked(startWork with { Z = targetWorkZ }, startWork);
                command = string.Create(Invariant, $"G38.2 Z{targetWorkZ:0.###} F{settings.FeedRate:0.###}");
                // GRBL limits every feed move, the probe included, to the axis maximum rate
                // ($112, always mm/min), so a slow Z axis takes longer than the requested feed.
                probeFeed = _settings.TryGetValue(112, out double zMaximumRate) && zMaximumRate > 0 ? Math.Min(settings.FeedRate, zMaximumRate) : settings.FeedRate;
                // Only a report produced by this probe cycle may set work zero.
                _lastProbe = null;
                _message = string.Create(Invariant, $"Probing Z: moving down until the bit touches the plate, at most {settings.MaxTravel:0.###} mm…");
            }
            Changed();

            // GRBL acknowledges G38.2 only when the probe cycle ends; status polling continues.
            // A timeout closes the port while the bit may still be moving, so budget the full travel.
            var timeout = TimeSpan.FromMinutes(settings.MaxTravel / probeFeed) + TimeSpan.FromSeconds(30);
            string limited = probeFeed < settings.FeedRate
                ? string.Create(Invariant, $"; GRBL limits the requested {settings.FeedRate:0.###} mm/min to the Z maximum rate ($112).") : ".";
            WriteLog(string.Create(Invariant, $"Probe cycle: at most {settings.MaxTravel:0.###} mm at {probeFeed:0.###} mm/min{limited} Waiting up to {timeout.TotalSeconds:0.#} s for it to finish."));
            try { await SendCommandAsync(command, token, timeout).ConfigureAwait(false); }
            catch (GrblCommandException ex) when (ex.Response.StartsWith("ALARM:", StringComparison.OrdinalIgnoreCase))
            {
                await AwaitAlarmedCommandResponseAsync(command, token).ConfigureAwait(false);
                throw new InvalidOperationException($"The probe cycle ended with {GrblCodes.Annotate(ex.Response)} Work zero was not changed. Check the probe clip and plate, then unlock the alarm.", ex);
            }

            AxisPosition contact;
            double newG54Z;
            lock (_sync)
            {
                if (_lastProbe is not { Succeeded: true } probe)
                    throw new InvalidOperationException("Probe did not report a contact position; work zero was not changed.");
                contact = probe.Machine;
                // The trigger point must lie on the vertical path just commanded.
                double reportTolerance = PositionToleranceLocked();
                double zTolerance = reportTolerance + StepResolutionLocked('Z');
                if (Math.Abs(contact.X - startMachine.X) > reportTolerance + StepResolutionLocked('X') ||
                    Math.Abs(contact.Y - startMachine.Y) > reportTolerance + StepResolutionLocked('Y') ||
                    contact.Z > startMachine.Z + zTolerance || contact.Z < targetMachineZ - zTolerance)
                    throw new InvalidOperationException("The probe reported a contact position outside the commanded probe path; work zero was not changed.");
                newG54Z = double.Parse((contact.Z - settings.PlateThickness).ToString("0.####", Invariant), Invariant);
            }

            // G92 and tool length were verified zero, so WCO is G54 and the contact
            // point becomes work Z = plate thickness. X and Y offsets are not written.
            await MutateAsync(string.Create(Invariant, $"G10 L2 P1 Z{newG54Z:0.####}"), token).ConfigureAwait(false);
            InvalidateCoordinates();
            await ReadParametersAsync(token).ConfigureAwait(false);
            lock (_sync)
            {
                // Inch reporting has 0.00254 mm precision; allow one reporting quantum.
                double tolerance = _settings.GetValueOrDefault(13) == 1 ? 0.003 : 0.001;
                if (_g54 is null || Math.Abs(_g54.Z - newG54Z) > tolerance ||
                    Math.Abs(_g54.X - startG54.X) > tolerance || Math.Abs(_g54.Y - startG54.Y) > tolerance)
                    throw new InvalidOperationException(string.Create(Invariant,
                        $"The G54 readback after probing is not Z {newG54Z:0.###} mm with X/Y unchanged. Check the work offsets; the bit was not retracted from the plate."));
            }

            // Never retract above the height the probe started from.
            double retractMachineZ = Math.Min(contact.Z + settings.Retract, startMachine.Z);
            double retractWorkZ = double.Parse((retractMachineZ - newG54Z).ToString("0.#####", Invariant), Invariant);
            await MutateAsync(string.Create(Invariant, $"G21 G90 G54 G0 Z{retractWorkZ:0.#####}"), token).ConfigureAwait(false);
            await WaitForWorkPositionAsync(new AxisPosition(startWork.X, startWork.Y, retractWorkZ), "Z", "Probe retract", token).ConfigureAwait(false);
            await ReadCoordinatesAsync(token).ConfigureAwait(false);
            result = new ZProbeResult(contact, settings.PlateThickness, newG54Z);
            SetMessage(string.Create(Invariant,
                $"Z probed: work Z zero set from the {settings.PlateThickness:0.###} mm plate; retracted {Math.Max(0, retractMachineZ - contact.Z):0.###} mm. Remove the probe clip and plate before cutting."));
        }, ct).ConfigureAwait(false);
        return result!;
    }

    /// <summary>
    /// GRBL still finishes a block failed by a probe alarm with its own 'ok' (ALARM:5
    /// reports [PRB:…:0] first). Wait for it while nothing else is pending: a late,
    /// unnumbered 'ok' would otherwise acknowledge the recovery's '$$' early. If it
    /// never arrives, synchronization is unknown and the connection is closed.
    /// </summary>
    private async Task AwaitAlarmedCommandResponseAsync(string command, CancellationToken ct)
    {
        long generation;
        lock (_sync) generation = _generation;
        var deadline = DateTimeOffset.UtcNow + (_commandTimeout > MinimumAlarmResponseWait ? _commandTimeout : MinimumAlarmResponseWait);
        try
        {
            while (true)
            {
                lock (_sync)
                {
                    if (generation != _generation || !_connected) throw new OperationCanceledException("The connection closed while waiting for the controller.");
                    if (_responseCount > _alarmResponseMark) return;
                }
                if (DateTimeOffset.UtcNow >= deadline) break;
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent(generation)) await TerminateAsync($"'{command}' was interrupted; reconnect to re-establish command synchronization.", false).ConfigureAwait(false);
            throw;
        }
        if (IsCurrent(generation))
            await TerminateAsync($"The controller did not finish '{command}' after its alarm. Connection closed so a late acknowledgement cannot confirm another command; reconnect and check the machine.", false).ConfigureAwait(false);
        throw new TimeoutException($"No acknowledgement for '{command}' after its alarm. Connection closed; reconnect before continuing.");
    }

    private void ParseProbeLocked(string line)
    {
        if (!line.StartsWith("[PRB:", StringComparison.Ordinal) || !line.EndsWith(']') || !_unitsKnown) return;
        string body = line[5..^1];
        int colon = body.LastIndexOf(':');
        if (colon < 0) return;
        string flag = body[(colon + 1)..];
        // Machine coordinates in report units; ParseAxesLocked converts to millimetres.
        if (flag is "0" or "1" && ParseAxesLocked(body[..colon]) is { } machine)
            _lastProbe = new ProbeReport(machine, flag == "1");
    }
}
