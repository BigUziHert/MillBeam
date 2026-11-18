using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    /// <summary>Real native publication and exact-settle checks; no machine connection.</summary>
    internal static async Task<IReadOnlyList<string>> ValidateRetainedGpuRapidsAsync()
    {
        var checks = new List<string>();
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Retained GPU rapid check: " + description);
            checks.Add(description);
        }

        var viewer = new ToolpathViewer();
        var window = new Window { Title = "MillBeam retained GPU rapid checks (offline)", Content = viewer,
            Width = 800, Height = 520, ShowInTaskbar = false, ShowActivated = false };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Loaded += (_, _) => loaded.TrySetResult();
        window.Show();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var program = await Task.Run(() => BuildRetainedRapidFixture(65_536));
            viewer.SetProgram(program); viewer.SetView("TOP");
            await Ready();
            await viewer._gpuRapidPreparationTask.WaitAsync(TimeSpan.FromSeconds(15));
            if (!viewer.UsesGpuRendering)
            {
                if (Environment.GetEnvironmentVariable("MILLBEAM_REQUIRE_GPU_TESTS") == "1")
                    Check(false, "native cuts are required: " + viewer.GpuFallbackReason);
                checks.Add("SKIP retained GPU rapid integration: native cuts unavailable: " + viewer.GpuFallbackReason);
                return checks;
            }
            Check(viewer.GpuRapidDisplayMode == "CpuFull" && !viewer.GpuRapidSettledPending,
                "initial settled display uses an exact CPU rapid layer before interaction");
            await CheckExactSettled("initial display");

            viewer.PanInteractive(7, -3);
            await Ready();
            if (viewer.GpuRapidDisplayMode != "GpuInteractive"
                && Environment.GetEnvironmentVariable("MILLBEAM_REQUIRE_GPU_TESTS") != "1")
            {
                checks.Add("SKIP optional retained GPU rapid device: " + viewer.GpuRapidFallbackReason);
                return checks;
            }
            Check(viewer.GpuRapidDisplayMode == "GpuInteractive" && viewer.RenderIsInteractive
                && viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.GetPublishedPathCamera() == viewer.CurrentCamera(),
                "eligible interaction publishes GPU rapids with the latest cut camera and view version");
            var renderer = viewer._gpuRenderer!;
            Check(renderer.Rapids.Length == 65_536 && renderer.Rapids.All(segment => segment.StartsStroke)
                && viewer.GpuRapidVertexBytes == 65_536L * 128
                && viewer.GpuRapidKnownBufferBytes <= 64L * 1024 * 1024,
                "the dense singleton fixture retains bounded source geometry without dropping rapid strokes");
            CheckRetainedRapidSupport(viewer._gpuRapidRenderer!.CopyPixelsForChecks(), viewer._gpuRapidRenderer.Image,
                viewer.CurrentCamera(), renderer.Rapids.Take(6).ToArray(), viewer.GpuRapidProjectionError, Check);
            CheckLayerOrder();
            await CheckSecondSurfaceBusy();
            await CheckReleaseAndRenewedInteraction();

            viewer.PanInteractive(-11, 5); await Ready();
            var beforeHidden = viewer._gpuRapidRenderer!.CopyPixelsForChecks();
            viewer.ShowRapids = false;
            viewer.PanInteractive(19, -8); await Ready();
            Check(viewer.GpuRapidDisplayMode == "Hidden" && viewer._gpuRapidWork is null
                && beforeHidden.AsSpan().SequenceEqual(viewer._gpuRapidRenderer.CopyPixelsForChecks()),
                "hidden navigation advances cuts without drawing or preparing retained rapids");
            viewer.ShowRapids = true; await Ready();
            Check(viewer.GpuRapidDisplayMode == "GpuInteractive"
                && viewer.PublishedViewVersion == viewer.DesiredViewVersion,
                "restoring visible rapids republishes the current GPU camera instead of stale hidden pixels");
            viewer.EndInteractiveRender();
            Check(viewer.GpuRapidDisplayMode == "GpuInteractive" && viewer.GpuRapidSettledPending && viewer.RenderPending,
                "mouse-up does not relabel the still-displayed approximate rapid surface as exact settled output");
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await CheckExactSettled("after hide-show and mouse-up");

            await CheckPairFailure();
            await CheckDeviceRecovery(program);
            // Failure disables this program's optional rapid device; loading again
            // supplies a fresh generation before the replacement/cancellation check.
            viewer.SetProgram(program); viewer.SetView("TOP"); await Ready();
            await viewer._gpuRapidPreparationTask.WaitAsync(TimeSpan.FromSeconds(15));
            await CheckProgramReplacementDuringRelease();
            await CheckEligibility(program);
        }
        finally
        {
            viewer.SetProgram(null);
            window.Close();
        }
        return checks;

        async Task Ready()
        {
            window.UpdateLayout();
            viewer._detailTimer.Stop();
            var deadline = Stopwatch.StartNew();
            while (viewer.RenderPending)
            {
                viewer.UpdateScale(); viewer.RequestPathRender();
                await viewer._renderTask.WaitAsync(TimeSpan.FromSeconds(15));
                viewer._detailTimer.Stop();
                if (deadline.Elapsed > TimeSpan.FromSeconds(15))
                    throw new TimeoutException("Retained rapid publication did not complete the latest camera.");
                if (viewer.RenderPending) await Task.Delay(1);
            }
        }

        async Task CheckExactSettled(string context)
        {
            Check(viewer.GpuRapidDisplayMode == "CpuFull" && !viewer.GpuRapidSettledPending
                && !viewer.RenderIsInteractive && !viewer.RenderPending
                && viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.GetPublishedPathCamera() == viewer.CurrentCamera(),
                context + ": exact settling waits for the latest complete CPU rapid camera");
            var camera = viewer.GetPublishedPathCamera()!.Value;
            var image = viewer._gpuRapids!.Image;
            var reference = new ToolpathRenderWorker.RapidLayer(image.PixelWidth, image.PixelHeight,
                Math.Min(image.PixelWidth / camera.Width, image.PixelHeight / camera.Height),
                parallelPreparation: false, tightenRows: false);
            await Task.Run(() => reference.Prepare(viewer._gpuRenderer!.Rapids, camera, CancellationToken.None));
            reference.Publish();
            byte[] expected = RetainedRapidPixels(reference.Image), actual = RetainedRapidPixels(image);
            Check(expected.AsSpan().SequenceEqual(actual)
                && SHA256.HashData(expected).AsSpan().SequenceEqual(SHA256.HashData(actual))
                && actual.Where((_, index) => index % 4 == 3).Any(alpha => alpha != 0),
                context + ": full-resolution settled bytes and SHA-256 match independent legacy serial preparation");
        }

        void CheckLayerOrder()
        {
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen()) viewer.OnRender(drawing);
            var images = RetainedRapidDrawings(visual.Drawing).OfType<ImageDrawing>().Select(item => item.ImageSource).ToArray();
            int rapid = Array.FindIndex(images, image => ReferenceEquals(image, viewer._gpuRapidRenderer!.Image));
            int cuts = Array.FindIndex(images, image => ReferenceEquals(image, viewer._gpuRenderer!.Image));
            Check(rapid >= 0 && cuts > rapid && viewer._displayedCamera == viewer.GetPublishedPathCamera()
                && viewer._gridCacheKey?.Camera == viewer.GetPublishedPathCamera(),
                "retained rapids draw beneath cuts and share the displayed grid camera");
        }

        async Task CheckSecondSurfaceBusy()
        {
            var renderer = viewer._gpuRenderer!;
            var rapidRenderer = viewer._gpuRapidRenderer!;
            var rapid = rapidRenderer.Image;
            var cut = renderer.Image;
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var availability = typeof(D3DImage).GetField("_canWriteEvent", fields);
            var lockCount = typeof(D3DImage).GetField("_lockCount", fields);
            rapid.Lock(); rapid.Unlock(); cut.Lock(); cut.Unlock();
            if (availability?.GetValue(rapid) is not ManualResetEvent canWrite || lockCount is null)
            {
                checks.Add("SKIP deterministic retained second-surface contention: incompatible WPF private fields");
                return;
            }
            byte[] cutBefore = renderer.CopyPixelsForChecks(), rapidBefore = rapidRenderer.CopyPixelsForChecks();
            var cameraBefore = viewer.GetPublishedPathCamera();
            long versionBefore = viewer.PublishedRenderVersion, viewBefore = viewer.PublishedViewVersion;
            long misses = viewer.GpuRapidSurfaceLockMissCount;
            viewer.PanInteractive(13, -6); viewer._detailTimer.Stop(); viewer.UpdateScale();
            viewer._insideGpuFrame = true;
            try
            {
                canWrite.Reset();
                var watch = Stopwatch.StartNew();
                bool first = viewer.TryRequestGpuRender(), second = viewer.TryRequestGpuRender();
                Check(first && second && watch.Elapsed < TimeSpan.FromMilliseconds(100)
                    && viewer.GpuRapidSurfaceLockMissCount == misses + 2
                    && Convert.ToUInt32(lockCount.GetValue(cut)) == 0
                    && Convert.ToUInt32(lockCount.GetValue(rapid)) == 0,
                    "consecutive busy second GPU surfaces return without waiting or leaking either D3DImage lock");
                Check(cutBefore.AsSpan().SequenceEqual(renderer.CopyPixelsForChecks())
                    && rapidBefore.AsSpan().SequenceEqual(rapidRenderer.CopyPixelsForChecks())
                    && viewer.PublishedRenderVersion == versionBefore && viewer.PublishedViewVersion == viewBefore
                    && viewer.GetPublishedPathCamera() == cameraBefore && viewer.GpuRapidDisplayMode == "GpuInteractive",
                    "a busy second GPU surface leaves both native images and all published camera/version metadata unchanged");
            }
            finally { canWrite.Set(); viewer._insideGpuFrame = false; }
            await Ready();
            Check(viewer.PublishedRenderVersion > versionBefore && viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.GetPublishedPathCamera() == viewer.CurrentCamera()
                && Convert.ToUInt32(lockCount.GetValue(cut)) == 0 && Convert.ToUInt32(lockCount.GetValue(rapid)) == 0
                && !rapidBefore.AsSpan().SequenceEqual(rapidRenderer.CopyPixelsForChecks()),
                "second-surface recovery publishes new rapid pixels with the latest cut camera and balanced locks");
        }

        async Task CheckReleaseAndRenewedInteraction()
        {
            var renderer = viewer._gpuRenderer!;
            var rapidRenderer = viewer._gpuRapidRenderer!;
            using var barrier = BlockFullRapidPreparation(viewer);
            viewer.EndInteractiveRender(); viewer.UpdateScale(); viewer.RequestPathRender();
            var work = viewer._gpuRapidWork ?? throw new InvalidOperationException("Settling did not start CPU rapid work.");
            var cancellation = work.Cancellation.Token;
            await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!work.Ready && viewer.GpuRapidSettledPending && viewer.GpuRapidDisplayMode == "GpuInteractive",
                "a running exact CPU settle preserves the visibly approximate GPU state until publication");
            viewer.PanInteractive(-17, 9); viewer._detailTimer.Stop(); viewer.RequestPathRender();
            await Ready();
            Check(cancellation.IsCancellationRequested && ReferenceEquals(viewer._gpuRapidWork, work)
                && !work.Ready && viewer.GpuRapidDisplayMode == "GpuInteractive"
                && viewer.PublishedRenderVersion > work.Version
                && viewer.PublishedViewVersion == viewer.DesiredViewVersion,
                "renewed interaction advances GPU output while canceled CPU preparation still owns its buffers");
            long version = viewer.PublishedRenderVersion;
            byte[] cuts = renderer.CopyPixelsForChecks(), rapids = rapidRenderer.CopyPixelsForChecks();
            barrier.Release.Set();
            await work.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Check(viewer._gpuRapidWork is null && barrier.Finished > 0 && viewer.PublishedRenderVersion == version
                && cuts.AsSpan().SequenceEqual(renderer.CopyPixelsForChecks())
                && rapids.AsSpan().SequenceEqual(rapidRenderer.CopyPixelsForChecks()),
                "late canceled CPU completion cannot overwrite newer native images or published versions");
            barrier.RemoveObserver();
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await CheckExactSettled("after canceled settle and renewed interaction");
        }

        async Task CheckProgramReplacementDuringRelease()
        {
            viewer.PanInteractive(3, 2); await Ready();
            using var barrier = BlockFullRapidPreparation(viewer);
            viewer.EndInteractiveRender(); viewer.UpdateScale(); viewer.RequestPathRender();
            var oldWork = viewer._gpuRapidWork ?? throw new InvalidOperationException("Replacement test requires active CPU rapid work.");
            var token = oldWork.Cancellation.Token;
            await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var replacement = await Task.Run(BuildGpuFixture);
            viewer.SetProgram(replacement); viewer.SetView("TOP"); await Ready();
            long published = viewer.PublishedRenderVersion;
            var replacementRenderer = viewer._gpuRenderer!;
            byte[] pixels = replacementRenderer.CopyPixelsForChecks();
            Check(token.IsCancellationRequested && !ReferenceEquals(replacementRenderer, oldWork.Renderer)
                && replacementRenderer.SegmentCount == replacement.Segments.Count(segment => !segment.Rapid),
                "program replacement cancels obsolete exact rapid work and publishes only replacement geometry");
            barrier.Release.Set();
            await oldWork.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Check(barrier.Finished > 0 && viewer.PublishedRenderVersion == published && ReferenceEquals(viewer._gpuRenderer, replacementRenderer)
                && pixels.AsSpan().SequenceEqual(replacementRenderer.CopyPixelsForChecks())
                && viewer.GpuRapidDisplayMode == "CpuFull",
                "obsolete rapid completion cannot restore a disposed native program or mutate replacement publication");
        }

        async Task CheckPairFailure()
        {
            viewer.PanInteractive(4, -7); await Ready();
            long published = viewer.PublishedRenderVersion;
            long publishedView = viewer.PublishedViewVersion;
            var publishedCamera = viewer.GetPublishedPathCamera();
            var cuts = viewer._gpuRenderer!;
            var rapids = viewer._gpuRapidRenderer!;
            var cutImage = cuts.Image;
            var rapidImage = rapids.Image;
            int failures = 0;
            viewer.PanInteractive(9, 4); viewer._detailTimer.Stop(); viewer.UpdateScale();
            // Drain each prior presentation, then return to lock depth zero before
            // production's TryLock. WPF returns false for a nested TryLock even when
            // its caller owns an outer Lock. Do not pump the dispatcher between this
            // drain and the injected draw; the busy-surface check is separate.
            cutImage.Lock(); cutImage.Unlock();
            rapidImage.Lock(); rapidImage.Unlock();
            ToolpathGpuRenderer.AfterFirstPairedDrawForChecks = () =>
            {
                Interlocked.Increment(ref failures);
                throw new COMException("Injected retained rapid second-surface failure", unchecked((int)0x80004005));
            };
            viewer._insideGpuFrame = true;
            try
            {
                string beforeRequest = PairState();
                viewer.RequestPathRender();
                string state = $"hits={failures}, render={published}->{viewer.PublishedRenderVersion}, "
                    + $"view={publishedView}->{viewer.PublishedViewVersion}, mode={viewer.GpuRapidDisplayMode}, "
                    + $"cutFrame={cuts.HasFrame}, rapidFrame={rapids.HasFrame}, fallback={viewer.GpuRapidFallbackReason}, "
                    + $"before=[{beforeRequest}], after=[{PairState()}]";
                Check(failures == 1,
                    "the paired failure fixture reaches the native cut draw exactly once before injecting failure (" + state + ")");
                Check(viewer.PublishedRenderVersion == published && viewer.PublishedViewVersion == publishedView
                    && viewer.GetPublishedPathCamera() == publishedCamera
                    && viewer.GpuRapidDisplayMode != "GpuInteractive"
                    && !cuts.HasFrame && !rapids.HasFrame && viewer._gpuRapidRenderer is null,
                    "failure after the first native draw detaches both surfaces without publishing a mixed camera (" + state + ")");
            }
            finally
            {
                ToolpathGpuRenderer.AfterFirstPairedDrawForChecks = null;
                viewer._insideGpuFrame = false;
            }
            viewer.EndInteractiveRender();
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(viewer.UsesGpuRendering && viewer.GpuRapidFallbackReason is not null,
                "rapid native failure retains GPU cuts and records the CPU rapid fallback reason");
            await CheckExactSettled("after a second-surface native failure");

            string PairState()
            {
                var camera = viewer.CurrentCamera();
                var dpi = VisualTreeHelper.GetDpi(viewer);
                bool eligible = rapids.CanRenderRapids(camera, dpi.DpiScaleX, dpi.DpiScaleY, out long bytes);
                var lockCount = typeof(D3DImage).GetField("_lockCount", BindingFlags.Instance | BindingFlags.NonPublic);
                string Count(D3DImage image) => lockCount?.GetValue(image)?.ToString() ?? "unavailable";
                return $"focusPending={viewer._orbitFocusPending}, gpuPreparing={viewer._gpuPreparing}, "
                    + $"interactive={viewer._interactiveRender}, insideFrame={viewer._insideGpuFrame}, rapidPreparing={viewer._gpuRapidPreparing}, "
                    + $"suspended={viewer._renderSuspended}, dirty={viewer._geometryDirty}, showRapids={viewer.ShowRapids}, "
                    + $"available={viewer.GpuRapidPathAvailable}, eligible={eligible}, bytes={bytes}, "
                    + $"cutError={cuts.ProjectionError(camera):R}, rapidError={rapids.ProjectionError(camera):R}, "
                    + $"forceCpu={viewer.ForceCpuRendering}, forceCpuRapids={viewer.ForceCpuRapids}, unavailable={viewer._gpuUnavailable}, "
                    + $"rapidUnavailable={viewer._gpuRapidUnavailable}, sameCut={ReferenceEquals(cuts, viewer._gpuRenderer)}, "
                    + $"sameRapid={ReferenceEquals(rapids, viewer._gpuRapidRenderer)}, cutMisses={viewer.GpuSurfaceLockMissCount}, "
                    + $"rapidMisses={viewer.GpuRapidSurfaceLockMissCount}, cutLocks={Count(cutImage)}, rapidLocks={Count(rapidImage)}, "
                    + $"cpuWork={viewer._gpuRapidWork is not null}, cpuReady={viewer._gpuRapidWork?.Ready}, "
                    + $"cpuCanceled={viewer._gpuRapidWork?.Cancellation.IsCancellationRequested}, task={viewer._renderTask.Status}, "
                    + $"desiredView={viewer.DesiredViewVersion}, requestedRender={viewer.RequestedRenderVersion}, "
                    + $"camera={camera}, dpi={dpi.DpiScaleX:R}x{dpi.DpiScaleY:R}";
            }
        }

        async Task CheckDeviceRecovery(GCodeProgram source)
        {
            viewer.SetProgram(source);
            viewer.SetView("TOP");
            await Ready();
            var firstRenderer = viewer._gpuRenderer;
            int injected = 0;
            try
            {
                ToolpathGpuRenderer.AfterFirstPairedDrawForChecks = () =>
                {
                    ToolpathGpuRenderer.AfterFirstPairedDrawForChecks = null;
                    injected++;
                    throw new COMException("Simulated lost device", unchecked((int)0x88760868));
                };
                viewer.PanInteractive(3, 2);
                await Ready();
                Check(injected == 1 && viewer._deviceRetryUsed && viewer.UsesGpuRendering
                    && viewer._gpuRenderer is not null && !ReferenceEquals(firstRenderer, viewer._gpuRenderer),
                    "device loss recreates the cut and travel renderer once without reimporting the program");
                ToolpathGpuRenderer.AfterFirstPairedDrawForChecks = () =>
                    throw new COMException("Repeated device loss", unchecked((int)0x88760868));
                viewer.PanInteractive(2, 1);
                await Ready();
                Check(!viewer.UsesGpuRendering && viewer._gpuUnavailable && viewer._pathFrame is not null
                    && viewer.GpuFallbackReason == "Repeated device loss",
                    "repeated device loss falls back to a complete software frame with the diagnostic reason");
            }
            finally { ToolpathGpuRenderer.AfterFirstPairedDrawForChecks = null; }
        }

        async Task CheckEligibility(GCodeProgram eligibleProgram)
        {
            var source = await Task.Run(() => ToolpathGpuRenderer.PrepareGeometry(eligibleProgram, CancellationToken.None).Rapids);
            var prepared = await Task.Run(() => ToolpathGpuRenderer.PrepareRapidGeometry(source, CancellationToken.None));
            Check(prepared is not null, "65,536 singleton strokes are admitted by retained rapid preparation");
            Check(ToolpathGpuRenderer.PrepareRapidGeometry(source[..1], CancellationToken.None) is not null
                && ToolpathGpuRenderer.PrepareRapidGeometry([], CancellationToken.None) is null
                && ToolpathGpuRenderer.PrepareRapidGeometry(new ToolpathGpuRapid[262_145], CancellationToken.None) is null,
                "single rapids qualify while empty and over-budget sets skip native allocation");
            Check(ToolpathGpuRenderer.TryGetRapidBufferBudget(3, 3840, 2160, 0, 0, true, out long fourKBytes, sharedSurface: true)
                && fourKBytes < 1024, "a small 4K rapid set accounts for shared targets without allocating another full-sized surface");
            var connected = source.ToArray(); connected[connected.Length / 2] = connected[connected.Length / 2] with { StartsStroke = false };
            Check(ToolpathGpuRenderer.PrepareRapidGeometry(connected, CancellationToken.None) is not null,
                "connected strokes are eligible for interactive dash rendering");
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            bool cancellationObserved = false;
            try { _ = ToolpathGpuRenderer.PrepareRapidGeometry(source, canceled.Token); }
            catch (OperationCanceledException) { cancellationObserved = true; }
            Check(cancellationObserved, "canceled retained rapid staging cannot create a later native layer");
            Check(ToolpathGpuRenderer.TryGetRapidBufferBudget(250_000, 2184, 1061, 0, 0, true, out long normalBytes)
                && normalBytes <= 64L * 1024 * 1024
                && !ToolpathGpuRenderer.TryGetRapidBufferBudget(250_000, 16_384, 16_384, 2184, 1061, true, out _),
                "the tested weave fits the extra-buffer budget while a huge physical viewport falls back before surface allocation");
            Check(ToolpathGpuRenderer.TryGetRapidBufferBudget(65_536, 800, 520, 0, 0, false, out long singleBytes)
                && ToolpathGpuRenderer.TryGetRapidBufferBudget(65_536, 800, 520, 640, 480, false, out long resizingBytes)
                && resizingBytes >= singleBytes + 640L * 480 * 4,
                "resize budget includes the previous native surface until its replacement succeeds");

            // This real broad rapid geometry deliberately violates its own precision
            // bound while the currently displayed small cut geometry remains precise.
            var broad = Enumerable.Repeat(new ToolpathGpuRapid(new Vector3D(-1_000_000, 0, 0),
                new Vector3D(1_000_000, 0, 0), true), 65_536).ToArray();
            var broadGeometry = await Task.Run(() => ToolpathGpuRenderer.PrepareRapidGeometry(broad, CancellationToken.None));
            var sourceWindow = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(viewer)!;
            using (var broadRenderer = await ToolpathGpuRenderer.CreateRapidAsync(sourceWindow.Handle, broadGeometry!,
                viewer._gpuRenderer!.FocusIndex, CancellationToken.None))
            {
                var camera = viewer.CurrentCamera();
                var dpi = VisualTreeHelper.GetDpi(viewer);
                Check(viewer._gpuRenderer.ProjectionError(camera) <= .05 && broadRenderer.ProjectionError(camera) > .05
                    && !broadRenderer.CanRenderRapids(camera, dpi.DpiScaleX, dpi.DpiScaleY, out _),
                    "a separately imprecise rapid layer cannot borrow the small cut layer's precision admission");
                var shortPhase = camera with { Scale = .015 };
                var longPhase = camera with { Scale = .017 };
                Check(broadRenderer.ProjectionError(longPhase) <= .05
                    && broadRenderer.CanRenderRapids(shortPhase, dpi.DpiScaleX, dpi.DpiScaleY, out _)
                    && !broadRenderer.CanRenderRapids(longPhase, dpi.DpiScaleX, dpi.DpiScaleY, out _),
                    "long projected dash phase is rejected independently even when endpoint precision remains admissible");
            }

            var connectedProgram = await Task.Run(() => BuildRetainedRapidFixture(65_536, connected: true));
            viewer.SetProgram(connectedProgram); viewer.SetView("TOP");
            viewer.PanInteractive(3, 1); await Ready();
            Check(viewer.UsesGpuRendering && viewer.GpuRapidDisplayMode == "GpuInteractive" && viewer._gpuRapidRenderer is not null,
                "connected source runs publish hardware-rendered cuts and rapid lines during interaction");
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await CheckExactSettled("connected source fallback");

            viewer.SetProgram(GCodeParser.Parse("G21G90G0X0Y0Z0\nG1F600X20Y0\nG0X20Y20\nG0X0Y20", "small-chained.nc"));
            viewer.SetView("TOP"); viewer.PanInteractive(1, 1);
            await Ready();
            Check(viewer.GpuRapidDisplayMode == "GpuInteractive" && viewer._gpuRapidRenderer is { UsesCutSurface: true },
                "a small chained job shares the cut device and surface during input");
            byte[] withRapids = viewer._gpuRenderer!.CopyPixelsForChecks();
            var smallCamera = viewer.GetPublishedPathCamera();
            viewer.ShowRapids = false; await Ready();
            byte[] withoutRapids = viewer._gpuRenderer.CopyPixelsForChecks();
            Check(!withRapids.AsSpan().SequenceEqual(withoutRapids) && viewer.GetPublishedPathCamera() == smallCamera,
                "hiding travel redraws the shared surface and preserves the cut camera");
            viewer.ShowRapids = true; await Ready();
            Check(withRapids.AsSpan().SequenceEqual(viewer._gpuRenderer.CopyPixelsForChecks()),
                "re-enabling shared-surface travel restores its pixels");
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await CheckExactSettled("shared cut and travel surface");
            var oldCuts = viewer._gpuRenderer;
            var layer = viewer._gpuRapids!;
            var observer = typeof(ToolpathRenderWorker.RapidLayer).GetField("_workerObserver", BindingFlags.Instance | BindingFlags.NonPublic)!;
            try
            {
                observer.SetValue(layer, new Action<int, bool>((_, entering) =>
                {
                    if (entering) throw new InvalidOperationException("Simulated rapid bitmap failure");
                }));
                viewer.PanInteractive(4, 3);
                viewer.EndInteractiveRender();
                await Ready();
                Check(ReferenceEquals(viewer._gpuRenderer, oldCuts) && viewer.UsesGpuRendering
                    && viewer._gpuRapidWork is null && viewer._rapidRasterFailure == "Simulated rapid bitmap failure"
                    && !viewer.HasCurrentGpuRapidLayer && viewer.PublishedViewVersion == viewer.DesiredViewVersion,
                    "a failed rapid raster reports its error and preserves the latest hardware cut frame");
            }
            finally { observer.SetValue(layer, null); }


            viewer.SetProgram(null);
            viewer = new ToolpathViewer { ForceCpuRapids = true };
            window.Content = viewer; window.UpdateLayout();
            viewer.SetProgram(eligibleProgram); viewer.SetView("TOP");
            viewer.PanInteractive(5, -2); await Ready();
            Check(viewer.UsesGpuRendering && viewer.GpuRapidDisplayMode != "GpuInteractive" && viewer._gpuRapidRenderer is null,
                "the same-binary CPU-rapid switch preserves GPU cuts and bypasses retained rapid allocation");
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await CheckExactSettled("same-binary CPU rapid switch");
        }
    }

    private sealed class RetainedRapidBarrier : IDisposable
    {
        private readonly ToolpathRenderWorker.RapidLayer _layer;
        private readonly FieldInfo _observer;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new();
        private int _finished;
        internal int Finished => Volatile.Read(ref _finished);
        internal RetainedRapidBarrier(ToolpathRenderWorker.RapidLayer layer)
        {
            _layer = layer;
            _observer = typeof(ToolpathRenderWorker.RapidLayer).GetField("_workerObserver", BindingFlags.Instance | BindingFlags.NonPublic)!;
            _observer.SetValue(layer, new Action<int, bool>((_, starting) =>
            {
                if (starting)
                {
                    Entered.TrySetResult();
                    if (!Release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("Retained rapid test barrier was not released.");
                }
                else Interlocked.Increment(ref _finished);
            }));
        }
        internal void RemoveObserver() => _observer.SetValue(_layer, null);
        public void Dispose()
        {
            // Do not dispose the wait handle while a failed assertion's worker can still use it.
            Release.Set(); RemoveObserver();
        }
    }

    private static RetainedRapidBarrier BlockFullRapidPreparation(ToolpathViewer viewer)
    {
        var camera = viewer.CurrentCamera();
        var dpi = VisualTreeHelper.GetDpi(viewer);
        var size = GetGpuRapidRasterSize(camera.Width, camera.Height, dpi.DpiScaleX, dpi.DpiScaleY,
            false, viewer._gpuRenderer!.Rapids.Length, Environment.ProcessorCount);
        return new RetainedRapidBarrier(viewer.GetGpuRapidLayer(size, true));
    }

    private static byte[] RetainedRapidPixels(BitmapSource image)
    {
        var pixels = new byte[checked(image.PixelWidth * image.PixelHeight * 4)];
        image.CopyPixels(pixels, image.PixelWidth * 4, 0);
        return pixels;
    }

    private static IEnumerable<Drawing> RetainedRapidDrawings(Drawing drawing)
    {
        yield return drawing;
        if (drawing is DrawingGroup group)
            foreach (var child in group.Children)
            foreach (var descendant in RetainedRapidDrawings(child)) yield return descendant;
    }

    private static GCodeProgram BuildRetainedRapidFixture(int count, bool connected = false)
    {
        (double X1, double Y1, double X2, double Y2)[] strokes =
        [(-80, -35, 80, -35), (80, -20, -80, -20), (-50, -60, -50, 60),
            (-25, 60, -25, -60), (-10, -55, 65, 20), (65, 45, -10, -30)];
        var text = new StringBuilder("G21G90\nG1F600\n");
        for (int index = 0; index < count; index++)
        {
            var line = strokes[index % strokes.Length];
            text.Append(CultureInfo.InvariantCulture, $"{(connected && index > 0 ? "G0" : "G1")}X{line.X1}Y{line.Y1}Z0\nG0X{line.X2}Y{line.Y2}\n");
        }
        return GCodeParser.Parse(text.ToString(), "retained-rapid-publication-generated.nc");
    }

    private static void CheckRetainedRapidSupport(byte[] pixels, D3DImage image, ToolpathCamera camera,
        ToolpathGpuRapid[] strokes, double projectionError, Action<bool, string> check)
    {
        double sx = image.PixelWidth / camera.Width, sy = image.PixelHeight / camera.Height;
        double pixelScale = Math.Min(sx, sy), support = .5 * pixelScale + .5 + 2 * projectionError * Math.Max(sx, sy) + .005;
        var projected = strokes.Select(stroke => (First: Project(stroke.Start), Last: Project(stroke.End))).ToArray();
        Point Project(Vector3D world)
        {
            var point = camera.Project(new AxisPosition(world.X, world.Y, world.Z));
            return new Point(point.X * sx, point.Y * sy);
        }
        static double Distance(Point point, Point first, Point last)
        {
            Vector span = last - first;
            double fraction = span.LengthSquared == 0 ? 0 : Math.Clamp(Vector.Multiply(point - first, span) / span.LengthSquared, 0, 1);
            return (point - (first + span * fraction)).Length;
        }
        int coverage = 0, outside = 0, colorError = 0;
        for (int index = 0; index < pixels.Length / 4; index++)
        {
            int at = index * 4, alpha = pixels[at + 3];
            if (alpha == 0) continue;
            coverage++;
            var point = new Point(index % image.PixelWidth, index / image.PixelWidth);
            if (projected.All(line => Distance(point, line.First, line.Last) > support)) outside++;
            colorError = Math.Max(colorError, Math.Abs(pixels[at] - (199 * alpha + 127) / 255));
            colorError = Math.Max(colorError, Math.Abs(pixels[at + 1] - (184 * alpha + 127) / 255));
            colorError = Math.Max(colorError, Math.Abs(pixels[at + 2] - (165 * alpha + 127) / 255));
        }
        check(coverage > 100 && outside == 0 && colorError <= 1,
            "actual retained rapid pixels have positive gray coverage entirely within source endpoint support");
        int tested = 0;
        for (int stroke = 0; stroke < 4; stroke++)
        {
            var line = projected[stroke];
            var direction = line.Last - line.First; direction.Normalize();
            for (int period = 1; period < 10; period++)
            {
                Point on = line.First + direction * ((period * 7 + 2) * pixelScale);
                Point off = line.First + direction * ((period * 7 + 5) * pixelScale);
                if (projected.Where((_, index) => index != stroke).Any(other =>
                    Distance(on, other.First, other.Last) <= support + 1 || Distance(off, other.First, other.Last) <= support + 1)) continue;
                int Alpha(Point point) => pixels[((int)Math.Round(point.Y) * image.PixelWidth + (int)Math.Round(point.X)) * 4 + 3];
                check(Alpha(on) > 0 && Alpha(off) == 0,
                    $"retained stroke {stroke}, period {period} keeps four-on/three-off dash direction away from binary boundaries");
                tested++;
            }
        }
        check(tested >= 12, "dash verification samples multiple unoccluded periods in both horizontal and vertical directions");
    }
}
