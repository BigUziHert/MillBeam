using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    /// <summary>Real composition/capture checks in an isolated offline viewport.</summary>
    internal static async Task<IReadOnlyList<string>> ValidateInteractionSchedulingAsync()
    {
        var checks = new List<string>();
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Interaction scheduling check: " + description);
            checks.Add(description);
        }

        var viewer = new ToolpathViewer();
        var window = new Window
        {
            Title = "MillBeam interaction scheduling checks (offline)", Content = viewer,
            Width = 1000, Height = 700, ShowInTaskbar = false, ShowActivated = false
        };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Loaded += (_, _) => loaded.TrySetResult();
        window.Show();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        bool keepPressure = false;
        try
        {
            var program = await Task.Run(() => BuildRetainedRapidFixture(65_536));
            viewer.SetProgram(program);
            viewer.SetView("TOP");
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await viewer._gpuRapidPreparationTask.WaitAsync(TimeSpan.FromSeconds(15));
            if (!viewer.UsesGpuRendering || !viewer.GpuRapidPathAvailable)
            {
                string reason = viewer.GpuFallbackReason ?? viewer.GpuRapidFallbackReason ?? "native GPU unavailable";
                if (Environment.GetEnvironmentVariable("MILLBEAM_REQUIRE_GPU_TESTS") == "1")
                    Check(false, "native cut and retained rapid surfaces are required: " + reason);
                checks.Add("SKIP optional interaction scheduling GPU checks: " + reason);
                return checks;
            }

            Check(viewer.CaptureMouse() && viewer.IsMouseCaptured,
                "the offline scheduling fixture holds real WPF mouse capture");
            viewer.BeginPointerOrbit(new Point(viewer.ActualWidth / 2, viewer.ActualHeight / 2));
            viewer.OrbitPointer(0, 0);
            await PassiveReady();
            Check(viewer.GpuRapidDisplayMode == "GpuInteractive" && !viewer.OrbitFocusPending,
                "the captured fixture resolves its source focus and publishes both native layers");
            CheckCapturedWaitPolicy();

            var expected = viewer._orbitOrientation;
            var published = viewer.GetPublishedPathCamera();
            long publishedVersion = viewer.PublishedViewVersion;
            long visualInvalidations = viewer.GeometryVisualInvalidationCount;
            long renderVisuals = viewer.RenderVisualCount;
            long timerRestarts = viewer.DetailTimerRestartCount;
            Point previous = default;
            Task? sharedWaiter = null;
            bool retainedOneWaiter = true;
            const int burst = 1024;
            for (int index = 0; index <= burst; index++)
            {
                var position = index == burst ? new Point(47, -31)
                    : new Point((index & 1) == 0 ? 420 : -420, (index & 2) == 0 ? 190 : -190);
                var delta = position - previous;
                var center = viewer._orbitTrackballCenter;
                expected = TrackballOrbit(expected, viewer._orbitDragPosition, viewer._orbitDragPosition + delta,
                    viewer.ActualWidth, viewer.ActualHeight, center);
                viewer.OrbitPointer(delta.X, delta.Y);
                previous = position;
                sharedWaiter ??= viewer._renderTask;
                retainedOneWaiter &= ReferenceEquals(sharedWaiter, viewer._renderTask);
            }
            Check(viewer.GeometryVisualInvalidationCount == visualInvalidations + 1
                && viewer.RenderVisualCount == renderVisuals,
                "1,025 wide reversals wake WPF once and keep the latest camera without rebuilding the scene per packet");
            Check(retainedOneWaiter && viewer.RenderPending
                && viewer.GetPublishedPathCamera() == published && viewer.PublishedViewVersion == publishedVersion,
                "the reversal burst preserves its existing task and displayed camera until WPF can publish the latest view");
            Check(MatchesOrbitForChecks(viewer, (expected.Direction, expected.Right, expected.Up)) && viewer._detailTimer.IsEnabled
                && viewer.DetailTimerRestartCount == timerRestarts + burst + 1,
                "coalesced reversals retain the exact final trackball orientation and the original per-input detail-timer restart behavior");

            // Do not call RequestPathRender, UpdateLayout, or OnRender here. Normal
            // WPF invalidation and composition must make progress without test pumping.
            await PassiveReady();
            Check(viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.GetPublishedPathCamera() is { } current && SameProjection(current, viewer.CurrentCamera())
                && viewer._gpuFrameScheduled && viewer._gpuFrameReady is null,
                "normal WPF rendering publishes the latest burst camera and retains a single callback throughout capture");
            CheckScene();

            long stationaryVersion = viewer.PublishedViewVersion;
            await Task.Delay(220);
            Check(viewer.IsMouseCaptured && viewer.RenderIsInteractive && viewer._detailTimer.IsEnabled
                && viewer.DetailTimerRestartCount == timerRestarts + burst + 1 && viewer.PublishedViewVersion == stationaryVersion,
                "the original detail timer leaves a stationary captured drag interactive without publishing redundant frames");
            await CheckBoundedCompositorWait();

            viewer.ReleaseMouseCapture();
            Check(!viewer.IsMouseCaptured && !viewer._pointerOrbitActive && !viewer._interactiveRender
                && viewer.GpuRapidSettledPending,
                "capture loss ends the gesture while keeping approximate rapid pixels identified until exact settlement");
            await PassiveReady();
            await CheckExactSettled("capture release");
            bool settledInteractive = viewer._interactiveRender;
            viewer._interactiveRender = true;
            try
            {
                Check(!viewer.IsMouseCaptured
                    && !viewer.CanBrieflyWaitForGpuCompositor(),
                    "uncaptured orbit leaves compositor polling nonblocking");
            }
            finally { viewer._interactiveRender = settledInteractive; }

            viewer.ZoomWheel(-120, new Point(viewer.ActualWidth / 2, viewer.ActualHeight / 2));
            Check(!viewer.IsMouseCaptured && viewer.CanBrieflyWaitForGpuCompositor(),
                "wheel zoom can make one bounded cut-surface wait without capturing the mouse");
            viewer.PanInteractive(1, 0);
            Check(!viewer.CanBrieflyWaitForGpuCompositor(),
                "the next non-wheel gesture clears the wheel wait policy");
            viewer.ZoomWheel(120, new Point(viewer.ActualWidth / 2, viewer.ActualHeight / 2));
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(!viewer.CanBrieflyWaitForGpuCompositor(),
                "full-detail settlement after wheel zoom polls the surfaces without waiting");

            var cutsOnly = await Task.Run(() => GCodeParser.Parse("G21\nG1F600\n"
                + BuildGpuFixture().SourceText.Replace("G0", "G1", StringComparison.Ordinal),
                "captured-focus-cuts-only-generated.nc"));
            viewer.SetProgram(cutsOnly);
            viewer.SetView("TOP");
            viewer.ZoomInteractive(3);
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(viewer.UsesGpuRendering && viewer._gpuRenderer is { Rapids.Length: 0 }
                && viewer.GetOrbitFocusCompletionPriority(viewer.CurrentCamera()) == DispatcherPriority.Input,
                "the real GPU cuts-only fixture admits input-priority focus completion before the pressure test");
            Check(viewer.CaptureMouse(), "the isolated viewport can begin another captured gesture after settlement");
            var beforeFocus = (viewer.CameraDirection, viewer.CameraRight, viewer.CameraUp);
            long queries = viewer.CompletedOrbitFocusQueries;
            viewer.BeginPointerOrbit(new Point(viewer.ActualWidth / 2, viewer.ActualHeight / 2));
            Check(viewer.OrbitFocusPending, "a GPU re-grab queues a fresh unsimplified source-depth query");
            var pressureDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pressureWatch = Stopwatch.StartNew();
            int pressureInputs = 0;
            double pressureX = 0;
            keepPressure = true;
            void InputPacket()
            {
                if (!keepPressure) return;
                if (!viewer.OrbitFocusPending)
                {
                    keepPressure = false;
                    pressureDone.TrySetResult(true);
                    return;
                }
                if (pressureWatch.Elapsed > TimeSpan.FromSeconds(2))
                {
                    keepPressure = false;
                    pressureDone.TrySetResult(false);
                    return;
                }
                double delta = (pressureInputs++ & 1) == 0 ? 3 : -3;
                pressureX += delta;
                viewer.OrbitPointer(delta, 0);
                // Exactly one queued packet at a time: finite test pressure without
                // a backlog or spinning inside a dispatcher callback. Background
                // focus publication cannot run until this chain finishes; Input can.
                viewer.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(InputPacket));
            }
            InputPacket();
            bool completedDuringPressure = await pressureDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            keepPressure = false;
            Check(completedDuringPressure && pressureInputs > 0 && viewer.CompletedOrbitFocusQueries == queries + 1,
                "focus completion remains serviceable while a bounded stream of Input-priority pointer packets is still arriving");
            var afterPressure = CenteredOrbitForChecks(beforeFocus, pressureX, 0, viewer.ActualWidth, viewer.ActualHeight);
            Check(MatchesOrbitForChecks(viewer, afterPressure) && !viewer.OrbitFocusPending,
                "focus publication applies all coalesced input exactly once under dispatcher pressure");
            await PassiveReady();
            viewer.ReleaseMouseCapture();
            await PassiveReady();
            Check(viewer.UsesGpuRendering && !viewer.RenderIsInteractive && !viewer.RenderPending
                && viewer.PublishedViewVersion == viewer.DesiredViewVersion && !viewer._gpuFrameScheduled
                && viewer.GetPublishedPathCamera() is { } released && SameProjection(released, viewer.CurrentCamera()),
                "the pressured cuts-only re-grab settles its exact latest camera without a pending composition callback");
            await CheckPrecisionFallback();
            viewer.SetProgram(program);
            viewer.SetView("TOP");
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await CheckExactSettled("retained rapid restoration after the pressured cuts-only orbit");
            await CheckOrdinaryCpuRapids();
        }
        finally
        {
            keepPressure = false;
            if (viewer.IsMouseCaptured) viewer.ReleaseMouseCapture();
            viewer.SetProgram(null);
            window.Close();
        }
        return checks;

        async Task PassiveReady()
        {
            var deadline = Stopwatch.StartNew();
            while (viewer.RenderPending)
            {
                var pending = viewer._renderTask;
                if (!pending.IsCompleted) await pending.WaitAsync(TimeSpan.FromSeconds(15));
                if (!viewer.RenderPending) break;
                if (deadline.Elapsed > TimeSpan.FromSeconds(15))
                    throw new TimeoutException("Pointer-scheduled composition did not publish the latest camera.");
                await Task.Delay(1);
            }
        }

        void CheckCapturedWaitPolicy()
        {
            Check(viewer.IsMouseCaptured && viewer._interactiveRender && viewer.CanBrieflyWaitForGpuCompositor(),
                "captured interactive GPU rendering enables the bounded compositor-wait policy");
            bool interactive = viewer._interactiveRender;
            viewer._interactiveRender = false;
            try
            {
                Check(!viewer.CanBrieflyWaitForGpuCompositor(),
                    "settled rendering remains nonblocking even while pointer capture is held");
            }
            finally { viewer._interactiveRender = interactive; }
        }

        void CheckScene()
        {
            var marker = viewer.OrbitCenter;
            viewer.SetToolPosition(marker);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen()) viewer.OnRender(context);
            var camera = viewer.GetDisplayedCamera();
            var drawings = RetainedRapidDrawings(visual.Drawing).ToArray();
            var images = drawings.OfType<ImageDrawing>().Select(item => item.ImageSource).ToArray();
            int rapid = Array.FindIndex(images, image => ReferenceEquals(image, viewer._gpuRapidRenderer!.Image));
            int cut = Array.FindIndex(images, image => ReferenceEquals(image, viewer._gpuRenderer!.Image));
            var markerDrawing = drawings.OfType<GeometryDrawing>().FirstOrDefault(item =>
                item.Geometry is EllipseGeometry { RadiusX: 6, RadiusY: 6 });
            Check(SameProjection(camera, viewer.CurrentCamera()) && viewer._gridCacheKey?.Camera == camera
                && viewer._gpuRapidOverlayCamera is { } rapidCamera && SameProjection(camera, rapidCamera)
                && markerDrawing?.Geometry is EllipseGeometry ellipse && (ellipse.Center - camera.Project(marker)).Length < 1e-7
                && rapid >= 0 && cut > rapid,
                "the coalesced scene uses one latest camera for grid, marker, rapid layer and cut layer in the original order");
        }

        async Task CheckBoundedCompositorWait()
        {
            var cuts = viewer._gpuRenderer!;
            var rapids = viewer._gpuRapidRenderer!;
            var cutImage = cuts.Image;
            var rapidImage = rapids.Image;
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var availability = typeof(D3DImage).GetField("_canWriteEvent", fields);
            var lockCount = typeof(D3DImage).GetField("_lockCount", fields);
            if (availability?.GetValue(cutImage) is not ManualResetEvent cutReady
                || availability.GetValue(rapidImage) is not ManualResetEvent rapidReady || lockCount is null)
            {
                if (Environment.GetEnvironmentVariable("MILLBEAM_REQUIRE_GPU_TESTS") == "1")
                    Check(false, "bounded compositor contention requires compatible WPF synchronization fields");
                checks.Add("SKIP bounded compositor contention: incompatible WPF synchronization fields");
                return;
            }
            // Drain genuine compositor ownership before controlling its availability
            // signal. Every call below exercises D3DImage.TryLock, not a mock renderer.
            cutImage.Lock(); cutImage.Unlock(); rapidImage.Lock(); rapidImage.Unlock();
            byte[] oldCuts = cuts.CopyPixelsForChecks(), oldRapids = rapids.CopyPixelsForChecks();
            var oldCamera = viewer.GetPublishedPathCamera();
            long oldRenderVersion = viewer.PublishedRenderVersion, oldViewVersion = viewer.PublishedViewVersion;
            var candidate = viewer.CurrentCamera() with { PanX = viewer.CurrentCamera().PanX + 13 };
            var dpi = VisualTreeHelper.GetDpi(viewer);
            bool Balanced() => Convert.ToUInt32(lockCount.GetValue(cutImage)) == 0
                && Convert.ToUInt32(lockCount.GetValue(rapidImage)) == 0;
            void CheckUntouched(string context) => Check(
                oldCuts.AsSpan().SequenceEqual(cuts.CopyPixelsForChecks())
                && oldRapids.AsSpan().SequenceEqual(rapids.CopyPixelsForChecks())
                && viewer.GetPublishedPathCamera() == oldCamera
                && viewer.PublishedRenderVersion == oldRenderVersion && viewer.PublishedViewVersion == oldViewVersion,
                context + ": busy surfaces leave both native images and published camera metadata unchanged");
            try
            {
                cutReady.Reset();
                var watch = Stopwatch.StartNew();
                bool first = cuts.Render(candidate, dpi.DpiScaleX, dpi.DpiScaleY, briefCompositorWait: true);
                bool second = cuts.Render(candidate, dpi.DpiScaleX, dpi.DpiScaleY, briefCompositorWait: true);
                Check(!first && !second && Balanced() && watch.Elapsed < TimeSpan.FromMilliseconds(100),
                    "consecutive one-millisecond cut-surface requests return when busy and balance every failed D3DImage lock");
                CheckUntouched("single cut-layer timeout");

                watch.Restart();
                first = ToolpathGpuRenderer.RenderPair(cuts, rapids, candidate, dpi.DpiScaleX, dpi.DpiScaleY,
                    out bool firstRapidBusy, briefCompositorWait: true);
                second = ToolpathGpuRenderer.RenderPair(cuts, rapids, candidate, dpi.DpiScaleX, dpi.DpiScaleY,
                    out bool secondRapidBusy, briefCompositorWait: true);
                Check(!first && !second && !firstRapidBusy && !secondRapidBusy && Balanced()
                    && watch.Elapsed < TimeSpan.FromMilliseconds(100),
                    "paired one-millisecond requests stop at a busy first surface with both lock counts balanced");
                viewer.PanInteractive(13, -6);
                long cutMisses = viewer.GpuSurfaceLockMissCount;
                viewer._insideGpuFrame = true;
                try
                {
                    Check(viewer.TryRequestGpuRender() && viewer.GpuSurfaceLockMissCount == cutMisses + 1
                        && Balanced(),
                        "the real viewer publication route leaves balanced locks when its cut surface is busy");
                }
                finally { viewer._insideGpuFrame = false; }
                CheckUntouched("paired first-layer timeout");

                cutReady.Set();
                rapidReady.Reset();
                watch.Restart();
                first = ToolpathGpuRenderer.RenderPair(cuts, rapids, candidate, dpi.DpiScaleX, dpi.DpiScaleY,
                    out firstRapidBusy, briefCompositorWait: true);
                second = ToolpathGpuRenderer.RenderPair(cuts, rapids, candidate, dpi.DpiScaleX, dpi.DpiScaleY,
                    out secondRapidBusy, briefCompositorWait: true);
                Check(!first && !second && firstRapidBusy && secondRapidBusy && Balanced()
                    && watch.Elapsed < TimeSpan.FromMilliseconds(100),
                    "a busy second paired surface returns without advancing the available first surface or leaking either lock");
                long rapidMisses = viewer.GpuRapidSurfaceLockMissCount;
                viewer._insideGpuFrame = true;
                try
                {
                    Check(viewer.TryRequestGpuRender() && viewer.GpuRapidSurfaceLockMissCount == rapidMisses + 1
                        && Balanced(),
                        "the real viewer publication route leaves balanced locks when its rapid surface is busy");
                }
                finally { viewer._insideGpuFrame = false; }
                CheckUntouched("paired second-layer contention");
            }
            finally { cutReady.Set(); rapidReady.Set(); }
            viewer.PanInteractive(13, -6);
            await PassiveReady();
            Check(viewer.PublishedRenderVersion > oldRenderVersion && viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.GetPublishedPathCamera() is { } recovered && SameProjection(recovered, viewer.CurrentCamera())
                && Balanced() && !oldRapids.AsSpan().SequenceEqual(rapids.CopyPixelsForChecks()),
                "captured rendering recovers from bounded cut and rapid contention with new pixels and one latest camera");
        }

        async Task CheckExactSettled(string context)
        {
            Check(!viewer.RenderPending && !viewer.RenderIsInteractive && !viewer.GpuRapidSettledPending
                && viewer.GpuRapidDisplayMode == "CpuFull" && viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.GetPublishedPathCamera() is { } published && SameProjection(published, viewer.CurrentCamera())
                && !viewer._gpuFrameScheduled && viewer._gpuFrameReady is null,
                context + ": latest full-detail camera settles with no outstanding callback");
            var camera = viewer.GetPublishedPathCamera()!.Value;
            var image = viewer._gpuRapids!.Image;
            var reference = new ToolpathRenderWorker.RapidLayer(image.PixelWidth, image.PixelHeight,
                Math.Min(image.PixelWidth / camera.Width, image.PixelHeight / camera.Height),
                parallelPreparation: false, tightenRows: false);
            await Task.Run(() => reference.Prepare(viewer._gpuRenderer!.Rapids, camera, CancellationToken.None));
            reference.Publish();
            Check(RetainedRapidPixels(image).AsSpan().SequenceEqual(RetainedRapidPixels(reference.Image)),
                context + ": settled rapid pixels match independent legacy serial preparation byte for byte");
        }

        async Task CheckPrecisionFallback()
        {
            var renderer = viewer._gpuRenderer!;
            Check(renderer.ProjectionError(viewer.CurrentCamera()) <= .05 && renderer.Rapids.Length == 0
                && viewer.GetOrbitFocusCompletionPriority(viewer.CurrentCamera()) == DispatcherPriority.Input,
                "the settled cuts-only fixture has GPU-safe projection and input-priority focus before a precision fallback");
            Check(viewer.CaptureMouse(), "the precision fallback check begins with real pointer capture");
            viewer.PanInteractive(1e12, -1e12);
            Check(renderer.ProjectionError(viewer.CurrentCamera()) > .05
                && viewer.GetOrbitFocusCompletionPriority(viewer.CurrentCamera()) == DispatcherPriority.Background,
                "the extreme captured pan selects background focus completion with its double-precision rendering fallback");
            viewer.RequestPathRender();
            var cpuTask = viewer._renderTask;
            var cpuCancellation = viewer._viewRenderCancellation;
            Check(!cpuTask.IsCompleted && viewer._renderAwaiting && viewer._renderRequestInteractive
                && cpuCancellation is { IsCancellationRequested: false } && !viewer._gpuFrameScheduled,
                "precision rejection starts a real interactive CPU worker rather than a GPU frame waiter");
            long invalidations = viewer.GeometryVisualInvalidationCount;
            bool sameWorker = true;
            for (int index = 0; index < 1024; index++)
            {
                viewer.PanInteractive((index & 1) == 0 ? 7 : -5, (index & 2) == 0 ? -3 : 2);
                sameWorker &= ReferenceEquals(cpuTask, viewer._renderTask);
            }
            Check(sameWorker && !cpuTask.IsCompleted && ReferenceEquals(cpuCancellation, viewer._viewRenderCancellation)
                && !cpuCancellation!.IsCancellationRequested && !viewer._gpuFrameScheduled
                && viewer.GeometryVisualInvalidationCount == invalidations + 1024,
                "1,024 captured precision-fallback inputs preserve the running CPU task and cancellation token without replacing its waiter");
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(viewer.IsMouseCaptured && !viewer.UsesGpuRendering && viewer.RenderIsInteractive
                && !viewer.RenderPending && viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.GetPublishedPathCamera() is { } published && SameProjection(published, viewer.CurrentCamera())
                && ReferenceEquals(renderer, viewer._gpuRenderer),
                "a captured wait follows CPU work to the latest fallback camera without losing the retained GPU device");
            viewer.ReleaseMouseCapture();
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(!viewer.RenderPending && !viewer.RenderIsInteractive && viewer._pathFrame is { Interactive: false }
                && viewer.PublishedViewVersion == viewer.DesiredViewVersion && !viewer._gpuFrameScheduled,
                "precision-fallback release completes full CPU detail without a stranded composition waiter");
            viewer.Fit();
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(viewer.UsesGpuRendering && ReferenceEquals(renderer, viewer._gpuRenderer)
                && renderer.ProjectionError(viewer.CurrentCamera()) <= .05
                && viewer.GetOrbitFocusCompletionPriority(viewer.CurrentCamera()) == DispatcherPriority.Input,
                "returning from precision fallback restores input-priority focus and GPU rendering with the original source geometry");
        }

        async Task CheckOrdinaryCpuRapids()
        {
            // Exercise the independently selectable CPU rapid fallback with the same small file.
            viewer.SetProgram(null);
            viewer = new ToolpathViewer { ForceCpuRapids = true };
            window.Content = viewer;
            window.UpdateLayout();
            viewer.SetProgram(await Task.Run(() => BuildRetainedRapidFixture(16_000)));
            viewer.SetView("TOP");
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(viewer.UsesGpuRendering && viewer._gpuRenderer!.Rapids.Length == 16_000
                && !viewer.GpuRapidPathAvailable
                && viewer.GetOrbitFocusCompletionPriority(viewer.CurrentCamera()) == DispatcherPriority.Background,
                "GPU cuts with an ordinary CPU rapid layer retain background focus completion and early visual-driven preparation");
            Check(viewer.CaptureMouse(), "the ordinary rapid-layer check begins with real pointer capture");
            viewer.PanInteractive(5, -2);
            viewer.RequestPathRender();
            var work = viewer._gpuRapidWork;
            var waiter = viewer._renderTask;
            Check(work is { Ready: false } && !work.Cancellation.IsCancellationRequested && !waiter.IsCompleted,
                "ordinary rapids start real CPU preparation immediately when the visual requests the first camera");
            long invalidations = viewer.GeometryVisualInvalidationCount;
            bool retainedWork = true;
            for (int index = 0; index < 128; index++)
            {
                viewer.PanInteractive((index & 1) == 0 ? 3 : -2, (index & 2) == 0 ? 2 : -1);
                retainedWork &= ReferenceEquals(work, viewer._gpuRapidWork) && ReferenceEquals(waiter, viewer._renderTask);
            }
            Check(retainedWork && work is { Ready: false } && !work.Cancellation.IsCancellationRequested
                && viewer.GeometryVisualInvalidationCount == invalidations,
                "ordinary rapid input preserves its running preparation and waiter instead of adding a composition-only start delay");
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(viewer.IsMouseCaptured && viewer.UsesGpuRendering && viewer._gpuRapidWork is null
                && viewer.PublishedViewVersion == viewer.DesiredViewVersion && !viewer.RenderPending,
                "captured ordinary rapid preparation publishes the newest requested camera without starvation");
            viewer.ReleaseMouseCapture();
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await CheckExactSettled("ordinary CPU rapid release");
        }
    }
}
