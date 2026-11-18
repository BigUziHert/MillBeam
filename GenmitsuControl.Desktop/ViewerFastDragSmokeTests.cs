using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>Bounded offline camera benchmark; never constructs a controller or transport.</summary>
internal static class ViewerFastDragSmokeTests
{
    internal static async Task RunAsync(string folder, string[] arguments)
    {
        var options = Options.Parse(arguments);
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "fast-drag-summary.json");
        if (File.Exists(output)) throw new InvalidOperationException("Use a fresh fast-drag output folder.");
        var viewer = new ToolpathViewer
        {
            UseLegacyInteractionScheduling = options.LegacyScheduling,
            ForceCpuRendering = options.ForceCpu
        };
        var host = new Window { Title = "MillBeam offline fast-drag test", Content = viewer,
            Width = 1820, Height = 1000, ShowInTaskbar = true };
        bool closed = false;
        host.Closed += (_, _) => closed = true;
        var results = new List<object>();
        var fixtures = new List<object>();
        var elapsed = Stopwatch.StartNew();
        string status = "initializing";
        string? failure = null;
        host.Show();
        try
        {
            await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (options.WaitForReady)
            {
                status = "waiting-for-ready";
                host.Title = "MillBeam offline fast-drag test - waiting for ready.txt";
                await Save();
                while (!File.Exists(Path.Combine(folder, "ready.txt")))
                {
                    StopIfRequested();
                    await Task.Delay(100);
                }
            }
            host.Title = "MillBeam offline fast-drag test";
            status = "running";
            string[] fixtureNames = options.File is { } inputFile
                ? [Path.GetFileName(inputFile)]
                : ["pocket", "dense-weave", "dense-raster", "dense-helices"];
            foreach (string name in fixtureNames)
            {
                if (options.File is null && options.Fixture != "all" && options.Fixture != name) continue;
                StopIfRequested();
                // Read the real file once: both its byte hash and parsed text must
                // describe the same snapshot if the source is edited during a run.
                byte[]? sourceBytes = options.File is { } file ? await File.ReadAllBytesAsync(file) : null;
                string source = sourceBytes is not null ? DecodeSource(sourceBytes)
                    : await Task.Run(() => name switch
                    {
                        "pocket" => MainWindow.FastDragExampleProgram(),
                        "dense-raster" => ViewerEnduranceWorkloads.Create(0, options.DenseMoves, 27182),
                        "dense-helices" => ViewerEnduranceWorkloads.Create(2, options.DenseMoves, 27182),
                        _ => ViewerEnduranceWorkloads.Create(1, options.DenseMoves, 27182)
                    });
                var program = await Task.Run(() => GCodeParser.Parse(source, options.File is null ? name + ".nc" : name));
                fixtures.Add(new { name, commands = program.Lines.Count, segments = program.Segments.Count,
                    rapidSegments = program.Segments.Count(segment => segment.Rapid),
                    estimatedHours = program.EstimatedDuration.TotalHours,
                    sourcePath = options.File, sourceCharacters = source.Length,
                    sourceByteLength = sourceBytes?.LongLength,
                    sourceByteSha256 = sourceBytes is null ? null : Convert.ToHexString(SHA256.HashData(sourceBytes)),
                    sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))) });
                viewer.SetProgram(program);
                await Settle();
                foreach (int zoom in new[] { 1, 25 })
                foreach (bool regrabs in new[] { false, true })
                    await Phase(name, zoom, regrabs);
                viewer.SetProgram(null);
                await Settle();
            }
            status = "passed";
        }
        catch (Exception error)
        {
            status = "failed";
            failure = error.ToString();
            throw;
        }
        finally
        {
            if (viewer.IsMouseCaptured) viewer.ReleaseMouseCapture();
            viewer.EndPointerOrbit();
            await Save();
            viewer.SetProgram(null);
            host.Close();
        }

        async Task Phase(string fixture, int zoom, bool regrabs)
        {
            viewer.SetView("ISO");
            if (zoom != 1) viewer.ZoomInteractive(zoom);
            viewer.EndInteractiveRender();
            await Settle();
            var phase = new Stopwatch();
            var inputWork = new Samples();
            var inputGaps = new Samples();
            var publicationGaps = new Samples();
            var compositionGaps = new Samples();
            var angularError = new Samples();
            var firstPublication = new Samples();
            var grabInputWork = new Samples();
            var focusWorker = new Samples();
            var focusQueue = new Samples();
            var releaseSettles = new Samples();
            var trace = new List<Publication>(8192);
            long inputs = 0, compositions = 0, publications = 0, gpuPublications = 0;
            var rapidModes = new Dictionary<string, long>();
            long previousVersion = viewer.PublishedRenderVersion;
            long previousFocus = viewer.CompletedOrbitFocusQueries;
            long initialFocus = previousFocus, initialGpuMisses = viewer.GpuSurfaceLockMissCount;
            long initialRapidMisses = viewer.GpuRapidSurfaceLockMissCount;
            long initialCpuRapidMisses = viewer.RapidPublicationLockMissCount;
            long initialVisuals = viewer.RenderVisualCount;
            long initialInvalidations = viewer.GeometryVisualInvalidationCount;
            long initialTimerRestarts = viewer.DetailTimerRestartCount;
            long previousInput = 0, previousPublication = 0, previousComposition = 0, grabStarted = 0;
            long firstGrabVersion = 0, firstGrabViewVersion = 0;
            TimeSpan lastCompositionStamp = TimeSpan.MinValue;
            int grabNumber = -1, grabs = 0;
            bool dragging = false, awaitingFirstPublication = false;
            Point previousPoint = default;
            double lastRelease = -1;
            var start = new Point(viewer.ActualWidth / 2, viewer.ActualHeight / 2);
            using var pacing = new ViewerEndurancePacing(options.InputHz);
            EventHandler observer = (_, args) =>
            {
                if (args is not RenderingEventArgs frame || frame.RenderingTime == lastCompositionStamp) return;
                lastCompositionStamp = frame.RenderingTime;
                if (!dragging) return;
                long now = Stopwatch.GetTimestamp();
                if (previousComposition != 0) compositionGaps.Add(Stopwatch.GetElapsedTime(previousComposition, now).TotalMilliseconds);
                previousComposition = now;
                compositions++;
                Observe(now);
            };
            CompositionTarget.Rendering += observer;
            phase.Start();
            try
            {
                while (phase.Elapsed.TotalSeconds < options.PhaseSeconds)
                {
                    StopIfRequested();
                    double t = phase.Elapsed.TotalSeconds;
                    int cycle = regrabs ? (int)Math.Floor(t) : 0;
                    bool shouldDrag = !regrabs || t - cycle < .80;
                    if (dragging && (!shouldDrag || cycle != grabNumber)) Release();
                    if (shouldDrag && !dragging)
                    {
                        grabStarted = Stopwatch.GetTimestamp();
                        if (!viewer.CaptureMouse()) throw new InvalidOperationException("Could not capture the offline viewer.");
                        viewer.BeginPointerOrbit(start);
                        grabInputWork.Add(Stopwatch.GetElapsedTime(grabStarted).TotalMilliseconds);
                        dragging = true;
                        grabNumber = cycle;
                        grabs++;
                        previousPoint = start;
                        firstGrabVersion = viewer.PublishedRenderVersion;
                        firstGrabViewVersion = 0;
                        awaitingFirstPublication = true;
                        previousPublication = previousComposition = 0;
                    }
                    if (dragging)
                    {
                        if (!viewer.IsMouseCaptured) throw new InvalidOperationException("Offline drag lost mouse capture during measurement.");
                        double dragTime = regrabs ? t - cycle : t;
                        // Wall-clock absolute position gives every run the same spatial
                        // trajectory despite dropped input slots. Triangle waves reverse
                        // sharply and span 70% of the viewport on both axes.
                        static double Triangle(double turns) => 2 / Math.PI * Math.Asin(Math.Sin(turns * 2 * Math.PI));
                        var point = start + new Vector(viewer.ActualWidth * .35 * Triangle(dragTime * 1.25),
                            viewer.ActualHeight * .35 * Triangle(dragTime * .875));
                        long now = Stopwatch.GetTimestamp();
                        if (previousInput != 0) inputGaps.Add(Stopwatch.GetElapsedTime(previousInput, now).TotalMilliseconds);
                        previousInput = now;
                        var delta = point - previousPoint;
                        viewer.OrbitPointer(delta.X, delta.Y);
                        if (awaitingFirstPublication && firstGrabViewVersion == 0)
                            firstGrabViewVersion = viewer.DesiredViewVersion;
                        previousPoint = point;
                        inputWork.Add(Stopwatch.GetElapsedTime(now).TotalMilliseconds);
                        inputs++;
                        angularError.Add(viewer.FastDragPublishedAngularErrorDegrees());
                    }
                    else if (lastRelease >= 0 && !viewer.RenderPending)
                    {
                        releaseSettles.Add((phase.Elapsed.TotalSeconds - lastRelease) * 1000);
                        lastRelease = -1;
                    }
                    Observe(Stopwatch.GetTimestamp());
                    await pacing.WaitNextAsync();
                }
            }
            finally
            {
                CompositionTarget.Rendering -= observer;
                if (dragging) Release();
            }
            double interactionSeconds = phase.Elapsed.TotalSeconds;
            long gpuMisses = viewer.GpuSurfaceLockMissCount - initialGpuMisses;
            long rapidMisses = viewer.GpuRapidSurfaceLockMissCount - initialRapidMisses;
            long cpuRapidMisses = viewer.RapidPublicationLockMissCount - initialCpuRapidMisses;
            long visualCount = viewer.RenderVisualCount - initialVisuals;
            long invalidationCount = viewer.GeometryVisualInvalidationCount - initialInvalidations;
            long timerCount = viewer.DetailTimerRestartCount - initialTimerRestarts;
            var settle = Stopwatch.StartNew();
            await Settle();
            if (publications == 0 || inputs == 0 || viewer.PublishedViewVersion != viewer.DesiredViewVersion)
                throw new InvalidOperationException("Fast drag failed to publish and settle the requested camera.");
            if (viewer.FastDragPublishedAngularErrorDegrees() > .00001)
                throw new InvalidOperationException("Released camera does not match the final pointer orientation.");
            if (viewer.GpuRapidSettledPending || viewer.GpuRapidDisplayMode == "GpuInteractive")
                throw new InvalidOperationException("Released camera retained approximate rapid coverage.");
            results.Add(new { fixture, zoom, pattern = regrabs ? "regrabs" : "sustained", interactionSeconds,
                inputs, requestedInputHz = options.InputHz, deliveredInputsPerSecond = inputs / interactionSeconds,
                pacing.SkippedPeriods, grabs, publications, compositions, gpuPublications,
                rapidPublicationModes = rapidModes,
                gpuSurfaceLockMisses = gpuMisses, gpuRapidSurfaceLockMisses = rapidMisses,
                cpuRapidPublicationLockMisses = cpuRapidMisses, renderVisuals = visualCount,
                geometryVisualInvalidations = invalidationCount,
                detailTimerRestarts = timerCount,
                completedFocusQueries = viewer.CompletedOrbitFocusQueries - initialFocus,
                grabSynchronousMilliseconds = grabInputWork.Snapshot(),
                synchronousInputMilliseconds = inputWork.Snapshot(), inputContinuationMilliseconds = inputGaps.Snapshot(),
                publicationIntervalMilliseconds = publicationGaps.Snapshot(), compositionCallbackIntervalMilliseconds = compositionGaps.Snapshot(),
                desiredToPublishedAngularDegrees = angularError.Snapshot(), grabToFirstPublicationMilliseconds = firstPublication.Snapshot(),
                focusWorkerMilliseconds = focusWorker.Snapshot(), focusQueueMilliseconds = focusQueue.Snapshot(),
                releaseSettlementMilliseconds = releaseSettles.Snapshot(), finalSettleMilliseconds = settle.Elapsed.TotalMilliseconds,
                finalAngularErrorDegrees = viewer.FastDragPublishedAngularErrorDegrees(),
                viewer.UsesGpuRendering, viewer.GpuFallbackReason, viewer.GpuRapidDisplayMode,
                finalPending = viewer.RenderPending, trace = trace.ToArray() });
            await Save();

            void Release()
            {
                dragging = false;
                if (viewer.IsMouseCaptured) viewer.ReleaseMouseCapture();
                viewer.EndPointerOrbit();
                previousInput = 0;
                awaitingFirstPublication = false;
                lastRelease = phase.Elapsed.TotalSeconds;
            }

            void Observe(long now)
            {
                if (viewer.CompletedOrbitFocusQueries != previousFocus)
                {
                    focusWorker.Add(viewer.LastOrbitFocusWorkerMilliseconds);
                    focusQueue.Add(viewer.LastOrbitFocusDispatchQueueMilliseconds);
                    previousFocus = viewer.CompletedOrbitFocusQueries;
                }
                if (viewer.PublishedRenderVersion == previousVersion) return;
                previousVersion = viewer.PublishedRenderVersion;
                if (!dragging) return;
                if (awaitingFirstPublication && previousVersion != firstGrabVersion
                    && firstGrabViewVersion != 0 && viewer.PublishedViewVersion >= firstGrabViewVersion)
                {
                    firstPublication.Add(Stopwatch.GetElapsedTime(grabStarted, now).TotalMilliseconds);
                    awaitingFirstPublication = false;
                }
                double gap = previousPublication == 0 ? 0 : Stopwatch.GetElapsedTime(previousPublication, now).TotalMilliseconds;
                if (previousPublication != 0) publicationGaps.Add(gap);
                previousPublication = now;
                publications++;
                if (viewer.UsesGpuRendering) gpuPublications++;
                string mode = viewer.UsesGpuRendering ? viewer.GpuRapidDisplayMode : "Software";
                rapidModes[mode] = rapidModes.GetValueOrDefault(mode) + 1;
                if (trace.Count < 8192) trace.Add(new Publication(phase.Elapsed.TotalSeconds, gap,
                    viewer.FastDragPublishedAngularErrorDegrees(), viewer.DesiredViewVersion - viewer.PublishedViewVersion,
                    viewer.OrbitFocusPending, viewer.UsesGpuRendering, mode));
            }
        }

        async Task Settle()
        {
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(90));
            await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        }

        void StopIfRequested()
        {
            if (closed || File.Exists(Path.Combine(folder, "stop.txt")))
                throw new OperationCanceledException("Fast-drag test stopped.");
        }

        async Task Save()
        {
            var summary = new { status, failure, utc = DateTimeOffset.UtcNow, elapsedSeconds = elapsed.Elapsed.TotalSeconds,
                options, processorCount = Environment.ProcessorCount,
                viewport = new { viewer.ActualWidth, viewer.ActualHeight, dpi = VisualTreeHelper.GetDpi(viewer).PixelsPerDip },
                fixtures = fixtures.ToArray(), phases = results.ToArray(),
                notes = "Offline synthetic pointer-controller path with real WPF mouse capture; not OS mouse injection. No controller or transport. Wall-clock absolute 70%-viewport triangle-wave trajectory at 1.25/0.875 Hz; regrabs drag for 0.8 s each second. Fit and 25x close zoom. SetProgress is not driven. Publication samples come from input continuations and unique WPF composition callbacks; observer ordering can defer observations. Composition callbacks are not monitor presentation. Angular error includes pending focus and is sampled after input. Histograms use exact nearest-rank sample quantiles; gap counts exclude idle release portions. Serialization and file writes are outside timed phases. CPU restriction does not emulate laptop hardware. For a supplied file, sourceByteSha256 hashes the original byte snapshot, while sha256 hashes the BOM-decoded text re-encoded as UTF-8 without a BOM; line endings are preserved. commands counts parsed source commands, segments counts generated motion segments, and rapidSegments counts rapid motion segments." };
            string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(output, json);
        }
    }

    private static string DecodeSource(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private readonly record struct Publication(double Seconds, double IntervalMilliseconds, double AngularErrorDegrees,
        long VersionLag, bool FocusPending, bool Gpu, string RapidMode);

    private sealed class Samples
    {
        private readonly List<double> _values = new(8192);
        internal void Add(double value)
        {
            if (double.IsFinite(value) && value >= 0 && _values.Count < 32768) _values.Add(value);
        }
        internal object Snapshot()
        {
            double[] values = _values.OrderBy(value => value).ToArray();
            double Quantile(double p) => values.Length == 0 ? 0 : values[Math.Clamp((int)Math.Ceiling(p * values.Length) - 1, 0, values.Length - 1)];
            return new { count = values.Length, mean = values.Length == 0 ? 0 : values.Average(),
                p50 = Quantile(.5), p95 = Quantile(.95), p99 = Quantile(.99), max = Quantile(1),
                above16_67 = values.Count(value => value > 16.67), above33_33 = values.Count(value => value > 33.33),
                above50 = values.Count(value => value > 50) };
        }
    }

    private sealed record Options(double PhaseSeconds, int InputHz, int DenseMoves, string Fixture,
        bool LegacyScheduling, bool ForceCpu, bool WaitForReady, string? File)
    {
        internal static Options Parse(string[] arguments)
        {
            double seconds = 3;
            int hz = 240, moves = 2000000;
            string fixture = "all";
            string? file = null;
            bool scheduling = false, forceCpu = false, ready = false;
            for (int i = 0; i < arguments.Length; i++)
            {
                string name = arguments[i];
                if (name == "--legacy-interaction-scheduling") { scheduling = true; continue; }
                if (name == "--legacy") { scheduling = true; continue; }
                if (name == "--force-cpu") { forceCpu = true; continue; }
                if (name == "--wait-for-ready") { ready = true; continue; }
                if (++i >= arguments.Length) throw new ArgumentException("Missing value for " + name);
                string value = arguments[i];
                switch (name)
                {
                    case "--phase-seconds": seconds = double.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--input-hz": hz = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--dense-moves": moves = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--fixture": fixture = value; break;
                    case "--file": file = Path.GetFullPath(value); break;
                    default: throw new ArgumentException("Unknown fast-drag option: " + name);
                }
            }
            if (!double.IsFinite(seconds) || seconds is < 2 or > 30 || hz is < 30 or > 240
                || moves is < 524288 or > 2000000 || fixture is not ("all" or "pocket" or "dense-weave" or "dense-raster" or "dense-helices"))
                throw new ArgumentException("Fast-drag options are outside supported bounds.");
            if (file is not null && !System.IO.File.Exists(file))
                throw new FileNotFoundException("Fast-drag source file does not exist.", file);
            return new(seconds, hz, moves, fixture, scheduling, forceCpu, ready, file);
        }
    }
}

public partial class MainWindow
{
    // Call the exact Demo source generator without constructing a MainWindow.
    internal static string FastDragExampleProgram() => ExampleProgram();
}
