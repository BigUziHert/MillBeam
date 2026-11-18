using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public partial class MainWindow
{
    /// <summary>Opt-in large-file tests and measured timings. Never opens a serial port.</summary>
    internal async Task RunPerformanceSmokeTestAsync(string folder, string[] files)
    {
        Directory.CreateDirectory(folder);
        var checks = new List<string>();
        var measurements = new List<object>();
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
            checks.Add("PASS " + description);
            File.WriteAllLines(Path.Combine(folder, "performance-smoke-results.txt"), checks);
        }
        Check(_controller is null, "performance tests begin without a connected controller");
        foreach (var check in ToolpathRenderWorker.ValidateRendering()) Check(true, check);
        foreach (var check in await ToolpathRenderWorker.ValidateParallelRapidPreparationAsync()) Check(true, check);
        foreach (var check in await ToolpathRenderWorker.ValidateRapidBufferAllocationAsync()) Check(true, check);
        foreach (var check in ToolpathRenderWorker.ValidateRowBandRasterization()) Check(true, check);
        foreach (var check in await ToolpathRenderWorker.ValidateFocusQueriesAsync()) Check(true, check);
        foreach (var check in await ToolpathRenderWorker.ValidateFocusIndexAsync()) Check(true, check);
        foreach (var check in await ToolpathViewer.ValidateFocusSchedulingAsync()) Check(true, check);
        foreach (var check in await ToolpathViewer.ValidateGpuRenderingAsync()) Check(true, check);
        foreach (var check in await ToolpathViewer.ValidateAdaptiveGpuRapidRasterAsync()) Check(true, check);
        foreach (var check in await ToolpathViewer.ValidateRetainedGpuRapidsAsync()) Check(true, check);
        foreach (var check in await ToolpathViewer.ValidateInteractionSchedulingAsync()) Check(true, check);
        foreach (var check in await ToolpathViewer.ValidatePolarOrbitAsync()) Check(true, check);

        // Cancel while a read is still pending: its later completion must not publish a file.
        var read = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingImport = LoadJobAsync(() => read.Task);
        Check(_importing && ImportJobButton.IsEnabled && Equals(ImportJobButton.Content, "Cancel import"),
            "large imports expose cancellation in the existing import button");
        ImportJob_Click(ImportJobButton, new RoutedEventArgs());
        read.SetResult((ExampleProgram(), "canceled.nc"));
        await pendingImport;
        Check(_program is null && !_importing && !StartJobButton.IsEnabled && !PreviewSlider.IsEnabled,
            "canceling an import prevents a late read from restoring a runnable file");

        // Exercise the actual UI event bridge with a disconnected simulator object only.
        var producer = new GrblController(new SimulatedGrblTransport());
        _controller = producer;
        ConsoleExpander.IsExpanded = false;
        long consoleBefore = UiConsoleBatchCount;
        long rendersBefore = UiStateRenderCount;
        _uiTimer.Stop();
        try
        {
            await Task.Run(() =>
            {
                for (int i = 0; i < 100_000; i++)
                {
                    QueueControllerLog(producer, "> G1 X" + i);
                    QueueControllerStateRefresh(producer);
                }
                QueueControllerLog(producer, "ERROR: final burst diagnostic");
            });
        }
        finally { _uiTimer.Start(); }
        Check(PendingControllerLogCount <= 2048, "a 100,000-line producer burst keeps the UI log queue bounded");
        RenderState();
        Check(UiConsoleBatchCount == consoleBefore, "a collapsed console performs no TextBox batch updates");
        Check(UiStateRenderCount - rendersBefore < 100,
            "100,000 controller notifications coalesce into fewer than 100 UI renders");
        Check(ControllerLogDroppedCount > 0 && _log.ToString().Contains("omitted", StringComparison.OrdinalIgnoreCase),
            "log overflow is explicitly summarized instead of retaining an unbounded backlog");
        ConsoleExpander.IsExpanded = true;
        Check(UiConsoleBatchCount == consoleBefore + 1 && ConsoleOutput.Text.Contains("ERROR: final burst diagnostic", StringComparison.Ordinal),
            "expanding the console publishes one batch including the latest error");
        ConsoleExpander.IsExpanded = false;
        _controller = null;
        QueueControllerLog(producer, "stale-controller-message");
        FlushPendingControllerLogs();
        Check(!_log.ToString().Contains("stale-controller-message", StringComparison.Ordinal),
            "an old controller cannot append late log messages");
        await producer.DisposeAsync();
        RenderState();

        // Use the same window/viewport dimensions as the v5 baseline probe.
        var viewer = new ToolpathViewer();
        var host = new Window { Title = "MillBeam performance validation", Content = viewer,
            Width = 1000, Height = 700, ShowInTaskbar = false, Owner = this };
        host.Show();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        try
        {
            foreach (var check in viewer.ValidateCameraOrbit()) Check(true, check);
            foreach (var check in ToolpathViewer.ValidateGridPixels()) Check(true, check);
            foreach (var check in ToolpathViewer.ValidateTextDrawingCache()) Check(true, check);
            foreach (var check in ToolpathViewer.ValidateCubeDrawingCache()) Check(true, check);
            foreach (var file in files)
                await Measure(Path.GetFileName(file), () => File.ReadAllTextAsync(file), null);
            const int moves = 2_000_000;
            await Measure("synthetic-12-hour-raster.nc", () => Task.Run(() => RasterSource(moves)), moves);
        }
        finally { host.Close(); }
        Check(_controller is null, "all import and render performance tests finish without connecting hardware");

        async Task Measure(string name, Func<Task<string>> readSource, int? expectedMoves)
        {
            viewer.SetProgram(null);
            await viewer.WaitForRenderAsync();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var beforeAllocation = GC.GetTotalAllocatedBytes(true);
            var heartbeat = Stopwatch.StartNew();
            double maximumUiGap = 0;
            int beats = 0;
            var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => { maximumUiGap = Math.Max(maximumUiGap, heartbeat.Elapsed.TotalMilliseconds); heartbeat.Restart(); beats++; };
            timer.Start();
            var watch = Stopwatch.StartNew();
            var source = await readSource();
            var program = await Task.Run(() => GCodeParser.Parse(source, name));
            double parseMs = watch.Elapsed.TotalMilliseconds;
            var allocatedBytes = GC.GetTotalAllocatedBytes(true) - beforeAllocation;
            if (expectedMoves is int count)
            {
                Check(program.Lines.Count == count + 2 && program.Segments.Count == count,
                    "two-million-move import retains every executable command and preview interval");
                Check(program.SourceText == source && source.Length > 8 * 1024 * 1024
                    && program.EstimatedDuration.TotalHours > 11,
                    "synthetic long carve exceeds the old limits and represents more than 11 hours");
                Check(program.Lines[^1].SourceLine == count + 2
                    && program.GetPreviewPosition(program.EstimatedDuration) == program.Segments[^1].End,
                    "large-file source line mapping and final timeline position remain exact");
            }
            watch.Restart();
            viewer.SetProgram(program);
            Capture();
            await viewer.WaitForRenderAsync();
            Capture();
            double initialMs = watch.Elapsed.TotalMilliseconds;
            int sceneSamples = 0, pendingSceneSamples = 0;
            ValidateDisplayedScene();
            long pathVersion = viewer.RequestedRenderVersion;
            var playback = new List<double>();
            for (int i = 0; i < 12; i++)
            {
                watch.Restart(); viewer.SetProgress((i + 1) / 15d); Capture(); playback.Add(watch.Elapsed.TotalMilliseconds);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }
            var face = viewer.GetViewCubeTargets().First(target => target.Kind == "Face");
            viewer.UpdateViewCubeHover(face.Center); Capture();
            viewer.UpdateViewCubeHover(new Point(-1, -1)); Capture();
            Check(viewer.RequestedRenderVersion == pathVersion,
                name + ": marker playback and cube hover reuse the cached path image");
            // Keep feeding the same interactive path as mouse dragging. A cancel-on-every-
            // input renderer can look fast in single-view tests yet never publish mid-drag.
            viewer.OrbitInteractive(.012, .003); Capture();
            long canceledDrag = viewer.RequestedRenderVersion;
            long canceledView = viewer.DesiredViewVersion;
            viewer.EndInteractiveRender();
            viewer.OrbitInteractive(.012, .003); Capture();
            // GPU requests coalesce until the next composition tick. The new camera
            // must be pending now, and the loop below must publish during the drag.
            Check(viewer.UsesGpuRendering
                    ? viewer.RenderPending && viewer.DesiredViewVersion > canceledView
                    : viewer.RequestedRenderVersion > canceledDrag,
                name + ": an immediate second drag replaces canceled interactive work without waiting for idle");
            long beforeDrag = viewer.PublishedRenderVersion;
            var dragFrames = new HashSet<long>();
            for (int i = 0; i < 120; i++)
            {
                viewer.OrbitInteractive(.012, .003);
                ValidateCameraBasis();
                if (i % 10 == 0) { Capture(); ValidateDisplayedScene(); }
                await Task.Delay(16);
                if (viewer.PublishedRenderVersion > beforeDrag)
                    dragFrames.Add(viewer.PublishedRenderVersion);
            }
            Check(dragFrames.Count >= 2,
                name + ": continuous 60 Hz orbit input publishes multiple frames before the drag ends");
            Check(pendingSceneSamples > 0,
                name + ": grid and marker projection stay synchronized with the published path during continuous orbit");
            viewer.EndInteractiveRender(); Capture();
            await viewer.WaitForRenderAsync(); Capture();
            ValidateDisplayedScene();
            Check(viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.PublishedRenderVersion == viewer.RequestedRenderVersion && !viewer.RenderPending,
                name + ": ending an orbit publishes the detailed view for the final camera position");

            long beforePanZoom = viewer.PublishedRenderVersion;
            int pendingBeforePanZoom = pendingSceneSamples;
            var panZoomFrames = new HashSet<long>();
            for (int i = 0; i < 90; i++)
            {
                viewer.PanInteractive(i < 45 ? 7 : -7, i < 45 ? -3 : 3);
                viewer.ZoomInteractive(i < 45 ? 1.015 : 1 / 1.015,
                    new Point(viewer.ActualWidth * .7, viewer.ActualHeight * .3));
                if (i % 10 == 0) { Capture(); ValidateDisplayedScene(); }
                await Task.Delay(16);
                if (viewer.PublishedRenderVersion > beforePanZoom)
                    panZoomFrames.Add(viewer.PublishedRenderVersion);
            }
            Check(panZoomFrames.Count >= 2 && pendingSceneSamples > pendingBeforePanZoom,
                name + ": continuous pan and zoom publish multiple synchronized frames while work remains pending");
            viewer.EndInteractiveRender(); Capture();
            await viewer.WaitForRenderAsync(); Capture();
            ValidateDisplayedScene();
            Check(viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.PublishedRenderVersion == viewer.RequestedRenderVersion && !viewer.RenderPending,
                name + ": ending pan and zoom publishes the detailed final camera without losing input");

            // Keep the preceding bitmap visible through a real layout change. Its
            // projection must retain the old image dimensions until replacement.
            var beforeResize = viewer.GetPublishedPathCamera();
            viewer.Width = viewer.ActualWidth - 137;
            viewer.Height = viewer.ActualHeight - 83;
            viewer.UpdateLayout(); Capture();
            ValidateDisplayedScene();
            Check(beforeResize is { } previousCamera && viewer.RenderPending
                && viewer.GetDisplayedCamera() == previousCamera
                && Math.Abs(viewer.ActualWidth - previousCamera.Width) > 100,
                name + ": a pending resize preserves the previous path projection without stretching the bitmap");
            await viewer.WaitForRenderAsync(); Capture();
            ValidateDisplayedScene();
            Check(Math.Abs(viewer.GetDisplayedCamera().Width - viewer.ActualWidth) < 1e-6
                && Math.Abs(viewer.GetDisplayedCamera().Height - viewer.ActualHeight) < 1e-6,
                name + ": completed resize uses the new viewport projection for the whole scene");
            viewer.Width = double.NaN; viewer.Height = double.NaN;
            viewer.UpdateLayout(); Capture();
            await viewer.WaitForRenderAsync(); Capture();

            var camera = new List<double>();
            var cameraUi = new List<double>();
            var closeViews = new List<object>();
            foreach (var view in new[] { "TOP", "FRONT", "ISO", "RIGHT", "TOP", "ISO" })
            {
                watch.Restart(); viewer.SetView(view); Capture(); cameraUi.Add(watch.Elapsed.TotalMilliseconds);
                await viewer.WaitForRenderAsync(); Capture(); camera.Add(watch.Elapsed.TotalMilliseconds);
                ValidateDisplayedScene();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }

            if (expectedMoves is null)
            {
                viewer.SetView("ISO"); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                var normalZoomDirection = viewer.CameraDirection;
                var expectedOrbit = ToolpathViewer.CenteredOrbitForChecks(viewer, 4, 2);
                viewer.OrbitPointer(4, 2);
                await ResolvePointerFocus();
                double normalZoomAngle = Vector3D.AngleBetween(normalZoomDirection, viewer.CameraDirection);
                Check(ToolpathViewer.MatchesOrbitForChecks(viewer, expectedOrbit),
                    name + ": centered pointer motion follows the viewport-sized trackball in world space");
                viewer.EndPointerOrbit();
                viewer.SetView("ISO"); viewer.ZoomInteractive(25);
                viewer.EndInteractiveRender(); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                var closeZoomDirection = viewer.CameraDirection;
                viewer.OrbitPointer(4, 2);
                await ResolvePointerFocus();
                double closeZoomAngle = Vector3D.AngleBetween(closeZoomDirection, viewer.CameraDirection);
                viewer.EndPointerOrbit();
                Check(closeZoomAngle > 0 && Math.Abs(closeZoomAngle - normalZoomAngle) < 1e-8
                    && ToolpathViewer.MatchesOrbitForChecks(viewer, expectedOrbit),
                    name + ": the same pointer drag produces the same camera orientation at normal and maximum zoom");
                await ValidateCloseOrbit("ISO", 24, .7);
                await ValidateCloseOrbit("TOP", 24, -.7);
                await ValidateGeometryOrbitFocus();
                await ValidateFullTurnOrbit();
                await ValidateCursorZoom();
            }

            // These pans put the complete project far outside the viewport. An
            // infinite world grid must still cover every edge at both zoom limits.
            foreach (var view in new[] { "TOP", "ISO", "FRONT", "RIGHT" })
            {
                viewer.SetView(view); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                ValidateDisplayedScene();
                viewer.PanInteractive(viewer.ActualWidth * 6, -viewer.ActualHeight * 5);
                viewer.ZoomInteractive(.001);
                viewer.EndInteractiveRender(); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                ValidateDisplayedScene();
                viewer.PanInteractive(-1_000_000, 1_000_000);
                viewer.ZoomInteractive(1_000_000);
                viewer.EndInteractiveRender(); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                ValidateDisplayedScene();
                Check(true, name + ": " + view + " grid reaches all viewport edges after large pans and both zoom limits");
            }
            foreach (double elevation in new[] { 1e-8, .149, .151, -.149, -.151 })
            {
                viewer.SetView("FRONT");
                viewer.ZoomInteractive(25);
                viewer.OrbitInteractive(.7, elevation);
                viewer.EndInteractiveRender(); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                ValidateDisplayedScene();
                ValidateCameraBasis();
            }
            Check(true, name + ": maximum-zoom shallow views on both sides of the grid-plane switch remain finite, bounded and fully covered");
            viewer.SetView("FRONT"); Capture();
            viewer.SetView("TOP"); Capture();
            await viewer.WaitForRenderAsync();
            Check(viewer.PublishedRenderVersion == viewer.RequestedRenderVersion && !viewer.RenderPending,
                name + ": rapid camera changes publish only the latest completed view");
            Check(beats > 0, name + ": the UI dispatcher continues servicing input-priority ticks during large-file work");
            timer.Stop();
            var bitmap = Capture();
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(folder, Path.GetFileNameWithoutExtension(name) + "-top.png"))) png.Save(stream);
            measurements.Add(new { name, characters = source.Length, commands = program.Lines.Count,
                durationHours = program.EstimatedDuration.TotalHours, parseMs, allocatedBytes,
                initialMs, playbackMs = playback, cameraMs = camera, cameraUiMs = cameraUi,
                framesPublishedDuringContinuousOrbit = dragFrames.Count,
                framesPublishedDuringContinuousPanZoom = panZoomFrames.Count,
                closeViews,
                synchronizedSceneSamples = sceneSamples, synchronizedPendingSceneSamples = pendingSceneSamples,
                maximumUiGapMs = maximumUiGap, inputTicks = beats, viewer.RenderedSegmentCount,
                viewer.RenderMilliseconds, retainedManagedBytes = GC.GetTotalMemory(false) });
            File.WriteAllText(Path.Combine(folder, "performance-measurements.json"),
                JsonSerializer.Serialize(measurements, new JsonSerializerOptions { WriteIndented = true }));
            viewer.SetView("FRONT"); Capture();
            viewer.SetProgram(null); Capture();
            await viewer.WaitForRenderAsync();
            Check(!viewer.RenderPending && viewer.RenderedSegmentCount == 0,
                name + ": clearing the file cancels rendering and discards the old path image");

            async Task ValidateCursorZoom()
            {
                viewer.SetView("ISO"); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                var point = program.Segments.First(segment => !segment.Rapid).End;
                var cursor = viewer.ProjectDisplayedPoint(point);
                Require((cursor - new Point(viewer.ActualWidth / 2, viewer.ActualHeight / 2)).Length > 10,
                    "cursor zoom tests a real off-center cut");
                double maximumError = 0;
                for (int direction = 0; direction < 2; direction++)
                {
                    for (int i = 0; i < 6; i++)
                    {
                        viewer.ZoomInteractive(direction == 0 ? 1.5 : 1 / 1.5, cursor);
                        Capture(); ValidateDisplayedScene();
                        maximumError = Math.Max(maximumError, (viewer.ProjectDisplayedPoint(point) - cursor).Length);
                        await Task.Delay(16);
                    }
                    viewer.EndInteractiveRender(); Capture();
                    await viewer.WaitForRenderAsync(); Capture(); ValidateDisplayedScene();
                    maximumError = Math.Max(maximumError, (viewer.ProjectDisplayedPoint(point) - cursor).Length);
                    SaveCloseScreenshot(direction == 0 ? "cursor-zoom-in" : "cursor-zoom-out");
                }
                Check(maximumError < 1e-5 && Math.Abs(viewer.ZoomFactor - 1) < 1e-9,
                    name + ": zoom in/out keeps the original cutting point beneath the cursor during pending and completed frames");
                closeViews.Add(new { view = "cursor-zoom", maximumAnchorErrorPixels = maximumError });
            }

            async Task ValidateCloseOrbit(string view, int halfSteps, double verticalPixels)
            {
                viewer.SetView(view); viewer.ZoomInteractive(25);
                if (view == "ISO") viewer.PanInteractive(viewer.ActualWidth * .18, -viewer.ActualHeight * .13);
                viewer.EndInteractiveRender(); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                ValidateDisplayedScene();
                if (view == "ISO")
                {
                    var pannedCamera = viewer.GetDisplayedCamera();
                    viewer.OrbitPointer(0, 0);
                    viewer.EndPointerOrbit(); Capture();
                    await viewer.WaitForRenderAsync(); Capture();
                    ValidateDisplayedScene();
                    Check(new[] { program.Min, program.Max, new AxisPosition(0, 0, 0) }.All(position =>
                        (viewer.ProjectDisplayedPoint(position) - pannedCamera.Project(position)).Length < 1e-5),
                        name + ": starting orbit after an off-center pan preserves the visible project position");
                }
                var originalCamera = viewer.GetDisplayedCamera();
                viewer.BeginPointerOrbit();
                await ResolvePointerFocus();
                var originalFocus = viewer.OrbitCenter;
                var originalDirection = viewer.CameraDirection;
                var originalUp = viewer.CameraUp;
                long initialVersion = viewer.PublishedRenderVersion;
                var interactiveFrames = new HashSet<long>();
                double largestPixelError = 0, largestPointerStepDegrees = 0;
                int pendingBefore = pendingSceneSamples;
                for (int i = 0; i < halfSteps * 2; i++)
                {
                    int direction = i < halfSteps ? 1 : -1;
                    var previousDirection = viewer.CameraDirection;
                    viewer.OrbitPointer(1.25 * direction, verticalPixels * direction);
                    largestPointerStepDegrees = Math.Max(largestPointerStepDegrees,
                        Vector3D.AngleBetween(previousDirection, viewer.CameraDirection));
                    ValidateCameraBasis();
                    if (i % 8 == 0) { Capture(); ValidateDisplayedScene(); }
                    await Task.Delay(16);
                    if (viewer.PublishedRenderVersion > initialVersion && viewer.RenderIsInteractive)
                    {
                        interactiveFrames.Add(viewer.PublishedRenderVersion);
                        largestPixelError = Math.Max(largestPixelError, viewer.RenderPixelError);
                        Require(double.IsFinite(viewer.RenderPixelError) && viewer.RenderPixelError <= 2 + 1e-9,
                            "maximum-zoom interactive geometry stays within its two-pixel error budget");
                    }
                    if (i == halfSteps - 1) SaveCloseScreenshot(view.ToLowerInvariant() + "-drag");
                }
                Check(interactiveFrames.Count > 0 && pendingSceneSamples > pendingBefore,
                    name + ": close " + view + " small pointer drags and reversals publish synchronized frames before release");
                Check((viewer.CameraDirection - originalDirection).Length < 1e-9
                    && (viewer.CameraUp - originalUp).Length < 1e-9
                    && Math.Abs(viewer.ZoomFactor - 25) < 1e-9,
                    name + ": close " + view + " pointer reversals restore the full camera orientation and zoom");
                viewer.EndPointerOrbit(); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                ValidateDisplayedScene();
                var finalCamera = viewer.GetDisplayedCamera();
                Check(!viewer.RenderPending && viewer.PublishedViewVersion == viewer.DesiredViewVersion
                    && !viewer.RenderIsInteractive && finalCamera.Center == new Vector3D(originalFocus.X, originalFocus.Y, originalFocus.Z)
                    && finalCamera.PanX == originalCamera.PanX && finalCamera.PanY == originalCamera.PanY
                    && finalCamera.Scale == originalCamera.Scale && double.IsFinite(viewer.RenderPixelError)
                    && viewer.RenderPixelError <= .85 + 1e-9,
                    name + ": close " + view + " release refines the returned view without changing focus or scale");
                SaveCloseScreenshot(view.ToLowerInvariant() + "-released");
                closeViews.Add(new { view, zoom = viewer.ZoomFactor, framesDuringDrag = interactiveFrames.Count,
                    largestPointerStepDegrees, largestInteractivePixelError = largestPixelError,
                    finalPixelError = viewer.RenderPixelError, finalSegments = viewer.RenderedSegmentCount });
            }

            async Task ValidateFullTurnOrbit()
            {
                foreach (double zoom in new[] { 1d, 25d })
                foreach (int sign in new[] { -1, 1 })
                {
                    string face = sign < 0 ? "BOTTOM" : "TOP";
                    viewer.SetView(face); viewer.ZoomInteractive(zoom); Capture();
                    var initialDirection = viewer.CameraDirection;
                    var initialRight = viewer.CameraRight;
                    var initialUp = viewer.CameraUp;
                    const int steps = 32;
                    double angle = Math.PI * 2 / steps;
                    double radius = Math.Floor(Math.Min(viewer.ActualWidth, viewer.ActualHeight) / 2);
                    double pixels = sign * radius * Math.Sin(angle);

                    // The first outward drag must survive both a pending source
                    // frame and release before that frame resolves the pivot.
                    viewer.BeginPointerOrbit(); viewer.OrbitPointer(0, pixels);
                    Require(viewer.CameraDirection != initialDirection, "pole crossing starts with the first input packet");
                    viewer.EndPointerOrbit(); Capture();
                    await viewer.WaitForRenderAsync(); Capture();
                    Check(!viewer.OrbitFocusPending && viewer.CameraDirection.Y > 0
                        && Math.Abs(Vector3D.DotProduct(initialDirection, viewer.CameraDirection) - Math.Cos(angle)) < 1e-9
                        && viewer.CameraUp.Z < 0 && (viewer.CameraRight - initialRight).Length < 1e-9,
                        name + $": {face} at {zoom}x continues toward Back after an early-released pending drag");
                    ValidateDisplayedScene();

                    viewer.BeginPointerOrbit();
                    await ResolvePointerFocus();
                    Require(!viewer.OrbitFocusPending, "full turn resolves the settled pole-crossing view's source focus");
                    var pivot = viewer.OrbitCenter;
                    double maximumPivotError = 0;
                    for (int step = 1; step < steps; step++)
                    {
                        var previousDirection = viewer.CameraDirection;
                        var previousUp = viewer.CameraUp;
                        // The radians API tests uninterrupted full camera turns.
                        viewer.OrbitInteractive(0, sign * angle);
                        ValidateCameraBasis();
                        Require(Math.Abs(Vector3D.AngleBetween(previousDirection, viewer.CameraDirection) - 360d / steps) < 1e-7
                            && Math.Abs(Vector3D.AngleBetween(previousUp, viewer.CameraUp) - 360d / steps) < 1e-7
                            && (viewer.CameraRight - initialRight).Length < 1e-9 && viewer.OrbitCenter == pivot,
                            "every full-turn step advances smoothly without a pole clamp, basis flip or pivot change");
                        if (step % 8 == 7)
                        {
                            Capture(); ValidateDisplayedScene();
                            await viewer.WaitForRenderAsync(); Capture(); ValidateDisplayedScene();
                            maximumPivotError = Math.Max(maximumPivotError,
                                (viewer.ProjectDisplayedPoint(pivot) - new Point(viewer.ActualWidth / 2, viewer.ActualHeight / 2)).Length);
                            if (zoom == 25 && sign < 0 && step < steps - 1)
                                SaveCloseScreenshot($"bottom-through-{(step + 1) * 360 / steps}-degrees");
                        }
                        await Task.Delay(16);
                    }
                    viewer.EndPointerOrbit(); Capture();
                    await viewer.WaitForRenderAsync(); Capture(); ValidateDisplayedScene();
                    Check((viewer.CameraDirection - initialDirection).Length < 1e-9
                        && (viewer.CameraUp - initialUp).Length < 1e-9 && (viewer.CameraRight - initialRight).Length < 1e-9
                        && maximumPivotError < 1e-5 && viewer.OrbitCenter == pivot,
                        name + $": {face} at {zoom}x completes 360 degrees with a stable centered pivot and synchronized grid");
                    SaveCloseScreenshot($"full-turn-{face.ToLowerInvariant()}-{zoom}x");
                }
            }

            async Task ValidateGeometryOrbitFocus()
            {
                // Pointer motion advances while the detail depth is picked from the original camera.
                viewer.SetView("FRONT"); viewer.ZoomInteractive(25); Capture();
                var pendingDirection = viewer.CameraDirection;
                viewer.BeginPointerOrbit(); viewer.OrbitPointer(20, -10);
                Check(viewer.OrbitFocusPending && viewer.CameraDirection != pendingDirection,
                    name + ": an orbit started during a pending camera render rotates immediately");
                var pendingWatch = Stopwatch.StartNew();
                while (viewer.OrbitFocusPending && pendingWatch.Elapsed < TimeSpan.FromSeconds(5))
                    await Task.Delay(20);
                Check(!viewer.OrbitFocusPending && (viewer.CameraDirection - pendingDirection).Length > 1e-6,
                    name + ": the completed detail-depth pick preserves the pointer rotation");
                viewer.EndPointerOrbit(); Capture();
                await viewer.WaitForRenderAsync(); Capture();

                viewer.SetView("RIGHT"); viewer.ZoomInteractive(25); Capture();
                var releasedOrbit = ToolpathViewer.CenteredOrbitForChecks(viewer, 18, 8);
                viewer.BeginPointerOrbit(); viewer.OrbitPointer(18, 8); viewer.EndPointerOrbit();
                Require(viewer.OrbitFocusPending, "release-before-focus check starts with unresolved depth");
                Capture(); await viewer.WaitForRenderAsync(); Capture();
                Check(!viewer.OrbitFocusPending && !viewer.RenderPending
                    && ToolpathViewer.MatchesOrbitForChecks(viewer, releasedOrbit),
                    name + ": releasing before focus resolves retains queued pointer motion exactly once");

                viewer.SetView("BACK"); viewer.ZoomInteractive(25); Capture();
                viewer.BeginPointerOrbit(); viewer.OrbitPointer(30, -20);
                var directionBeforeFit = viewer.CameraDirection;
                Require(viewer.OrbitFocusPending, "fit-cancellation check starts with unresolved depth");
                viewer.Fit(); Capture(); await viewer.WaitForRenderAsync(); Capture();
                Check(!viewer.OrbitFocusPending && !viewer.RenderPending
                    && viewer.CameraDirection == directionBeforeFit && viewer.ZoomFactor == 1,
                    name + ": fitting during a detail-depth pick preserves the visible orientation and cancels the pick");

                // Near FRONT makes depth errors conspicuous: the old bounding-box
                // focus plane can be far behind a visible foreground cutting pass.
                viewer.SetView("FRONT"); viewer.OrbitInteractive(.15, .12);
                viewer.EndInteractiveRender(); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                var cameraBeforePan = viewer.GetDisplayedCamera();
                var foregroundDirection = viewer.CameraDirection;
                Vector3D foregroundPoint = default;
                double foregroundDepth = double.NegativeInfinity;
                await Task.Run(() =>
                {
                    foreach (var segment in program.Segments)
                    {
                        if (segment.Rapid) continue;
                        var midpoint = new Vector3D((segment.Start.X + segment.End.X) / 2,
                            (segment.Start.Y + segment.End.Y) / 2, (segment.Start.Z + segment.End.Z) / 2);
                        if (midpoint.Z > 0 || midpoint.X < program.Min.X + (program.Max.X - program.Min.X) * .25
                            || midpoint.X > program.Min.X + (program.Max.X - program.Min.X) * .75
                            || midpoint.Y < program.Min.Y + (program.Max.Y - program.Min.Y) * .25
                            || midpoint.Y > program.Min.Y + (program.Max.Y - program.Min.Y) * .75) continue;
                        double depth = Vector3D.DotProduct(midpoint - cameraBeforePan.Center, foregroundDirection);
                        if (depth > foregroundDepth) { foregroundDepth = depth; foregroundPoint = midpoint; }
                    }
                });
                Require(double.IsFinite(foregroundDepth), "geometry focus test has a real interior carving segment at Z <= 0");
                var foreground = new AxisPosition(foregroundPoint.X, foregroundPoint.Y, foregroundPoint.Z);
                var foregroundScreen = cameraBeforePan.Project(foreground);
                viewer.PanInteractive(viewer.ActualWidth / 2 - foregroundScreen.X,
                    viewer.ActualHeight / 2 - foregroundScreen.Y);
                viewer.ZoomInteractive(25); viewer.EndInteractiveRender(); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                ValidateDisplayedScene();
                var oldFocusCamera = viewer.GetDisplayedCamera();
                viewer.BeginPointerOrbit();
                await ResolvePointerFocus();
                var pivot = viewer.OrbitCenter;
                var pivotVector = new Vector3D(pivot.X, pivot.Y, pivot.Z);
                Require(!viewer.OrbitFocusPending, "the matching close view resolves its source-accurate orbit focus");

                // This source scan is deliberately confined to the opt-in harness.
                // Verify the selected center-ray depth against unsimplified cuts.
                double nearestCutSquared = double.PositiveInfinity;
                await Task.Run(() =>
                {
                    foreach (var segment in program.Segments)
                    {
                        if (segment.Rapid) continue;
                        var first = new Vector3D(segment.Start.X, segment.Start.Y, segment.Start.Z);
                        var delta = new Vector3D(segment.End.X - segment.Start.X,
                            segment.End.Y - segment.Start.Y, segment.End.Z - segment.Start.Z);
                        double fraction = delta.LengthSquared > 0
                            ? Math.Clamp(Vector3D.DotProduct(pivotVector - first, delta) / delta.LengthSquared, 0, 1) : 0;
                        nearestCutSquared = Math.Min(nearestCutSquared, (pivotVector - first - delta * fraction).LengthSquared);
                    }
                });
                double pivotSourceErrorPixels = Math.Sqrt(nearestCutSquared) * oldFocusCamera.Scale;
                double resolvedDepthPixels = Math.Abs(Vector3D.DotProduct(pivotVector - oldFocusCamera.Center,
                    viewer.CameraDirection)) * oldFocusCamera.Scale;
                Check(pivotSourceErrorPixels < 1e-4 && resolvedDepthPixels > 2,
                    name + ": close near-front orbit pivots at real foreground cut depth instead of the old focus plane");
                var originalDirection = viewer.CameraDirection;
                var originalUp = viewer.CameraUp;
                double maximumCenterError = 0;
                for (int i = 0; i < 24; i++)
                {
                    int sign = i < 12 ? 1 : -1;
                    viewer.OrbitPointer(sign * 70, sign * 25);
                    Require(viewer.OrbitCenter == pivot && !viewer.OrbitFocusPending,
                        "orbit focus remains frozen for the whole pointer gesture");
                    ValidateCameraBasis();
                    if (i % 4 == 0)
                    {
                        Capture(); ValidateDisplayedScene();
                        var point = viewer.ProjectDisplayedPoint(pivot);
                        maximumCenterError = Math.Max(maximumCenterError,
                            (point - new Point(viewer.ActualWidth / 2, viewer.ActualHeight / 2)).Length);
                    }
                    await Task.Delay(16);
                    if (i == 11) SaveCloseScreenshot("foreground-orbit-drag");
                }
                viewer.EndPointerOrbit(); Capture();
                await viewer.WaitForRenderAsync(); Capture();
                ValidateDisplayedScene();
                maximumCenterError = Math.Max(maximumCenterError,
                    (viewer.ProjectDisplayedPoint(pivot) - new Point(viewer.ActualWidth / 2, viewer.ActualHeight / 2)).Length);
                Check(maximumCenterError < 1e-5 && viewer.OrbitCenter == pivot
                    && (viewer.CameraDirection - originalDirection).Length < 1e-9
                    && (viewer.CameraUp - originalUp).Length < 1e-9,
                    name + ": foreground geometry stays centered through large reversed drags and release");
                SaveCloseScreenshot("foreground-orbit-released");
                closeViews.Add(new { view = "foreground-focus", pivotSourceErrorPixels, resolvedDepthPixels,
                    maximumCenterErrorPixels = maximumCenterError });
            }

            async Task ResolvePointerFocus()
            {
                // Wait for the asynchronously selected detail depth before checking pivot stability.
                var deadline = Stopwatch.StartNew();
                while (viewer.OrbitFocusPending)
                {
                    if (deadline.Elapsed > TimeSpan.FromSeconds(5))
                        throw new TimeoutException("Pointer source focus did not complete within five seconds.");
                    await Task.Delay(1);
                }
            }

            void SaveCloseScreenshot(string suffix)
            {
                var image = Capture();
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                using var output = File.Create(Path.Combine(folder,
                    Path.GetFileNameWithoutExtension(name) + "-close-" + suffix + ".png"));
                encoder.Save(output);
            }

            void ValidateCameraBasis()
            {
                var direction = viewer.CameraDirection;
                var right = viewer.CameraRight;
                var up = viewer.CameraUp;
                bool Unit(Vector3D value) => double.IsFinite(value.X) && double.IsFinite(value.Y)
                    && double.IsFinite(value.Z) && Math.Abs(value.LengthSquared - 1) < 1e-9;
                Require(Unit(direction) && Unit(right) && Unit(up)
                    && Math.Abs(Vector3D.DotProduct(direction, right)) < 1e-9
                    && Math.Abs(Vector3D.DotProduct(direction, up)) < 1e-9
                    && Math.Abs(Vector3D.DotProduct(right, up)) < 1e-9
                    && (Vector3D.CrossProduct(right, up) - direction).Length < 1e-9,
                    "interactive camera basis stays finite, orthonormal and right-handed");
            }

            void ValidateDisplayedScene()
            {
                Require(viewer.GetPublishedPathCamera() is not null, "scene validation has a published path");
                var pathCamera = viewer.GetPublishedPathCamera()!.Value;
                Require(viewer.GetDisplayedCamera() == pathCamera,
                    "displayed grid and marker camera exactly matches the visible path frame");
                foreach (var position in new[] { program.Min, program.Max, new AxisPosition(0, 0, 0),
                    new AxisPosition(program.Min.X + 1.7, program.Max.Y - 3.1, program.Min.Z + 2.3) })
                {
                    // Deliberately independent of ToolpathCamera.Project.
                    double x = position.X - pathCamera.Center.X, y = position.Y - pathCamera.Center.Y,
                        z = position.Z - pathCamera.Center.Z;
                    var expected = new Point(pathCamera.Width / 2 + pathCamera.PanX + pathCamera.Scale
                        * (x * pathCamera.Right.X + y * pathCamera.Right.Y + z * pathCamera.Right.Z),
                        pathCamera.Height / 2 + pathCamera.PanY - pathCamera.Scale
                        * (x * pathCamera.Up.X + y * pathCamera.Up.Y + z * pathCamera.Up.Z));
                    Require((viewer.ProjectDisplayedPoint(position) - expected).Length < 1e-5,
                        "overlay projection agrees with the published raster camera for world points");
                }

                var lines = viewer.GetDisplayedGridLines();
                double width = viewer.ActualWidth, height = viewer.ActualHeight;
                Require(lines.Count is > 3 and <= 512, "grid generation stays bounded with visible lines");
                var normal = Vector3D.CrossProduct(pathCamera.Right, pathCamera.Up);
                Vector3D u = new(1, 0, 0), v = new(0, 1, 0);
                var gridOrigin = new AxisPosition(0, 0, Math.Min(0, program.Min.Z));
                if (Math.Abs(normal.Z) < .15)
                {
                    gridOrigin = new AxisPosition(0, 0, 0);
                    v = new Vector3D(0, 0, 1);
                    if (Math.Abs(normal.X) > Math.Abs(normal.Y)) u = new Vector3D(0, 1, 0);
                }
                Vector ScreenAxis(Vector3D axis) => new(Vector3D.DotProduct(axis, pathCamera.Right),
                    -Vector3D.DotProduct(axis, pathCamera.Up));
                var axisU = ScreenAxis(u); axisU.Normalize();
                var axisV = ScreenAxis(v); axisV.Normalize();
                var origin = viewer.ProjectDisplayedPoint(gridOrigin);
                bool left = false, rightEdge = false, top = false, bottom = false;
                foreach (var line in lines)
                {
                    var vector = line.End - line.Start;
                    Require(vector.Length > 1e-5, "grid lines have nonzero clipped length");
                    vector.Normalize();
                    Require(Math.Min(Math.Abs(Vector.CrossProduct(vector, axisU)),
                        Math.Abs(Vector.CrossProduct(vector, axisV))) < 1e-6,
                        "visible grid directions match the visible path camera");
                    if (line.IsAxis)
                        Require(Math.Abs(Vector.CrossProduct(origin - line.Start, vector)) < 1e-4,
                            "visible grid axes remain anchored to the projected world origin");
                    foreach (var point in new[] { line.Start, line.End })
                    {
                        Require(double.IsFinite(point.X) && double.IsFinite(point.Y)
                            && point.X >= -1e-6 && point.X <= width + 1e-6
                            && point.Y >= -1e-6 && point.Y <= height + 1e-6,
                            "grid endpoints remain finite and inside the current viewport");
                        left |= Math.Abs(point.X) < 1e-6;
                        rightEdge |= Math.Abs(point.X - width) < 1e-6;
                        top |= Math.Abs(point.Y) < 1e-6;
                        bottom |= Math.Abs(point.Y - height) < 1e-6;
                    }
                }
                Require(left && rightEdge && top && bottom, "world grid reaches all four viewport edges");
                sceneSamples++;
                if (viewer.RenderPending) pendingSceneSamples++;
            }

            void Require(bool condition, string description)
            {
                if (!condition) throw new InvalidOperationException(name + ": " + description);
            }
        }

        RenderTargetBitmap Capture()
        {
            viewer.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)viewer.ActualWidth, (int)viewer.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(viewer);
            bitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), new byte[4], 4, 0);
            return bitmap;
        }
    }

    private static string RasterSource(int count)
    {
        var source = new StringBuilder("G21G90G17G94G54\nG1F277.8\n", count * 28);
        for (int move = 0; move < count; move++)
        {
            int row = move / 1000, column = move % 1000;
            double x = (row % 2 == 0 ? column : 999 - column) * .1;
            double y = row * .02, z = -2 - Math.Sin(x * .1) * .1;
            source.Append(CultureInfo.InvariantCulture, $"X{x:0.0}Y{y:0.00}Z{z:0.000}\n");
        }
        return source.ToString();
    }
}
