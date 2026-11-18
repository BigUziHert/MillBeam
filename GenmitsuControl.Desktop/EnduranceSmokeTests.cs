using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>Offline viewer endurance runner. This class never constructs a controller or transport.</summary>
internal static class EnduranceSmokeTests
{
    internal static async Task RunAsync(string folder, string[] arguments)
    {
        var options = Options.Parse(arguments);
        Directory.CreateDirectory(folder);
        string stopFile = Path.Combine(folder, "stop.txt");
        string samplesFile = Path.Combine(folder, "endurance-samples.jsonl");
        string summaryFile = Path.Combine(folder, "endurance-summary.json");
        string resultFile = Path.Combine(folder, "endurance-results.txt");
        if (File.Exists(samplesFile) || File.Exists(summaryFile) || File.Exists(resultFile))
            throw new InvalidOperationException("Use a new output directory for each endurance run so earlier results are preserved.");
        var run = new Stopwatch();
        var launchedUtc = DateTimeOffset.UtcNow;
        DateTimeOffset? startedUtc = null;
        var viewer = new ToolpathViewer
        {
            UseReferenceRapidRasterizer = options.ReferenceRapids,
            ForceCpuRendering = options.ForceCpu,
            ForceFullResolutionRapids = options.FullResolutionRapids,
            ForceCpuRapids = options.CpuRapids
        };
        var host = new Window { Title = "MillBeam offline endurance test", Content = viewer,
            Width = 2200, Height = 1100, ShowInTaskbar = true };
        var inputLatency = new LatencyHistogram();
        var frameIntervals = new LatencyHistogram();
        var uiGaps = new LatencyHistogram();
        var settleLatency = new LatencyHistogram();
        var renderLatency = new LatencyHistogram();
        var gpuLatency = new LatencyHistogram();
        var telemetryCapture = new LatencyHistogram();
        long inputs = 0, observedFrames = 0, gpuRapidObservedPublications = 0;
        var telemetry = new ViewerEnduranceTelemetry(samplesFile, summaryFile, resultFile, options.MaxPrivateMiB * 1024L * 1024);
        int completedCases = 0;
        int workloadCount = ViewerEnduranceWorkloads.Names.Length + options.Files.Length;
        var workloadResults = new List<object>(); // One record per fixture; repeated history goes to JSONL.
        var heartbeat = new Stopwatch();
        LatencyHistogram? activePhaseHeartbeats = null;
        var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            double gap = heartbeat.Elapsed.TotalMilliseconds;
            uiGaps.Add(gap); activePhaseHeartbeats?.Add(gap); heartbeat.Restart();
        };
        string status = "initializing", currentWorkload = "initializing";
        int? currentPhase = null;
        string currentStep = "initializing";
        double nextSample = 0;
        bool closed = false;
        host.Closed += (_, _) => closed = true;
        host.Show();
        try
        {
            await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (options.WaitForReady)
            {
                status = "waiting-for-ready";
                host.Title = "MillBeam offline endurance test - waiting for ready.txt";
                await telemetry.WriteAsync(summary: CaptureSummary());
                while (!File.Exists(Path.Combine(folder, "ready.txt")))
                {
                    StopIfRequested();
                    await Task.Delay(100);
                }
            }
            StopIfRequested();
            host.Title = "MillBeam offline endurance test";
            status = "running";
            startedUtc = DateTimeOffset.UtcNow;
            run.Start();
            heartbeat.Restart();
            timer.Start();
            await telemetry.WriteAsync(summary: CaptureSummary());
            // Always cover every geometry family, even when a short smoke duration is requested.
            while (completedCases < workloadCount || run.Elapsed.TotalSeconds < options.WallSeconds)
            {
                StopIfRequested();
                int kind = completedCases % workloadCount;
                currentWorkload = kind < 3 ? ViewerEnduranceWorkloads.Names[kind] : Path.GetFileName(options.Files[kind - 3]);
                await RunCase(kind);
                completedCases++;
                await CheckpointAsync("case-complete");
            }
            status = "passed";
            await telemetry.WriteAsync(summary: CaptureSummary(), resultLines:
            [
                $"PASS all {workloadCount} geometry workloads parsed with at least 24 hours estimated machining time",
                "PASS camera basis, finite projection, timeline endpoints and released final camera remained valid",
                "PASS continuous camera input published frames in every workload",
                "PASS configured private-memory and UI-stall limits were respected",
                $"PASS completed {run.Elapsed.TotalHours:0.######} wall-clock hours against {options.WallSeconds / 3600:0.######} requested hours",
                "PASS offline viewer-only process; no controller or transport constructed"
            ]);
        }
        catch (OperationCanceledException error)
        {
            status = "stopped";
            await WriteFailureSummary(error);
            throw;
        }
        catch (Exception error)
        {
            status = "failed";
            await WriteFailureSummary(error);
            throw;
        }
        finally
        {
            timer.Stop();
            await telemetry.CompleteAsync();
            viewer.SetProgram(null);
            host.Close();
        }

        async Task RunCase(int kind)
        {
            currentPhase = null;
            currentStep = "clear-program";
            viewer.SetProgram(null);
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(90));
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long beforeAllocation = GC.GetTotalAllocatedBytes(true);
            var preparation = Stopwatch.StartNew();
            string source = kind < 3
                ? await Task.Run(() => ViewerEnduranceWorkloads.Create(kind, options.Moves, options.Seed))
                : await File.ReadAllTextAsync(options.Files[kind - 3]);
            double generationMs = preparation.Elapsed.TotalMilliseconds;
            preparation.Restart();
            var parsed = await Task.Run(() =>
            {
                var value = GCodeParser.Parse(source, currentWorkload + ".nc");
                return (Program: value, RapidSegments: value.Segments.Count(segment => segment.Rapid));
            });
            var program = parsed.Program;
            double parseMs = preparation.Elapsed.TotalMilliseconds;
            Require(program.EstimatedDuration.TotalHours >= 24, "Fixture does not represent 24 hours of machining.");
            Require(program.Segments.Count >= (kind < 3 ? options.Moves : 1), "Fixture lost preview segments.");
            Require(program.GetPreviewPosition(program.EstimatedDuration) == program.Segments[^1].End,
                "End-of-job timeline does not exactly match the last source segment.");
            viewer.SetProgram(program);
            await Settle("load-program");
            await CheckpointAsync("loaded");
            var caseInputs = new LatencyHistogram();
            var caseFrames = new LatencyHistogram();
            var caseRender = new LatencyHistogram();
            long frameCountBefore = observedFrames;
            long caseGpuRapidPublicationsBefore = gpuRapidObservedPublications;
            long lastVersion = viewer.PublishedRenderVersion;
            var frameWatch = Stopwatch.StartNew();
            var interaction = Stopwatch.StartNew();
            var phases = new List<object>();
            // Each phase receives several seconds of sustained input without awaiting the renderer.
            double phaseSeconds = Math.Max(1, options.CaseSeconds / 12);
            for (int phase = 0; phase < 12; phase++)
            {
                currentPhase = phase;
                currentStep = "phase-setup";
                StopIfRequested();
                viewer.EndPointerOrbit();
                viewer.EndInteractiveRender();
                viewer.ShowRapids = phase != 10;
                viewer.SetView(phase is 3 or 7 ? "FRONT" : phase is 4 or 8 ? "TOP" : "ISO");
                if (phase is 1 or 3 or 5 or 7 or 9) viewer.ZoomInteractive(1_000_000);
                if (phase == 8) viewer.ZoomInteractive(.000001);
                await Settle("phase-prepare");
                currentStep = "phase-interaction";
                lastVersion = viewer.PublishedRenderVersion;
                frameWatch.Restart();
                var phaseInput = new LatencyHistogram();
                var phaseFrames = new LatencyHistogram();
                var phaseRender = new LatencyHistogram();
                var phaseHeartbeat = new LatencyHistogram();
                var continuationGaps = new LatencyHistogram();
                var firstPublication = new LatencyHistogram();
                activePhaseHeartbeats = phaseHeartbeat;
                var phaseWatch = Stopwatch.StartNew();
                using var pacing = new ViewerEndurancePacing(options.InputHz);
                long focusQueriesBefore = viewer.CompletedOrbitFocusQueries;
                long rapidLockMissesBefore = viewer.RapidPublicationLockMissCount;
                long gpuLockMissesBefore = viewer.GpuSurfaceLockMissCount;
                long gpuRapidLockMissesBefore = viewer.GpuRapidSurfaceLockMissCount;
                long phaseGpuRapidPublicationsBefore = gpuRapidObservedPublications;
                long phaseFrameStart = observedFrames, tick = 0;
                long previousInputStart = 0, demandStarted = 0, demandVersion = 0;
                double maximumFrameGap = 0;
                object? maximumFrameGapContext = null;
                while (phaseWatch.Elapsed.TotalSeconds < phaseSeconds)
                {
                    StopIfRequested();
                    long inputStart = Stopwatch.GetTimestamp();
                    double continuationGap = previousInputStart == 0 ? 0 : Stopwatch.GetElapsedTime(previousInputStart, inputStart).TotalMilliseconds;
                    if (previousInputStart != 0) continuationGaps.Add(continuationGap);
                    previousInputStart = inputStart;
                    long desiredBefore = viewer.DesiredViewVersion;
                    double angle = tick * .08;
                    switch (phase)
                    {
                        case 0: case 1: case 3: case 4: case 7: case 10: case 11:
                            // The real pointer path includes asynchronous geometry focus resolution.
                            viewer.OrbitPointer(Math.Sin(angle) * 5, Math.Cos(angle) * 3);
                            break;
                        case 2: case 5: case 8:
                            viewer.PanInteractive(Math.Cos(angle) * 9, Math.Sin(angle * .7) * 6);
                            break;
                        default:
                            viewer.ZoomInteractive(Math.Exp(Math.Sin(angle) * .055),
                                new Point(viewer.ActualWidth * (.5 + .2 * Math.Sin(angle * .13)),
                                    viewer.ActualHeight * (.5 + .2 * Math.Cos(angle * .17))));
                            break;
                    }
                    viewer.SetProgress(Math.Clamp(phaseWatch.Elapsed.TotalSeconds / phaseSeconds, 0, 1));
                    if (viewer.DesiredViewVersion != desiredBefore && demandStarted == 0)
                    {
                        demandStarted = inputStart;
                        demandVersion = viewer.DesiredViewVersion;
                    }
                    double inputMs = Stopwatch.GetElapsedTime(inputStart).TotalMilliseconds;
                    inputLatency.Add(inputMs); caseInputs.Add(inputMs); phaseInput.Add(inputMs); inputs++; tick++;
                    ValidateCamera();
                    await pacing.WaitNextAsync();
                    if (demandStarted != 0 && viewer.PublishedViewVersion >= demandVersion)
                    {
                        firstPublication.Add(Stopwatch.GetElapsedTime(demandStarted).TotalMilliseconds);
                        demandStarted = 0;
                    }
                    if (viewer.PublishedRenderVersion != lastVersion)
                    {
                        double frameMs = frameWatch.Elapsed.TotalMilliseconds;
                        if (frameMs > maximumFrameGap)
                        {
                            maximumFrameGap = frameMs;
                            maximumFrameGapContext = new
                            {
                                elapsedSeconds = run.Elapsed.TotalSeconds, milliseconds = frameMs,
                                continuationGapMilliseconds = continuationGap,
                                inputToObservationMilliseconds = Stopwatch.GetElapsedTime(inputStart).TotalMilliseconds,
                                synchronousInputMilliseconds = inputMs, viewer.DesiredViewVersion,
                                viewer.PublishedViewVersion, viewer.RenderPending, viewer.RenderMilliseconds,
                                viewer.GpuRenderMilliseconds, viewer.LastOrbitFocusWorkerMilliseconds,
                                viewer.LastOrbitFocusDispatchQueueMilliseconds,
                                cumulativeRapidPublicationLockMissCount = viewer.RapidPublicationLockMissCount,
                                cumulativeGpuSurfaceLockMissCount = viewer.GpuSurfaceLockMissCount,
                                viewer.LastRapidPublicationLockMilliseconds, viewer.LastRapidPublicationCopyMilliseconds,
                                cumulativeMaximumRapidPublicationLockMilliseconds = viewer.MaximumRapidPublicationLockMilliseconds,
                                cumulativeMaximumRapidPublicationCopyMilliseconds = viewer.MaximumRapidPublicationCopyMilliseconds,
                                viewer.GpuRapidRasterWidth, viewer.GpuRapidRasterHeight, viewer.GpuRapidRasterPixelScale,
                                viewer.GpuRapidRasterFullResolution, viewer.GpuRapidRasterPixelFootprint,
                                viewer.GpuRapidDisplayMode, viewer.GpuRapidPathAvailable, viewer.GpuRapidSourceSegmentCount,
                                viewer.GpuRapidProjectionError, viewer.GpuRapidVertexBytes, viewer.GpuRapidKnownBufferBytes,
                                viewer.GpuRapidRenderMilliseconds, viewer.GpuRapidFallbackReason, viewer.GpuRapidSettledPending,
                                cumulativeGpuRapidSurfaceLockMissCount = viewer.GpuRapidSurfaceLockMissCount
                            };
                        }
                        frameIntervals.Add(frameMs); caseFrames.Add(frameMs); phaseFrames.Add(frameMs);
                        renderLatency.Add(viewer.RenderMilliseconds); caseRender.Add(viewer.RenderMilliseconds); phaseRender.Add(viewer.RenderMilliseconds);
                        if (viewer.GpuRenderMilliseconds >= 0) gpuLatency.Add(viewer.GpuRenderMilliseconds);
                        frameWatch.Restart();
                        lastVersion = viewer.PublishedRenderVersion;
                        observedFrames++;
                        if (viewer.GpuRapidDisplayMode == "GpuInteractive") gpuRapidObservedPublications++;
                    }
                    else if (viewer.DesiredViewVersion == viewer.PublishedViewVersion && !viewer.RenderPending)
                    {
                        // Clamped zoom events request no camera change. Exclude that
                        // idle time from the gap while waiting for a demanded frame.
                        frameWatch.Restart();
                    }
                    Require(frameWatch.Elapsed < TimeSpan.FromSeconds(options.StallSeconds),
                        "No new camera frame was published before the renderer stall deadline.");
                    Checkpoint("interactive");
                }
                activePhaseHeartbeats = null;
                viewer.SetProgress(1);
                var phaseResult = new
                {
                    phase, operation = phase switch
                    {
                        1 or 3 or 7 => "close-orbit", 0 or 4 => "orbit", 2 or 8 => "pan", 5 => "close-pan",
                        6 => "cursor-zoom", 9 => "close-cursor-zoom", 10 => "orbit-rapids-hidden", _ => "orbit-rapids-shown"
                    },
                    viewer.ShowRapids, viewer.ZoomFactor, seconds = phaseWatch.Elapsed.TotalSeconds,
                    inputs = tick, requestedInputHz = options.InputHz,
                    actualInputsPerSecond = tick / phaseWatch.Elapsed.TotalSeconds,
                    skippedInputPeriods = pacing.SkippedPeriods,
                    completedFocusQueries = viewer.CompletedOrbitFocusQueries - focusQueriesBefore,
                    rapidPublicationLockMissCount = viewer.RapidPublicationLockMissCount - rapidLockMissesBefore,
                    gpuSurfaceLockMissCount = viewer.GpuSurfaceLockMissCount - gpuLockMissesBefore,
                    gpuRapidSurfaceLockMissCount = viewer.GpuRapidSurfaceLockMissCount - gpuRapidLockMissesBefore,
                    gpuRapidObservedPublications = gpuRapidObservedPublications - phaseGpuRapidPublicationsBefore,
                    viewer.LastRapidPublicationLockMilliseconds, viewer.LastRapidPublicationCopyMilliseconds,
                    cumulativeMaximumRapidPublicationLockMilliseconds = viewer.MaximumRapidPublicationLockMilliseconds,
                    cumulativeMaximumRapidPublicationCopyMilliseconds = viewer.MaximumRapidPublicationCopyMilliseconds,
                    viewer.GpuRapidRasterWidth, viewer.GpuRapidRasterHeight, viewer.GpuRapidRasterPixelScale,
                    viewer.GpuRapidRasterFullResolution, viewer.GpuRapidRasterPixelFootprint,
                    viewer.GpuRapidDisplayMode, viewer.GpuRapidPathAvailable, viewer.GpuRapidSourceSegmentCount,
                    viewer.GpuRapidProjectionError, viewer.GpuRapidVertexBytes, viewer.GpuRapidKnownBufferBytes,
                    viewer.GpuRapidRenderMilliseconds, viewer.GpuRapidFallbackReason, viewer.GpuRapidSettledPending,
                    focusWorkerMilliseconds = viewer.CompletedOrbitFocusQueries > focusQueriesBefore
                        ? viewer.LastOrbitFocusWorkerMilliseconds : (double?)null,
                    focusDispatchQueueMilliseconds = viewer.CompletedOrbitFocusQueries > focusQueriesBefore
                        ? viewer.LastOrbitFocusDispatchQueueMilliseconds : (double?)null,
                    observedFrames = observedFrames - phaseFrameStart,
                    uiHeartbeatGapMilliseconds = phaseHeartbeat.Snapshot(),
                    inputContinuationGapMilliseconds = continuationGaps.Snapshot(),
                    requestToFirstObservedPublicationMilliseconds = firstPublication.Snapshot(),
                    maximumObservedFrameGap = maximumFrameGapContext,
                    inputMilliseconds = phaseInput.Snapshot(), observedFrameIntervalMilliseconds = phaseFrames.Snapshot(),
                    renderMilliseconds = phaseRender.Snapshot()
                };
                phases.Add(phaseResult);
                await telemetry.WriteAsync(sample: new { type = "phase", workload = currentWorkload, elapsedSeconds = run.Elapsed.TotalSeconds, result = phaseResult });
                Require(observedFrames > phaseFrameStart,
                    $"{currentWorkload} phase {phase} published no new camera frame during continuous input.");
            }
            viewer.EndPointerOrbit();
            viewer.EndInteractiveRender();
            await Settle("workload-release");
            Require(observedFrames - frameCountBefore >= 2, "Continuous input failed to publish multiple frames.");
            Require(viewer.PublishedViewVersion == viewer.DesiredViewVersion && !viewer.RenderPending,
                "Released camera does not match the final requested view.");
            Require(!viewer.GpuRapidSettledPending && viewer.GpuRapidDisplayMode != "GpuInteractive",
                "Released camera retained interactive GPU rapid coverage instead of exact CPU settlement.");
            if (viewer.ShowRapids && parsed.RapidSegments > 0)
            {
                Require(viewer.GpuRapidDisplayMode == "CpuFull",
                    "Visible settled rapids did not restore the exact CPU rasterizer.");
                if (viewer.UsesGpuRendering)
                    Require(viewer.GpuRapidRasterFullResolution,
                        "Visible settled rapids did not restore full-resolution CPU coverage.");
            }
            ValidateCamera();
            var result = new
            {
                workload = currentWorkload, completedCase = completedCases + 1, generationMs, parseMs,
                program.Lines.Count, segments = program.Segments.Count, sourceRapidSegments = parsed.RapidSegments,
                sourceCharacters = source.Length,
                estimatedMachiningHours = program.EstimatedDuration.TotalHours,
                allocatedBytes = GC.GetTotalAllocatedBytes(true) - beforeAllocation,
                gpu = viewer.UsesGpuRendering, viewer.GpuFallbackReason,
                settledGpuRapidRasterWidth = viewer.GpuRapidRasterWidth,
                settledGpuRapidRasterHeight = viewer.GpuRapidRasterHeight,
                settledGpuRapidRasterFullResolution = viewer.GpuRapidRasterFullResolution,
                settledGpuRapidDisplayMode = viewer.GpuRapidDisplayMode,
                settledGpuRapidPending = viewer.GpuRapidSettledPending,
                gpuRapidObservedPublications = gpuRapidObservedPublications - caseGpuRapidPublicationsBefore,
                viewer.GpuRapidPathAvailable, viewer.GpuRapidSourceSegmentCount,
                viewer.GpuRapidVertexBytes, viewer.GpuRapidKnownBufferBytes, viewer.GpuRapidFallbackReason,
                interactionSeconds = interaction.Elapsed.TotalSeconds, observedFrames = observedFrames - frameCountBefore,
                inputMilliseconds = caseInputs.Snapshot(), observedFrameIntervalMilliseconds = caseFrames.Snapshot(),
                renderMilliseconds = caseRender.Snapshot(), phases = phases.ToArray()
            };
            if (workloadResults.Count < workloadCount) workloadResults.Add(result); else workloadResults[kind] = result;
            await telemetry.WriteAsync(sample: new { type = "workload", elapsedSeconds = run.Elapsed.TotalSeconds, result });
        }

        async Task Settle(string step)
        {
            currentStep = step;
            telemetry.ThrowIfFaulted();
            var watch = Stopwatch.StartNew();
            try { await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(options.StallSeconds)); }
            catch (TimeoutException error)
            {
                try
                {
                    await telemetry.WriteAsync(sample: new
                    {
                        type = "settle-timeout", utc = DateTimeOffset.UtcNow,
                        elapsedSeconds = run.Elapsed.TotalSeconds, currentWorkload, currentPhase, currentStep,
                        waitingMilliseconds = watch.Elapsed.TotalMilliseconds,
                        exceptionType = error.GetType().FullName, error.Message,
                        renderer = viewer.CaptureEnduranceRenderDiagnostics()
                    }, reportFailure: true);
                }
                catch (Exception diagnosticError) { error.Data["EnduranceSettleDiagnosticFailure"] = diagnosticError.ToString(); }
                throw;
            }
            await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            settleLatency.Add(watch.Elapsed.TotalMilliseconds);
            telemetry.ThrowIfFaulted();
        }

        void ValidateCamera()
        {
            Vector3D direction = viewer.CameraDirection, right = viewer.CameraRight, up = viewer.CameraUp;
            static bool Unit(Vector3D v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z)
                && Math.Abs(v.LengthSquared - 1) < 1e-8;
            Require(Unit(direction) && Unit(right) && Unit(up)
                && Math.Abs(Vector3D.DotProduct(direction, right)) < 1e-8
                && Math.Abs(Vector3D.DotProduct(direction, up)) < 1e-8
                && Math.Abs(Vector3D.DotProduct(right, up)) < 1e-8
                && (Vector3D.CrossProduct(right, up) - direction).Length < 1e-8,
                "Camera basis became non-finite, non-orthogonal, or left-handed.");
            var camera = viewer.GetDisplayedCamera();
            Require(double.IsFinite(camera.Scale) && camera.Scale > 0 && double.IsFinite(viewer.ZoomFactor),
                "Camera scale became invalid.");
            var point = viewer.ProjectDisplayedPoint(new AxisPosition(0, 0, 0));
            Require(double.IsFinite(point.X) && double.IsFinite(point.Y), "Projection became non-finite.");
        }

        void StopIfRequested()
        {
            telemetry.ThrowIfFaulted();
            if (closed || File.Exists(stopFile)) throw new OperationCanceledException("Endurance run stopped by closing its window or creating stop.txt.");
        }

        void Checkpoint(string type)
        {
            if (run.Elapsed.TotalSeconds < nextSample) return;
            nextSample = run.Elapsed.TotalSeconds + options.SampleSeconds;
            CheckHeartbeat();
            long started = Stopwatch.GetTimestamp();
            var sample = CaptureCheckpoint(type);
            var summary = CaptureSummary();
            telemetry.TryCheckpoint(sample, summary);
            telemetryCapture.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        async Task CheckpointAsync(string type)
        {
            nextSample = run.Elapsed.TotalSeconds + options.SampleSeconds;
            CheckHeartbeat();
            await telemetry.WriteAsync(sample: CaptureCheckpoint(type), summary: CaptureSummary(), sampleProcess: true);
        }

        object CaptureCheckpoint(string type) => new
            {
                type, utc = DateTimeOffset.UtcNow, elapsedSeconds = run.Elapsed.TotalSeconds, currentWorkload,
                completedCases, inputs, observedFrames, gpuRapidObservedPublications,
                viewer.UsesGpuRendering, viewer.GpuFallbackReason, viewer.ZoomFactor, viewer.RenderedSegmentCount,
                viewer.DesiredViewVersion, viewer.PublishedViewVersion, viewer.RequestedRenderVersion, viewer.PublishedRenderVersion,
                cumulativeRapidPublicationLockMissCount = viewer.RapidPublicationLockMissCount,
                cumulativeGpuSurfaceLockMissCount = viewer.GpuSurfaceLockMissCount,
                viewer.LastRapidPublicationLockMilliseconds, viewer.LastRapidPublicationCopyMilliseconds,
                cumulativeMaximumRapidPublicationLockMilliseconds = viewer.MaximumRapidPublicationLockMilliseconds,
                cumulativeMaximumRapidPublicationCopyMilliseconds = viewer.MaximumRapidPublicationCopyMilliseconds,
                viewer.GpuRapidRasterWidth, viewer.GpuRapidRasterHeight, viewer.GpuRapidRasterPixelScale,
                viewer.GpuRapidRasterFullResolution, viewer.GpuRapidRasterPixelFootprint,
                viewer.GpuRapidDisplayMode, viewer.GpuRapidPathAvailable, viewer.GpuRapidSourceSegmentCount,
                viewer.GpuRapidProjectionError, viewer.GpuRapidVertexBytes, viewer.GpuRapidKnownBufferBytes,
                viewer.GpuRapidRenderMilliseconds, viewer.GpuRapidFallbackReason, viewer.GpuRapidSettledPending,
                cumulativeGpuRapidSurfaceLockMissCount = viewer.GpuRapidSurfaceLockMissCount,
                viewer.RenderPending, inputMilliseconds = inputLatency.Snapshot(),
                observedFrameIntervalMilliseconds = frameIntervals.Snapshot(), uiHeartbeatGapMilliseconds = uiGaps.Snapshot()
            };

        void CheckHeartbeat()
        {
            Require(uiGaps.Maximum <= options.StallSeconds * 1000,
                "Dispatcher heartbeat exceeded the configured UI-stall deadline.");
        }

        async Task WriteFailureSummary(Exception original)
        {
            try { await telemetry.WriteAsync(summary: CaptureSummary(), reportFailure: true); }
            catch (Exception reportError) { original.Data["EnduranceTelemetryFailure"] = reportError.ToString(); }
        }

        object CaptureSummary() => new
            {
                schemaVersion = 3, status, launchedUtc, startedUtc, updatedUtc = DateTimeOffset.UtcNow,
                currentWorkload, currentPhase, currentStep,
                waitForReady = options.WaitForReady, referenceRapids = options.ReferenceRapids, forceCpu = options.ForceCpu,
                fullResolutionRapids = options.FullResolutionRapids,
                cpuRapids = options.CpuRapids,
                availableLogicalProcessors = Environment.ProcessorCount,
                requestedProcessorCount = Environment.GetEnvironmentVariable("DOTNET_PROCESSOR_COUNT"),
                viewportWidth = viewer.ActualWidth, viewportHeight = viewer.ActualHeight,
                pixelsPerDip = VisualTreeHelper.GetDpi(viewer).PixelsPerDip,
                requestedWallHours = options.WallSeconds / 3600, elapsedWallHours = run.Elapsed.TotalHours,
                minimumEstimatedMachiningHours = 24, options.Moves, options.Seed, options.CaseSeconds,
                completedCases, inputs, requestedInputHz = options.InputHz,
                actualInputsPerRunSecond = inputs / Math.Max(run.Elapsed.TotalSeconds, .001),
                observedFrames, gpuRapidObservedPublications,
                inputMilliseconds = inputLatency.Snapshot(), observedFrameIntervalMilliseconds = frameIntervals.Snapshot(),
                uiHeartbeatGapMilliseconds = uiGaps.Snapshot(), settleMilliseconds = settleLatency.Snapshot(),
                telemetryUiSnapshotMilliseconds = telemetryCapture.Snapshot(),
                renderMilliseconds = renderLatency.Snapshot(), gpuMilliseconds = gpuLatency.Snapshot(),
                // At most 19 immutable result references; no histories or histogram buffers are copied here.
                latestWorkloads = workloadResults.ToArray(),
                inputPacing = "Process-local high-resolution waitable timer on a worker thread; one pending wait, fixed Stopwatch deadlines, missed slots skipped",
                trajectory = "Tick-based legacy trajectory retained for comparison: angle = tick * 0.08; timeline uses elapsed phase time. Different delivered input rates can follow different camera paths.",
                rapidDiagnostics = "GpuRapidDisplayMode describes the published source. GpuInteractive is approximate interactive coverage; released visible rapids must settle to CpuFull. GPU rapid publication counts count sampled published-version changes, not every submission or monitor frame. Capability availability is independent of camera-specific eligibility. GPU timing is the renderer's last available measurement, not a phase latency distribution. Known buffer bytes exclude driver/WPF copies and are separate from sampled process memory.",
                notes = "Estimated machining time is separate from real elapsed time. Requested input Hz sets timer cadence; dispatcher backpressure reduces actual inputs per second and increments skippedInputPeriods, without queueing catch-up bursts. This is not hardware polling rate. Overall input rate includes fixture setup; each phase records its interaction rate. Input milliseconds measure synchronous handler work only, not queue-to-display latency. Frame intervals sample published frames from the dispatcher, not monitor presentation; intervals with no camera demand, such as wheel input held against a zoom limit, are excluded. Request-to-first-observed-publication times track one requested camera version at a time until an equal or newer version is observed; they include dispatcher observation delay, can coalesce intervening requests, and are not display latency. Continuation gaps measure successive input-loop starts; maximum-frame-gap context separately records the await interval leading to observation. Focus timings report the last accepted query in each phase and distinguish worker completion from its dispatcher queue delay. Memory peaks are background checkpoint samples and can miss short import transients. Process sampling, serialization and persistence occur on one background consumer; their durations are not render durations. Histogram percentiles are approximate logarithmic bucket upper bounds. No forced bitmap captures occur during interactive measurements."
            };
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    internal sealed record Options(double WallSeconds, int Moves, int Seed, double CaseSeconds,
        double SampleSeconds, int MaxPrivateMiB, double StallSeconds, int InputHz,
        bool WaitForReady, bool ReferenceRapids, bool ForceCpu, bool FullResolutionRapids, bool CpuRapids, string[] Files)
    {
        internal static Options Parse(string[] arguments)
        {
            double wall = 120, caseSeconds = 30, sampleSeconds = 15, stallSeconds = 90;
            int moves = 2_000_000, seed = 27182, maxPrivateMiB = 6144, inputHz = 60;
            bool wallSpecified = false, waitForReady = false, referenceRapids = false, forceCpu = false, fullResolutionRapids = false, cpuRapids = false;
            var files = new List<string>();
            for (int i = 0; i < arguments.Length; i++)
            {
                string name = arguments[i];
                if (name == "--wait-for-ready") { waitForReady = true; continue; }
                if (name == "--reference-rapids") { referenceRapids = true; continue; }
                if (name == "--force-cpu") { forceCpu = true; continue; }
                if (name == "--full-resolution-rapids") { fullResolutionRapids = true; continue; }
                if (name == "--cpu-rapids") { cpuRapids = true; continue; }
                if (++i >= arguments.Length) throw new ArgumentException($"Missing value for {name}.");
                if (name == "--file")
                {
                    string file = Path.GetFullPath(arguments[i]);
                    if (!File.Exists(file)) throw new FileNotFoundException("Endurance fixture not found.", file);
                    files.Add(file);
                    if (files.Count > 16) throw new ArgumentException("At most 16 additional fixture files are supported.");
                    continue;
                }
                double value = double.Parse(arguments[i], CultureInfo.InvariantCulture);
                if (!double.IsFinite(value)) throw new ArgumentException($"Non-finite value for {name}.");
                switch (name)
                {
                    case "--wall-hours": case "--wall-seconds":
                        if (wallSpecified) throw new ArgumentException("Specify exactly one wall duration option.");
                        wall = name == "--wall-hours" ? value * 3600 : value;
                        wallSpecified = true;
                        break;
                    case "--moves": moves = Integer(value, name); break;
                    case "--seed": seed = Integer(value, name); break;
                    case "--case-seconds": caseSeconds = value; break;
                    case "--sample-seconds": sampleSeconds = value; break;
                    case "--max-private-mib": maxPrivateMiB = Integer(value, name); break;
                    case "--stall-seconds": stallSeconds = value; break;
                    case "--input-hz": inputHz = Integer(value, name); break;
                    default: throw new ArgumentException($"Unknown endurance option: {name}");
                }
            }
            if (wall is < 1 or > 259200 || moves is < 10_000 or > 2_000_000
                || caseSeconds is < 10 or > 3600 || sampleSeconds is < 1 or > 600
                || maxPrivateMiB is < 256 or > 65536 || stallSeconds is < 5 or > 600 || inputHz is < 30 or > 240)
                throw new ArgumentOutOfRangeException(nameof(arguments),
                    "Bounds: wall 1 second–72 hours; moves 10,000–2,000,000; case 10–3600 seconds; sample 1–600 seconds; private memory 256–65536 MiB; stall 5–600 seconds; input 30–240 Hz.");
            return new(wall, moves, seed, caseSeconds, sampleSeconds, maxPrivateMiB, stallSeconds, inputHz,
                waitForReady, referenceRapids, forceCpu, fullResolutionRapids, cpuRapids, files.ToArray());

            static int Integer(double value, string name) => value == Math.Truncate(value) && value >= int.MinValue && value <= int.MaxValue
                ? (int)value : throw new ArgumentException($"{name} must be an integer.");
        }
    }

    private sealed class LatencyHistogram
    {
        private readonly long[] _buckets = new long[2048];
        private long _count;
        private double _total;
        internal double Maximum { get; private set; }
        internal void Add(double milliseconds)
        {
            if (!double.IsFinite(milliseconds) || milliseconds < 0) return;
            int bucket = Math.Clamp((int)Math.Ceiling(Math.Log2(1 + milliseconds) * 64), 0, _buckets.Length - 1);
            _buckets[bucket]++; _count++; _total += milliseconds; Maximum = Math.Max(Maximum, milliseconds);
        }
        internal object Snapshot() => new { count = _count, mean = _count == 0 ? 0 : _total / _count,
            p50 = Percentile(.50), p95 = Percentile(.95), p99 = Percentile(.99), max = Maximum };
        private double Percentile(double quantile)
        {
            if (_count == 0) return 0;
            long target = (long)Math.Ceiling(_count * quantile), sum = 0;
            for (int i = 0; i < _buckets.Length; i++)
            {
                sum += _buckets[i];
                if (sum >= target) return Math.Min(Maximum, Math.Pow(2, i / 64d) - 1);
            }
            return Maximum;
        }
    }
}
