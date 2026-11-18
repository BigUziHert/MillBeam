using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    /// <summary>Opt-in native integration regressions in an isolated window; no machine connection.</summary>
    internal static async Task<IReadOnlyList<string>> ValidateGpuRenderingAsync(bool requireGpu = false)
    {
        requireGpu |= Environment.GetEnvironmentVariable("MILLBEAM_REQUIRE_GPU_TESTS") == "1";
        var checks = new List<string>();
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("GPU viewer check failed: " + description);
            checks.Add(description);
        }
        var viewer = new ToolpathViewer();
        var window = new Window
        {
            Title = "MillBeam GPU regression checks (offline)", Content = viewer,
            Width = 912, Height = 637, ShowInTaskbar = false, ShowActivated = false
        };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Loaded += (_, _) => loaded.TrySetResult();
        window.Show();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

        DrawingGroup DrawScene()
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen()) viewer.OnRender(context);
            return visual.Drawing;
        }
        async Task Ready()
        {
            window.UpdateLayout();
            var deadline = Stopwatch.StartNew();
            while (viewer.RenderPending)
            {
                viewer.UpdateScale();
                viewer.RequestPathRender();
                await viewer._renderTask.WaitAsync(TimeSpan.FromSeconds(10));
                if (deadline.Elapsed > TimeSpan.FromSeconds(10))
                    throw new TimeoutException("GPU viewer did not finish the latest view within 10 seconds.");
                if (viewer.RenderPending) await Task.Delay(1);
            }
            DrawScene();
        }
        void CheckPhysicalSize(string context)
        {
            var dpi = VisualTreeHelper.GetDpi(viewer);
            int width = (int)Math.Round(viewer.ActualWidth * dpi.DpiScaleX);
            int height = (int)Math.Round(viewer.ActualHeight * dpi.DpiScaleY);
            Check(viewer._gpuRenderer!.Image.PixelWidth == width && viewer._gpuRenderer.Image.PixelHeight == height
                && (viewer._gpuRapids is null || viewer._gpuRapids.Image.PixelWidth == width && viewer._gpuRapids.Image.PixelHeight == height),
                context + ": cuts and rapid buffers retain the complete physical-pixel viewport");
        }
        void CheckScene(string context)
        {
            var marker = viewer.OrbitCenter;
            viewer.SetToolPosition(marker);
            var drawing = DrawScene();
            var camera = viewer.GetDisplayedCamera();
            var published = viewer.GetPublishedPathCamera();
            var expected = camera.Project(marker);
            var markerDrawing = Descendants(drawing).OfType<GeometryDrawing>()
                .FirstOrDefault(item => item.Geometry is EllipseGeometry { RadiusX: 6, RadiusY: 6 });
            Check(published.HasValue && SameProjection(camera, published.Value)
                && markerDrawing?.Geometry is EllipseGeometry ellipse && (ellipse.Center - expected).Length < 1e-7
                && viewer._gridCacheKey?.Camera == camera
                && viewer.GetDisplayedGridLines().All(line => line.Start.X >= 0 && line.Start.Y >= 0
                    && line.End.X <= viewer.ActualWidth + 1e-7 && line.End.Y <= viewer.ActualHeight + 1e-7),
                context + ": the displayed marker and clipped grid share the published toolpath camera");
        }

        try
        {
            var program = await Task.Run(BuildGpuFixture);
            viewer.SetProgram(program);
            viewer.SetView("ISO");
            await Ready();
            if (!viewer.UsesGpuRendering)
            {
                string reason = viewer.GpuFallbackReason ?? "a native GPU surface is unavailable";
                if (requireGpu) Check(false, "native GPU initialization is required for this run: " + reason);
                checks.Add("SKIP optional GPU integration checks: " + reason);
                return checks;
            }
            Check(PresentationSource.FromVisual(viewer) is HwndSource
                && viewer._gpuRenderer!.SegmentCount == program.Segments.Count(segment => !segment.Rapid)
                && viewer._gpuRenderer.Rapids.Length == program.Segments.Count(segment => segment.Rapid)
                && viewer.RenderedSegmentCount == program.Segments.Count,
                "a real GPU window retains every generated cut and rapid source segment");
            CheckPhysicalSize("initial display");
            CheckScene("initial display");
            var renderer = viewer._gpuRenderer!;
            var image = renderer.Image;
            var rapidImage = viewer._gpuRapids!.Image;
            long version = viewer.PublishedRenderVersion;
            viewer.ShowRapids = true;
            bool shown = Descendants(DrawScene()).OfType<ImageDrawing>().Any(item => ReferenceEquals(item.ImageSource, rapidImage));
            viewer.ShowRapids = false;
            bool hidden = !Descendants(DrawScene()).OfType<ImageDrawing>().Any(item => ReferenceEquals(item.ImageSource, rapidImage));
            Check(shown && hidden && viewer.PublishedRenderVersion == version
                && ReferenceEquals(renderer.Image, image) && ReferenceEquals(viewer._gpuRapids.Image, rapidImage),
                "rapid visibility changes the displayed layer without redrawing or replacing source buffers");
            viewer.ShowRapids = true;

            // A failed TryLock still increments WPF's lock nesting count. Control its real
            // write-availability event to reproduce consecutive compositor-busy frames.
            var availability = typeof(D3DImage).GetField("_canWriteEvent", BindingFlags.Instance | BindingFlags.NonPublic);
            if (availability?.GetValue(image) is ManualResetEvent canWrite)
            {
                image.Lock(); image.Unlock();
                byte[] before = renderer.CopyPixelsForChecks();
                var camera = viewer.CurrentCamera();
                var dpi = VisualTreeHelper.GetDpi(viewer);
                bool first, second;
                try
                {
                    canWrite.Reset();
                    first = renderer.Render(camera with { PanX = camera.PanX + 20 }, dpi.DpiScaleX, dpi.DpiScaleY);
                    second = renderer.Render(camera with { PanX = camera.PanX - 20 }, dpi.DpiScaleX, dpi.DpiScaleY);
                    viewer.PanInteractive(17, -9);
                    viewer.RequestPathRender();
                    Check(!first && !second && viewer.RenderPending && viewer.PublishedRenderVersion == version
                        && before.SequenceEqual(renderer.CopyPixelsForChecks()),
                        "consecutive busy GPU surfaces neither write pixels nor publish an unfinished camera");
                }
                finally { canWrite.Set(); }
                await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Check(viewer.UsesGpuRendering && !viewer.RenderPending && viewer.PublishedRenderVersion > version
                    && SameProjection(viewer.CurrentCamera(), viewer.GetPublishedPathCamera()!.Value),
                    "render publication recovers after consecutive TryLock misses without a stuck nested lock");
            }
            else checks.Add("SKIP deterministic compositor-busy check: this WPF version exposes no compatible _canWriteEvent field");

            // A layout can invalidate the viewport between queuing a frame and WPF's
            // next composition callback. Callers already awaiting that frame must finish.
            double savedWidth = viewer.Width, savedHeight = viewer.Height;
            double savedMinimumWidth = viewer.MinWidth, savedMinimumHeight = viewer.MinHeight;
            viewer.PanInteractive(3, -2);
            var hiddenWait = viewer.WaitForRenderAsync();
            bool queuedBeforeLayout = viewer._gpuFrameScheduled && !hiddenWait.IsCompleted;
            try
            {
                viewer.MinWidth = viewer.MinHeight = 0;
                viewer.Width = viewer.Height = 0;
                window.UpdateLayout();
                viewer.UpdateScale();
                viewer.RequestPathRender();
                await hiddenWait.WaitAsync(TimeSpan.FromSeconds(10));
                Check(queuedBeforeLayout && viewer.ActualWidth == 0 && viewer.ActualHeight == 0
                    && !viewer.RenderPending && !viewer._gpuFrameScheduled && viewer._gpuFrameReady is null,
                    "a zero-size viewport completes an already queued frame wait and detaches its composition callback");
            }
            finally
            {
                viewer.Width = savedWidth; viewer.Height = savedHeight;
                viewer.MinWidth = savedMinimumWidth; viewer.MinHeight = savedMinimumHeight;
                window.UpdateLayout();
            }
            await Ready();
            Check(viewer.UsesGpuRendering && ReferenceEquals(viewer._gpuRenderer, renderer)
                && !viewer._gpuFrameScheduled && viewer._gpuFrameReady is null
                && SameProjection(viewer.CurrentCamera(), viewer.GetPublishedPathCamera()!.Value),
                "restoring a zero-size viewport republishes the desired camera and leaves no idle composition subscription");

            foreach (double zoom in new[] { 1d, 25d })
            {
                viewer.SetView("TOP");
                viewer.ZoomInteractive(zoom);
                await Ready();
                viewer.BeginPointerOrbit();
                await Ready();
                var pivot = viewer.OrbitCenter;
                var direction = viewer.CameraDirection;
                var right = viewer.CameraRight;
                var up = viewer.CameraUp;
                bool continuous = true;
                string? continuityFailure = null;
                const int steps = 48;
                for (int step = 1; step <= steps; step++)
                {
                    var stepElapsed = Stopwatch.StartNew();
                    viewer.OrbitInteractive(0, Math.PI * 2 / steps);
                    // These direct calls deliberately do not capture the user's
                    // real mouse. Suppress idle release during the continuous turn.
                    viewer._detailTimer.Stop();
                    await Ready();
                    double angle = step * Math.PI * 2 / steps;
                    var expectedDirection = Math.Cos(angle) * direction + Math.Sin(angle) * up;
                    var expectedUp = Math.Cos(angle) * up - Math.Sin(angle) * direction;
                    bool currentStep = viewer.UsesGpuRendering && viewer.RenderIsInteractive
                        && viewer.OrbitCenter == pivot && (viewer.CameraDirection - expectedDirection).Length < 1e-8
                        && (viewer.CameraUp - expectedUp).Length < 1e-8 && (viewer.CameraRight - right).Length < 1e-9
                        && ReferenceEquals(viewer._gpuRenderer, renderer)
                        && viewer.RenderPixelError <= .65
                        && renderer.ProjectionError(viewer.CurrentCamera()) <= .05;
                    continuous &= currentStep;
                    if (!currentStep && continuityFailure is null)
                        continuityFailure = $"step={step}, elapsedMs={stepElapsed.Elapsed.TotalMilliseconds:F1}, GPU={viewer.UsesGpuRendering}, interactive={viewer.RenderIsInteractive}, pivot={viewer.OrbitCenter == pivot}, directionError={(viewer.CameraDirection - expectedDirection).Length}, upError={(viewer.CameraUp - expectedUp).Length}, sameRenderer={ReferenceEquals(viewer._gpuRenderer, renderer)}, pixelError={viewer.RenderPixelError}";
                }
                Check(continuous && (viewer.CameraDirection - direction).Length < 1e-8
                    && (viewer.CameraUp - up).Length < 1e-8 && (viewer.CameraRight - right).Length < 1e-9,
                    $"GPU continuous orbit at {zoom}x advances all 360 degrees with one stable pivot and exact camera basis" + (continuityFailure is null ? "" : " (" + continuityFailure + ")"));
                CheckPhysicalSize($"moving {zoom}x orbit");
                CheckScene($"moving {zoom}x orbit");
                viewer.EndPointerOrbit();
                await Ready();
                Check(!viewer.RenderIsInteractive && !viewer._gpuFrameScheduled,
                    $"releasing the {zoom}x GPU orbit ends interaction and leaves no pending composition callback");
            }

            viewer.SetView("ISO");
            await Ready();
            viewer.PanInteractive(27, -13);
            viewer.ZoomInteractive(2, new Point(viewer.ActualWidth * .37, viewer.ActualHeight * .43));
            var expectedOrbit = CenteredOrbitForChecks(viewer, 18, -7);
            expectedOrbit = CenteredOrbitForChecks(expectedOrbit, 4, 2, viewer.ActualWidth, viewer.ActualHeight);
            var oldCamera = viewer.GetPublishedPathCamera();
            viewer.OrbitPointer(18, -7);
            Check(viewer.OrbitFocusPending && viewer.GetPublishedPathCamera() == oldCamera,
                "GPU pan and cursor zoom queue orbit input while preserving the last displayed camera");
            CheckScene("pending GPU orbit focus");
            viewer.EndPointerOrbit();
            viewer.OrbitPointer(4, 2);
            viewer.EndPointerOrbit();
            await Ready();
            Check(viewer.UsesGpuRendering && !viewer.OrbitFocusPending
                && MatchesOrbitForChecks(viewer, expectedOrbit),
                "GPU focus resolution composes both anchored trackball drags exactly once independently of zoom");
            CheckScene("resolved GPU orbit focus");

            double oldWidth = viewer.ActualWidth, oldHeight = viewer.ActualHeight;
            window.Width += 117; window.Height += 63;
            await WaitFor(() => viewer.ActualWidth != oldWidth && viewer.ActualHeight != oldHeight);
            await Ready();
            CheckPhysicalSize("resized display");
            CheckScene("resized display");

            // Exercise fallback before this worker has received any orbit query.
            // Otherwise the earlier orbit checks already attached the GPU index.
            viewer._renderWorker?.Dispose();
            viewer._renderWorker = null;
            viewer.PanInteractive(1e12, -1e12);
            await Ready();
            Check(!viewer.UsesGpuRendering && viewer.GpuFallbackReason?.Contains("precision", StringComparison.OrdinalIgnoreCase) == true
                && viewer._pathFrame is not null && SameProjection(viewer.CurrentCamera(), viewer.GetPublishedPathCamera()!.Value),
                "an extreme offscreen pan uses double-precision CPU rendering instead of an inaccurate GPU frame");
            Check(viewer._renderWorker?.UsesFocusIndexForChecks(renderer.FocusIndex) == true,
                "a first CPU precision fallback reuses the GPU-prepared focus index without a duplicate source scan");
            viewer.Fit();
            await Ready();
            Check(viewer.UsesGpuRendering && ReferenceEquals(viewer._gpuRenderer, renderer),
                "returning from the precision fallback reuses the complete GPU source geometry");
            viewer.PanInteractive(1e12, 0); viewer.RequestPathRender();
            var obsoleteCpu = viewer._renderTask;
            viewer.Fit();
            await Ready();
            await obsoleteCpu.WaitAsync(TimeSpan.FromSeconds(10));
            Check(viewer.UsesGpuRendering && SameProjection(viewer.CurrentCamera(), viewer.GetPublishedPathCamera()!.Value),
                "a canceled CPU fallback cannot replace a newer GPU camera publication");

            viewer.SetProgram(program); viewer.SetView("TOP"); viewer.ZoomInteractive(3); viewer.UpdateScale(); viewer.RequestPathRender();
            var orbitUpload = viewer._renderTask;
            expectedOrbit = CenteredOrbitForChecks(viewer, 18, -7);
            viewer.OrbitPointer(18, -7);
            Check(viewer._gpuPreparing && viewer.OrbitFocusPending && ReferenceEquals(orbitUpload, viewer._renderTask)
                && !ReferenceEquals(orbitUpload, viewer._focusTask) && MatchesOrbitForChecks(viewer, expectedOrbit),
                "orbit during first display overlaps its focus query with an unfinished native upload");
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(viewer.UsesGpuRendering && !viewer.RenderPending && orbitUpload.IsCompleted
                && MatchesOrbitForChecks(viewer, expectedOrbit)
                && SameProjection(viewer.CurrentCamera(), viewer.GetPublishedPathCamera()!.Value),
                "first-display orbit waits for upload without starving its continuation or dropping queued motion");
            viewer.EndPointerOrbit();
            await Ready();

            // Both features are separated by less than one float ULP at this world origin.
            var tiny = await Task.Run(BuildFarOriginGpuFixture);
            viewer.SetProgram(program); viewer.UpdateScale(); viewer.RequestPathRender();
            var obsoleteUpload = viewer._renderTask;
            Check(viewer._gpuPreparing, "program replacement test begins with asynchronous GPU geometry preparation");
            viewer.SetProgram(tiny); viewer.SetView("TOP");
            await Ready();
            await obsoleteUpload.WaitAsync(TimeSpan.FromSeconds(10));
            Check(viewer.UsesGpuRendering && viewer._gpuRenderer!.Origin.X > 999_998
                && viewer._gpuRenderer.SegmentCount == tiny.Segments.Count(segment => !segment.Rapid),
                "a replacement program rejects old background preparation and publishes only its own GPU geometry");
            var actualDpi = VisualTreeHelper.GetDpi(viewer);
            CheckTinyFeatures(viewer._gpuRenderer!, viewer.CurrentCamera(), actualDpi.DpiScaleX, actualDpi.DpiScaleY, "far-origin detail");
            var tinyCamera = viewer.CurrentCamera();
            var highDpiDeadline = Stopwatch.StartNew();
            while (!viewer._gpuRenderer!.Render(tinyCamera, 1.5, 1.25))
            {
                if (highDpiDeadline.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("High-DPI GPU frame stayed busy.");
                await Task.Delay(1);
            }
            Check(viewer._gpuRenderer.Image.PixelWidth == (int)Math.Round(tinyCamera.Width * 1.5)
                && viewer._gpuRenderer.Image.PixelHeight == (int)Math.Round(tinyCamera.Height * 1.25),
                "noninteger DPI creates the full independently rounded width and height");
            CheckTinyFeatures(viewer._gpuRenderer, tinyCamera, 1.5, 1.25, "far-origin detail at noninteger DPI");
            viewer.InvalidateGeometry();
            await Ready();

            var cullProgram = BuildGpuCullingFixture();
            var hostWindow = ((HwndSource)PresentationSource.FromVisual(viewer)).Handle;
            await CheckDepthColorsAsync(hostWindow, Check);
            Check(await ToolpathGpuRenderer.RejectsWrongThreadCreationForChecksAsync(hostWindow),
                "native device creation rejects a worker thread before allocating a device for the UI window");
            // Two clusters are too far apart for one float origin to resolve the two
            // detail lines. Exactly one native index batch of cuts precedes the rapid.
            var grouped = await Task.Run(() =>
            {
                var text = new StringBuilder("G21G90\nG1F600\n");
                for (int i = 0; i < 16_384; i++)
                    text.AppendLine(i % 2 == 0 ? "G1X-1" : "G1X0");
                foreach (double y in new[] { 999_999 - .016, 999_999 + .016 })
                {
                    text.Append(CultureInfo.InvariantCulture, $"G0X999998.8Y{y:F6}\n");
                    for (int i = 1; i <= 50_000; i++)
                        text.Append(CultureInfo.InvariantCulture, $"G1X{999998.8 + i * .4 / 50000:F8}\n");
                }
                return ToolpathGpuRenderer.PrepareGeometry(GCodeParser.Parse(text.ToString(),
                    "two-cluster-detail.nc"), CancellationToken.None);
            });
            using (var groupedGpu = await ToolpathGpuRenderer.CreateAsync(hostWindow, grouped, CancellationToken.None))
            {
                var fitted = new ToolpathCamera(grouped.Origin, new(1, 0, 0), new(0, 1, 0), .0005, 0, 0, 600, 600);
                Check(groupedGpu.ProjectionError(fitted) <= .05 && groupedGpu.SelectedCutCount < grouped.CutCount / 4,
                    "a whole-job camera selects bounded model-space cut simplification");
                var detail = fitted with { Center = new(999_999, 999_999, 0), Scale = 1000 };
                Check(groupedGpu.ProjectionError(detail) <= .05 && groupedGpu.SelectedCutCount == grouped.CutCount,
                    "a remote close-up uses original segments and visible block-local projection precision");
                while (!groupedGpu.Render(detail, 1, 1)) await Task.Delay(1);
                CheckTinyFeatures(groupedGpu, detail, 1, 1, "separate cut origins");
            }
            var cullGeometry = await Task.Run(() => ToolpathGpuRenderer.PrepareGeometry(cullProgram, CancellationToken.None));
            using (var cullRenderer = await ToolpathGpuRenderer.CreateAsync(hostWindow, cullGeometry, CancellationToken.None))
            {
                bool wrongThreadDisposeRejected = await Task.Run(() =>
                {
                    try { cullRenderer.Dispose(); return false; }
                    catch (InvalidOperationException) { return true; }
                });
                Check(wrongThreadDisposeRejected,
                    "renderer disposal rejects a worker before touching the UI-owned D3DImage or native handle");
                var camera = new ToolpathCamera(new Vector3D(), new Vector3D(1, 0, 0), new Vector3D(0, 1, 0),
                    .01, 0, 0, 256, 256);
                var deadline = Stopwatch.StartNew();
                while (!cullRenderer.Render(camera, 1, 1))
                {
                    if (deadline.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Culling regression surface stayed busy.");
                    await Task.Delay(1);
                }
                var pixels = cullRenderer.CopyPixelsForChecks();
                int Alpha(int x, int y) => pixels[(y * 256 + x) * 4 + 3];
                Check(cullRenderer.ProjectionError(camera) <= .05 && cullRenderer.SegmentCount == 1538
                    && Alpha(0, 128) > 100 && Alpha(255, 128) > 100
                    && Alpha(0, 110) > 0 && Alpha(255, 110) > 0 && Alpha(128, 50) == 0,
                    "source-block culling preserves a boundary-index crossing and both outside-edge antialias fringes between rejected blocks");
            }

            var disposedRenderer = viewer._gpuRenderer!;
            window.Content = null;
            await WaitFor(() => viewer._renderSuspended);
            bool disposed = false;
            try { disposedRenderer.CopyPixelsForChecks(); }
            catch (ObjectDisposedException) { disposed = true; }
            Check(disposed && viewer._gpuRenderer is null && !viewer.UsesGpuRendering && !viewer.RenderPending,
                "unloading detaches the GPU surface and disposes the native renderer");
            window.Content = viewer;
            await WaitFor(() => !viewer._renderSuspended);
            await Ready();
            Check(viewer.UsesGpuRendering && !ReferenceEquals(viewer._gpuRenderer, disposedRenderer),
                "reloading creates a fresh GPU device and republishes the current program");

            viewer.SetProgram(program); viewer.UpdateScale(); viewer.RequestPathRender();
            var clearedUpload = viewer._renderTask;
            viewer.SetProgram(null);
            await Ready();
            await clearedUpload.WaitAsync(TimeSpan.FromSeconds(10));
            Check(viewer._gpuRenderer is null && !viewer.UsesGpuRendering && !viewer.RenderPending
                && viewer.GetPublishedPathCamera() is null,
                "clearing during background preparation cannot restore a GPU surface or stale path later");
        }
        finally
        {
            viewer.SetProgram(null);
            window.Close();
        }
        checks.AddRange(await ValidateGpuRapidRenderingAsync());
        return checks;

        void CheckTinyFeatures(ToolpathGpuRenderer gpu, ToolpathCamera camera, double dpiX, double dpiY, string context)
        {
            var pixels = gpu.CopyPixelsForChecks();
            int width = gpu.Image.PixelWidth, height = gpu.Image.PixelHeight;
            double sx = width / camera.Width, sy = height / camera.Height;
            int Alpha(AxisPosition point)
            {
                var projected = camera.Project(point);
                int x = (int)Math.Round(projected.X * sx), y = (int)Math.Round(projected.Y * sy);
                int maximum = 0;
                for (int row = Math.Max(0, y - 2); row <= Math.Min(height - 1, y + 2); row++)
                for (int column = Math.Max(0, x - 2); column <= Math.Min(width - 1, x + 2); column++)
                    maximum = Math.Max(maximum, pixels[(row * width + column) * 4 + 3]);
                return maximum;
            }
            Check(gpu.ProjectionError(camera) <= .05 && double.IsFinite(gpu.ProjectionError(camera))
                && width == (int)Math.Round(camera.Width * dpiX) && height == (int)Math.Round(camera.Height * dpiY)
                && Alpha(new AxisPosition(999_999, 999_999 - .016, 0)) > 50
                && Alpha(new AxisPosition(999_999, 999_999 + .016, 0)) > 50
                && Alpha(new AxisPosition(999_999, 999_999, 0)) == 0,
                context + ": GPU readback resolves both sub-float world-coordinate features at their double-precision projected positions");
        }
        async Task WaitFor(Func<bool> predicate)
        {
            var watch = Stopwatch.StartNew();
            while (!predicate())
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("GPU window lifecycle event did not complete.");
                await Task.Delay(10);
            }
        }
        static IEnumerable<Drawing> Descendants(Drawing drawing)
        {
            yield return drawing;
            if (drawing is DrawingGroup group)
                foreach (var child in group.Children)
                foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static async Task CheckDepthColorsAsync(IntPtr host, Action<bool, string> check)
    {
        // The lower stroke is drawn second. Flip the camera to distinguish depth
        // testing from stacking strokes in source order or choosing the highest Z.
        const string source = "G21G90\nG0X-5Y0Z2\nG1X5F600\nG0X0Y-4Z-2\nG1Y4\n" +
            "G0X-5Y5Z-2\nG1X5Z2\n" +
            // Equal-height parallel cuts one pixel apart, in opposite source orders.
            "G0X-5Y-2Z-1\nG1X-3\nG0X-5Y-2.1\nG1X-3\n" +
            "G0X3Y-2.1\nG1X5\nG0X3Y-2\nG1X5\n" +
            // A one-pixel slope starts below the crossing and ends above it.
            "G0X-2Y-4.6Z-1\nG1Y-3.4\nG0X-2Y-4Z-2\nG1X-1.9Z2\nG0Z100\n";
        var job = GCodeParser.Parse(source, "depth-crossing.nc");
        var geometry = ToolpathGpuRenderer.PrepareGeometry(job, CancellationToken.None);
        using var gpu = await ToolpathGpuRenderer.CreateAsync(host, geometry, CancellationToken.None);
        using var cpu = new ToolpathRenderWorker();
        gpu.ColorByZ = true;
        foreach (int sign in new[] { 1, -1 })
        {
            var camera = new ToolpathCamera(default, new Vector3D(sign, 0, 0), new Vector3D(0, 1, 0), 10, 0, 0, 160, 120);
            async Task<byte[]> ReadGpu()
            {
                var timeout = Stopwatch.StartNew();
                while (!gpu.Render(camera, 1, 1))
                {
                    if (timeout.Elapsed.TotalSeconds > 5) throw new TimeoutException("Depth test surface stayed busy.");
                    await Task.Delay(1);
                }
                return gpu.CopyPixelsForChecks();
            }
            var gpuPixels = await ReadGpu();
            var frame = await cpu.RenderAsync(new(job, default, camera.Right, camera.Up, 10, 0, 0,
                160, 120, false, default, default, ColorByZ: true));
            var software = new byte[160 * 120 * 4];
            frame.Cuts.CopyPixels(software, 160 * 4, 0);
            foreach (var (pixels, backend) in new[] { (gpuPixels, "GPU"), (software, "software") })
            {
                int Green(int x, int y) => pixels[(y * 160 + x) * 4 + 1];
                int Red(int x, int y) => pixels[(y * 160 + x) * 4 + 2];
                check(sign > 0 ? Green(80, 60) > 120 && Red(80, 60) < 8 :
                        Green(80, 60) < 65 && Red(80, 60) > 45,
                    $"{backend} depth shading shows the nearer crossing from {(sign > 0 ? "above" : "below")}");
                check(Green(80 + 30 * sign, 10) > Green(80 - 30 * sign, 10) + 45,
                    $"{backend} interpolates height along a sloped cut and excludes rapid clearance from the color range");
                if (sign > 0)
                {
                    int Alpha(int x, int y) => pixels[(y * 160 + x) * 4 + 3];
                    check(Alpha(40, 80) >= 245 && Alpha(120, 80) >= 245,
                        $"{backend} coplanar fringes preserve full cut coverage in both source orders");
                    check(Math.Abs(Green(60, 100) - Green(60, 97)) <= 4 && Alpha(60, 100) >= 245,
                        $"{backend} selects the nearer crossing at the endpoint of a one-pixel sloped cut");
                }
            }
            if (sign < 0)
            {
                gpu.ColorByZ = false;
                var original = await ReadGpu();
                int crossing = (60 * 160 + 80) * 4;
                check(original[crossing + 2] == 0 && original[crossing + 1] >= 130 && original[crossing] >= 160,
                    "disabling depth color restores the original cut coverage on the same native renderer");
            }
        }
    }

    private static GCodeProgram BuildGpuFixture()
    {
        var text = new StringBuilder("G21G90\nG0X-50Y-32Z0\nG1F600\n");
        for (int row = 0; row < 128; row++)
        for (int point = 0; point < 256; point++)
        {
            double x = -50 + (row % 2 == 0 ? point : 255 - point) * 100d / 255;
            double y = -32 + row * .5;
            text.Append(CultureInfo.InvariantCulture, $"G1X{x:F6}Y{y:F6}Z{Math.Sin(point * .1) * .2:F6}\n");
        }
        text.Append("G0X50Y40Z5\nG0X-50Y40\n");
        return GCodeParser.Parse(text.ToString(), "gpu-integration-generated.nc");
    }

    private static GCodeProgram BuildFarOriginGpuFixture()
    {
        var text = new StringBuilder("G21G90\nG1F600\n");
        foreach (double y in new[] { 999_999 - .016, 999_999 + .016 })
        {
            text.Append(CultureInfo.InvariantCulture, $"G0X999998.8Y{y:F6}Z0\n");
            for (int point = 0; point < 16_384; point++)
                text.AppendLine(point % 2 == 0 ? "G1X999999.2" : "G1X999998.8");
        }
        return GCodeParser.Parse(text.ToString(), "gpu-far-origin-generated.nc", new AxisPosition(999998.8, 999998.984, 0));
    }

    private static GCodeProgram BuildGpuCullingFixture()
    {
        var text = new StringBuilder("G21G90\nG1F600\n");
        for (int index = 0; index < 512; index++) text.AppendLine(index % 2 == 0 ? "G1X-100001" : "G1X-100000");
        text.AppendLine("G1X100000"); // Source cut 512 crosses with both endpoints outside.
        for (int index = 0; index < 511; index++) text.AppendLine(index % 2 == 0 ? "G1X100001" : "G1X100000");
        text.AppendLine("G0X0Y100000");
        for (int index = 0; index < 512; index++) text.AppendLine(index % 2 == 0 ? "G1X1" : "G1X0");
        text.Append("G0X-12900Y3000\nG1Y-3000\nG0X12800Y3000\nG1Y-3000\n");
        return GCodeParser.Parse(text.ToString(), "gpu-culling-generated.nc", new AxisPosition(-100000, 0, 0));
    }
}
