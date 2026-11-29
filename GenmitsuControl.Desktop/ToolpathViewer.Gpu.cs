using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    private ToolpathGpuRenderer? _gpuRenderer;
    private ToolpathRenderWorker.RapidLayer? _gpuRapids;
    private GpuRapidLayerCache? _gpuFullRapidCache, _gpuReducedRapidCache;
    private bool _gpuRapidFullResolution;
    private ToolpathCamera? _gpuRapidCamera;
    private bool _gpuPreparing, _gpuUnavailable, _gpuDisplaying;
    private double _gpuMilliseconds, _gpuPixelError;
    private (int Width, int Height, double Scale) _gpuRapidSize;
    private bool _gpuFrameScheduled, _insideGpuFrame, _deviceRetryUsed;
    private string? _rapidRasterFailure;
    private TimeSpan _lastGpuFrameTime = TimeSpan.MinValue;
    private TaskCompletionSource? _gpuFrameReady;
    private Task _gpuPreparationTask = Task.CompletedTask;
    private GpuRapidWork? _gpuRapidWork;

    private sealed record GpuRapidLayerCache(ToolpathRenderWorker.RapidLayer Layer,
        (int Width, int Height, double Scale) Size);

    private sealed record GpuRapidWork(ToolpathGpuRenderer Renderer, ToolpathRenderWorker.RapidLayer Layer,
        ToolpathCamera Camera, double DpiX, double DpiY, (int Width, int Height, double Scale) Size,
        long Version, long ViewVersion, CancellationTokenSource Cancellation)
    {
        internal bool Ready { get; set; }
        internal Task Completion { get; set; } = Task.CompletedTask;
    }
    internal bool UsesGpuRendering => _nativeDisplayed || _gpuDisplaying;
    internal double GpuRenderMilliseconds => _gpuRenderer?.GpuMilliseconds ?? -1;
    internal string? GpuFallbackReason { get; private set; }
    // Offline A/B harness only; set before loading a program so retained layers agree.
    internal bool UseReferenceRapidRasterizer { get; init; }
    internal bool ForceCpuRendering { get; init; }
    internal bool ForceFullResolutionRapids { get; init; }
    internal long RapidPublicationLockMissCount { get; private set; }
    internal long GpuSurfaceLockMissCount { get; private set; }
    internal double LastRapidPublicationLockMilliseconds { get; private set; }
    internal double MaximumRapidPublicationLockMilliseconds { get; private set; }
    internal double LastRapidPublicationCopyMilliseconds { get; private set; }
    internal double MaximumRapidPublicationCopyMilliseconds { get; private set; }
    internal int GpuRapidRasterWidth => _gpuDisplaying && ShowRapids && !HasCurrentGpuRapidOverlay && HasCurrentGpuRapidLayer ? _gpuRapidSize.Width : 0;
    internal int GpuRapidRasterHeight => GpuRapidRasterWidth > 0 ? _gpuRapidSize.Height : 0;
    internal double GpuRapidRasterPixelScale => GpuRapidRasterWidth > 0 ? _gpuRapidSize.Scale : 0;
    internal bool GpuRapidRasterFullResolution => GpuRapidRasterWidth > 0 && _gpuRapidFullResolution;
    // Logical size of one bitmap pixel, separate from RenderPixelError's unchanged
    // source-polyline error. Reduced interaction changes coverage sampling only.
    internal double GpuRapidRasterPixelFootprint => GpuRapidRasterWidth > 0 ? 1 / _gpuRapidSize.Scale : 0;

    private bool HasCurrentGpuRapidLayer => _gpuRapids is not null && _gpuRapidCamera is { } rapidCamera
        && _pathCamera is { } pathCamera && SameProjection(rapidCamera, pathCamera);

    private void OnRapidVisibilityChanged()
    {
        if (_nativeActive) { InvalidateGeometry(); return; }
        if (!ShowRapids)
        {
            if (_gpuRapidOverlayDisplayed && _gpuRapidRenderer is { UsesCutSurface: true }) InvalidateGeometry();
            if (_gpuRapidWork is null) return;
            // The worker keeps ownership of its buffers until cancellation completes.
            // Hidden cuts may advance immediately without waiting for that worker.
            InvalidateGpuRapidFrame();
            InvalidateGeometry();
        }
        else if (_gpuRenderer is { Rapids.Length: > 0 })
        {
            EnsureGpuRapidOverlayPreparation();
            UpdateScale();
            if (_gpuRapidOverlayDisplayed || _gpuRapidCamera is not { } camera || !SameProjection(camera, CurrentCamera()))
                InvalidateGeometry();
        }
    }

    private void ResetGpuRenderer()
    {
        StopNativePresenter();
        InvalidateGpuRapidFrame();
        // A cancelled preparation owns its old buffers until it exits. A new program
        // gets a new layer, and the completion cannot publish into the replacement.
        _gpuRapidWork = null;
        CompleteGpuFrameWait();
        ResetGpuRapidOverlay();
        _gpuRenderer?.Dispose();
        _gpuRenderer = null; _gpuRapids = null; _gpuRapidCamera = null;
        _gpuFullRapidCache = _gpuReducedRapidCache = null;
        _gpuRapidSize = default; _gpuRapidFullResolution = false;
        _gpuPreparing = false; _gpuUnavailable = false; _gpuDisplaying = false;
        _deviceRetryUsed = false; _rapidRasterFailure = null;
        _gpuPreparationTask = Task.CompletedTask;
        GpuFallbackReason = null;
    }

    private void InvalidateGpuRapidFrame()
    {
        if (_gpuRapidWork is { } work)
        {
            work.Cancellation.Cancel();
            if (work.Ready)
            {
                work.Cancellation.Dispose();
                _gpuRapidWork = null;
            }
            else RemoveGpuRapidCache(work.Layer);
        }
        CompleteGpuFrameWait();
    }

    private async Task PrepareGpuRapidsAsync(GpuRapidWork work)
    {
        Exception? failure = null;
        try
        {
            await Task.Run(() => work.Layer.Prepare(work.Renderer.Rapids, work.Camera,
                work.Cancellation.Token), work.Cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { failure = error; }
        if (Dispatcher.HasShutdownStarted) { work.Cancellation.Dispose(); return; }
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_gpuRapidWork, work) || !ReferenceEquals(_gpuRenderer, work.Renderer))
                {
                    work.Cancellation.Dispose();
                    return;
                }
                if (work.Cancellation.IsCancellationRequested || _renderSuspended || failure is not null)
                {
                    if (failure is null)
                    {
                        // Awaiting Prepare above joined every raster worker. Only now
                        // may canceled buffers return to an unoccupied cache slot.
                        work.Ready = true;
                        RestoreJoinedGpuRapidCache(work);
                    }
                    _gpuRapidWork = null;
                    work.Cancellation.Dispose();
                    if (failure is not null && !_renderSuspended)
                    {
                        DisableRapidRaster(failure);
                    }
                }
                else work.Ready = true;
                if (!_renderSuspended && _geometryDirty)
                {
                    if (_gpuUnavailable) { UpdateScale(); RequestPathRender(); }
                    else ScheduleGpuFrame();
                }
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (Dispatcher.HasShutdownStarted)
        {
            work.Cancellation.Dispose();
        }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted)
        {
            work.Cancellation.Dispose();
        }
    }

    private void OnCompositionFrame(object? sender, EventArgs args)
    {
        if (_gpuRenderer is null || !_geometryDirty || _renderSuspended) return;
        // WPF can render a visual repeatedly before committing one batch. Submit native
        // work only once per composition timestamp, so those passes cannot queue multiple
        // expensive toolpath draws ahead of the next visible frame or starve mouse input.
        if (args is RenderingEventArgs frame)
        {
            if (frame.RenderingTime == _lastGpuFrameTime) return;
            _lastGpuFrameTime = frame.RenderingTime;
        }
        _insideGpuFrame = true;
        try { UpdateScale(); RequestPathRender(); }
        finally { _insideGpuFrame = false; }
    }

    private void ScheduleGpuFrame()
    {
        _gpuFrameReady ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _renderTask = _gpuFrameReady.Task;
        if (_gpuFrameScheduled) return;
        _gpuFrameScheduled = true;
        CompositionTarget.Rendering += OnCompositionFrame;
        InvalidateVisual();
    }


    private void CompleteGpuFrameWait(bool keepSubscription = false)
    {
        if (_gpuFrameScheduled && !keepSubscription)
        {
            CompositionTarget.Rendering -= OnCompositionFrame;
            _gpuFrameScheduled = false;
        }
        var waiting = _gpuFrameReady;
        _gpuFrameReady = null;
        waiting?.TrySetResult();
    }

    private bool TryRequestGpuRender()
    {
        if (ForceCpuRendering || _requestedDriver == "Software" || _gpuUnavailable || _program is not { HasMotion: true } program
            || ActualWidth < 1 || ActualHeight < 1)
        {
            InvalidateGpuRapidFrame();
            return false;
        }
        if (ToolpathGpuRenderer.LibraryFailure is { } libraryFailure)
        {
            _gpuUnavailable = true;
            GpuFallbackReason = libraryFailure;
            return false;
        }
        if (_gpuPreparing)
        {
            // Wait for the existing source upload before requesting a frame.
            _renderTask = _gpuPreparationTask;
            return true;
        }
        if (_gpuRenderer is null)
        {
            if (PresentationSource.FromVisual(this) is not HwndSource source) return false;
            _gpuPreparing = true;
            _renderAwaiting = true;
            _gpuPreparationTask = PrepareGpuAsync(source.Handle, program, _programRenderCancellation.Token);
            _renderTask = _gpuPreparationTask;
            return true;
        }
        var camera = CurrentCamera();
        _gpuRenderer.ColorByZ = ColorByZ;
        if (ColorByZ && _gpuRenderer.DepthColorFailure is { } message)
        {
            GpuFallbackReason = message;
            InvalidateGpuRapidFrame();
            return false;
        }
        var dpi = GetViewerDeviceScale();
        double dpiX = dpi.DpiScaleX, dpiY = dpi.DpiScaleY;
        double error = _gpuRenderer.ProjectionError(camera, dpiX, dpiY);
        if (!double.IsFinite(error) || error > 0.05)
        {
            InvalidateGpuRapidFrame();
            GpuFallbackReason = "This camera requires double-precision rendering.";
            return false;
        }
        bool renderRapids = ShowRapids && _gpuRenderer.Rapids.Length > 0;
        if (!_insideGpuFrame && !renderRapids)
        {
            ScheduleGpuFrame();
            return true;
        }
        try
        {
            var watch = Stopwatch.StartNew();

            // A just-finishing WPF surface copy should not cost an entire camera
            // frame during a drag or a wheel zoom. Permit a one-millisecond requested wait on cuts
            // only; a still-busy surface yields normally. Idle and settlement stay
            // nonblocking, and the paired rapid layer never adds a second wait.
            bool briefCompositorWait = CanBrieflyWaitForGpuCompositor();
            if (renderRapids && _interactiveRender && GpuRapidPathAvailable && _gpuRapidRenderer is { } rapidRenderer
                && rapidRenderer.CanRenderRapids(camera, dpiX, dpiY, out long rapidBytes))
            {
                // A canceled CPU settle retains its buffers until its worker joins,
                // but immutable GPU source geometry can advance independently meanwhile.
                if (_gpuRapidWork is { } cpuWork && !cpuWork.Cancellation.IsCancellationRequested) InvalidateGpuRapidFrame();
                if (!_insideGpuFrame) { ScheduleGpuFrame(); return true; }
                try
                {
                    if (!ToolpathGpuRenderer.RenderPair(_gpuRenderer, rapidRenderer, camera, dpiX, dpiY, out bool rapidBusy, briefCompositorWait))
                    {
                        if (rapidBusy) GpuRapidSurfaceLockMissCount++; else GpuSurfaceLockMissCount++;
                        ScheduleGpuFrame();
                        return true;
                    }
                    _gpuRapidOverlayDisplayed = true;
                    _gpuRapidOverlayCamera = camera;
                    _gpuRapidProjectionError = rapidRenderer.ProjectionError(camera);
                    _gpuRapidKnownBufferBytes = rapidBytes;
                    _gpuRapidMilliseconds = rapidRenderer.GpuMilliseconds;
                    CompleteGpuPublication(camera, Math.Max(error, _gpuRapidProjectionError), watch.Elapsed.TotalMilliseconds, null);
                    return true;
                }
                catch (Exception rapidFailure) when (!IsDeviceError(rapidFailure) && (!ColorByZ || _gpuRenderer.DepthColorFailure is null))
                {
                    // Paired rendering detached both surfaces if either draw failed.
                    // Disable only the optional layer, then prepare ordinary CPU rapids.
                    DisableGpuRapidOverlay(rapidFailure);
                    if (!_gpuRenderer.HasFrame) _gpuDisplaying = false;
                }
            }
            GpuRapidWork? rapidWork = null;
            if (renderRapids && _rapidRasterFailure is null)
            {
                var size = GetGpuRapidRasterSize(camera.Width, camera.Height, dpiX, dpiY,
                    _interactiveRender && !ForceFullResolutionRapids, _gpuRenderer.Rapids.Length, Environment.ProcessorCount);
                bool fullResolution = size.Width == (int)Math.Round(camera.Width * dpiX)
                    && size.Height == (int)Math.Round(camera.Height * dpiY);
                if (_gpuRapidWork is { } pending)
                {
                    // A canceled worker still owns its buffers. Keep its new join
                    // waiter stable: waking it on every size mismatch can starve the
                    // Background completion callback with higher-priority requests.
                    if (!pending.Cancellation.IsCancellationRequested
                        && (pending.Size != size || pending.Camera.Width != camera.Width || pending.Camera.Height != camera.Height
                            || pending.Ready && !_interactiveRender && pending.ViewVersion != DesiredViewVersion))
                        InvalidateGpuRapidFrame();
                    if (_gpuRapidWork is { } current)
                    {
                        if (!current.Ready || current.Cancellation.IsCancellationRequested)
                        {
                            ScheduleGpuFrame();
                            return true;
                        }
                        rapidWork = current;
                        camera = current.Camera; dpiX = current.DpiX; dpiY = current.DpiY;
                        error = _gpuRenderer.ProjectionError(camera, dpiX, dpiY);
                    }
                }
                if (rapidWork is null)
                {
                    ToolpathRenderWorker.RapidLayer layer;
                    try { layer = GetGpuRapidLayer(size, fullResolution); }
                    catch (Exception errorDetails)
                    {
                        DisableRapidRaster(errorDetails);
                        ScheduleGpuFrame();
                        return true;
                    }
                    var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_programRenderCancellation.Token);
                    var work = new GpuRapidWork(_gpuRenderer, layer, camera, dpiX, dpiY, size,
                        ++RequestedRenderVersion, DesiredViewVersion, cancellation);
                    _gpuRapidWork = work;
                    _viewRenderCancellation?.Cancel();
                    _renderAwaiting = true;
                    _renderRequestInteractive = true;
                    ScheduleGpuFrame();
                    work.Completion = PrepareGpuRapidsAsync(work);
                    return true;
                }
            }
            if (!_insideGpuFrame)
            {
                // Start rapid preparation as soon as input requests it, so small rapid
                // layers can be ready for the next composition tick without adding one.
                ScheduleGpuFrame();
                return true;
            }
            if (rapidWork is not null)
            {
                long lockStarted = Stopwatch.GetTimestamp();
                bool acquired;
                try { acquired = rapidWork.Layer.TryBeginPublication(); }
                catch (Exception errorDetails)
                {
                    DisableRapidRaster(errorDetails);
                    ScheduleGpuFrame();
                    return true;
                }
                LastRapidPublicationLockMilliseconds = Stopwatch.GetElapsedTime(lockStarted).TotalMilliseconds;
                MaximumRapidPublicationLockMilliseconds = Math.Max(MaximumRapidPublicationLockMilliseconds, LastRapidPublicationLockMilliseconds);
                if (!acquired)
                {
                    RapidPublicationLockMissCount++;
                    ScheduleGpuFrame();
                    return true;
                }
            }
            try
            {
                // Acquire the rapid bitmap before advancing cuts. A compositor-busy
                // layer leaves both surfaces and their published camera unchanged.
                // Keep the CPU bitmap/cut publication nonblocking while holding its
                // bitmap lock. Waiting here can stall the next CPU preparation cycle.
                if (!_gpuRenderer.Render(camera, dpiX, dpiY, briefCompositorWait && rapidWork is null))
                {
                    GpuSurfaceLockMissCount++;
                    ScheduleGpuFrame();
                    return true;
                }
                if (rapidWork is not null)
                {
                    long copyStarted = Stopwatch.GetTimestamp();
                    try { rapidWork.Layer.PublishLocked(); }
                    catch (Exception errorDetails)
                    {
                        DisableRapidRaster(errorDetails);
                        ScheduleGpuFrame();
                        return true;
                    }
                    LastRapidPublicationCopyMilliseconds = Stopwatch.GetElapsedTime(copyStarted).TotalMilliseconds;
                    MaximumRapidPublicationCopyMilliseconds = Math.Max(MaximumRapidPublicationCopyMilliseconds, LastRapidPublicationCopyMilliseconds);
                }
            }
            finally { rapidWork?.Layer.EndPublication(); }
            if (rapidWork is not null)
            {
                _gpuRapids = rapidWork.Layer;
                _gpuRapidCamera = rapidWork.Camera;
                _gpuRapidSize = rapidWork.Size;
                _gpuRapidFullResolution = rapidWork.Size.Width == (int)Math.Round(rapidWork.Camera.Width * rapidWork.DpiX)
                    && rapidWork.Size.Height == (int)Math.Round(rapidWork.Camera.Height * rapidWork.DpiY);
                _gpuRapidWork = null;
                rapidWork.Cancellation.Dispose();
            }
            _gpuRapidOverlayDisplayed = false; _gpuRapidOverlayCamera = null;
            CompleteGpuPublication(camera, Math.Max(error, renderRapids ? 0.65 : 0), watch.Elapsed.TotalMilliseconds, rapidWork);
            return true;
        }
        catch (Exception errorDetails)
        {
            if (ColorByZ && _gpuRenderer.DepthColorFailure is { } depthError && !IsDeviceError(errorDetails))
            {
                // A driver may lack a usable depth/stencil format. Keep the cut
                // and travel devices for the standard view and color this one in software.
                GpuFallbackReason = depthError;
                _gpuDisplaying = false;
                InvalidateGpuRapidFrame();
                NotifyGraphicsBackend();
                CompleteGpuFrameWait();
                return false;
            }
            // Missing support, lost devices, or surface allocation failures retain the
            // existing software renderer and all its geometry/interaction semantics.
            GpuFallbackReason = errorDetails.Message;
            bool retryDevice = IsDeviceError(errorDetails) && !_deviceRetryUsed;
            _deviceRetryUsed |= retryDevice;
            _gpuUnavailable = !retryDevice;
            _gpuDisplaying = false;
            InvalidateGpuRapidFrame();
            // Any canceled worker retains its old layer until it joins. The
            // replacement renderer must never wait for or reuse that generation.
            _gpuRapidWork = null;
            ResetGpuRapidOverlay();
            _gpuRenderer.Dispose(); _gpuRenderer = null; _gpuRapids = null;
            _gpuFullRapidCache = _gpuReducedRapidCache = null;
            NotifyGraphicsBackend();
            CompleteGpuFrameWait();
            if (retryDevice) return TryRequestGpuRender();
            return false;
        }
    }

    internal static bool IsDeviceError(Exception error) =>
        (uint)error.HResult is 0x88760868 or 0x88760869 or 0x88760870 or 0x88760874 or 0x88760827;

    private DpiScale GetViewerDeviceScale() => GetViewerDeviceScale(out _);

    private DpiScale GetViewerDeviceScale(out Point deviceOrigin)
    {
        deviceOrigin = default;
        if (PresentationSource.FromVisual(this) is not { RootVisual: Visual root, CompositionTarget: { } target })
            return VisualTreeHelper.GetDpi(this);
        // Include the Viewbox scale and monitor DPI without rounding intermediate positions.
        var transform = TransformToAncestor(root);
        var origin = transform.Transform(new Point());
        var toDevice = target.TransformToDevice;
        deviceOrigin = toDevice.Transform(origin);
        var x = toDevice.Transform(transform.Transform(new Point(1, 0)) - origin).Length;
        var y = toDevice.Transform(transform.Transform(new Point(0, 1)) - origin).Length;
        return x > 0 && y > 0 ? new DpiScale(x, y) : VisualTreeHelper.GetDpi(this);
    }

    private void DisableRapidRaster(Exception error)
    {
        _rapidRasterFailure = error.GetBaseException().Message;
        InvalidateGpuRapidFrame();
        _gpuRapidWork = null;
        _gpuRapids = null;
        _gpuRapidCamera = null;
        _gpuFullRapidCache = _gpuReducedRapidCache = null;
    }

    private bool CanBrieflyWaitForGpuCompositor() =>
        !UseLegacyInteractionScheduling && _interactiveRender && (IsMouseCaptured || _wheelZoomInteractive);

    private void CompleteGpuPublication(ToolpathCamera camera, double error, double milliseconds, GpuRapidWork? rapidWork)
    {
        _viewRenderCancellation?.Cancel();
        _geometryDirty = rapidWork is not null && rapidWork.ViewVersion != DesiredViewVersion;
        _renderAwaiting = false;
        _renderRequestInteractive = false;
        _renderError = null;
        _gpuDisplaying = true;
        _pathFrame = null;
        _gpuMilliseconds = milliseconds;
        // Geometry/projection error only: the interaction-only GPU dash mask can
        // differ at hard boundaries and is identified separately by display mode.
        _gpuPixelError = error;
        GpuFallbackReason = null;
        _pathCamera = camera;
        PublishedRenderVersion = rapidWork?.Version ?? ++RequestedRenderVersion;
        PublishedViewVersion = rapidWork?.ViewVersion ?? DesiredViewVersion;
        _renderTask = Task.CompletedTask;
        NotifyGraphicsBackend();
        CompleteGpuFrameWait(_interactiveRender && !UseLegacyInteractionScheduling);
        if (_geometryDirty) ScheduleGpuFrame();
        InvalidateVisual();
    }

    private static (int Width, int Height, double Scale) GetGpuRapidRasterSize(double logicalWidth,
        double logicalHeight, double dpiX, double dpiY, bool interactive, int rapidCount, int processors)
    {
        int width = (int)Math.Round(logicalWidth * dpiX), height = (int)Math.Round(logicalHeight * dpiY);
        if (interactive && processors <= 4 && rapidCount >= 65_536)
        {
            int maximum = processors <= 2 ? 640 : 960;
            double ratio = Math.Min(1, maximum / (double)Math.Max(width, height));
            width = Math.Max(1, Math.Min(maximum, (int)Math.Ceiling(width * ratio)));
            height = Math.Max(1, Math.Min(maximum, (int)Math.Ceiling(height * ratio)));
        }
        return (width, height, Math.Min(width / logicalWidth, height / logicalHeight));
    }

    private ToolpathRenderWorker.RapidLayer GetGpuRapidLayer((int Width, int Height, double Scale) size, bool fullResolution)
    {
        var cached = fullResolution ? _gpuFullRapidCache : _gpuReducedRapidCache;
        if (cached is not null && cached.Size == size) return cached.Layer;
        var layer = new ToolpathRenderWorker.RapidLayer(size.Width, size.Height, size.Scale,
            parallelPreparation: !UseReferenceRapidRasterizer, tightenRows: !UseReferenceRapidRasterizer);
        var replacement = new GpuRapidLayerCache(layer, size);
        if (fullResolution) _gpuFullRapidCache = replacement;
        else _gpuReducedRapidCache = replacement;
        return layer;
    }

    private void RemoveGpuRapidCache(ToolpathRenderWorker.RapidLayer layer)
    {
        // A canceled worker still owns its arrays until its completion callback.
        // Neither resolution cache may hand those buffers to a new preparation.
        if (ReferenceEquals(_gpuFullRapidCache?.Layer, layer)) _gpuFullRapidCache = null;
        if (ReferenceEquals(_gpuReducedRapidCache?.Layer, layer)) _gpuReducedRapidCache = null;
    }

    private void RestoreJoinedGpuRapidCache(GpuRapidWork work)
    {
        if (!work.Ready || _renderSuspended || _gpuUnavailable || _gpuRenderer is null
            || !ReferenceEquals(_gpuRapidWork, work) || !ReferenceEquals(_gpuRenderer, work.Renderer)) return;
        bool fullResolution = work.Size.Width == (int)Math.Round(work.Camera.Width * work.DpiX)
            && work.Size.Height == (int)Math.Round(work.Camera.Height * work.DpiY);
        var cached = fullResolution ? _gpuFullRapidCache : _gpuReducedRapidCache;
        if (cached is not null) return; // A newer size or preparation owns this slot.
        var recovered = new GpuRapidLayerCache(work.Layer, work.Size);
        if (fullResolution) _gpuFullRapidCache = recovered;
        else _gpuReducedRapidCache = recovered;
    }

    private async Task PrepareGpuAsync(IntPtr window, GCodeProgram program, CancellationToken cancellation)
    {
        ToolpathGpuRenderer? renderer = null;
        try
        {
            var geometry = await Task.Run(() => ToolpathGpuRenderer.PrepareGeometry(program, cancellation), cancellation);
            // Only CPU preparation runs in the background. Join it and reject stale work
            // before creating a device on this HWND's dispatcher thread.
            if (cancellation.IsCancellationRequested || _renderSuspended || !ReferenceEquals(program, _program)) return;
            renderer = await ToolpathGpuRenderer.CreateAsync(window, geometry, cancellation);
            if (cancellation.IsCancellationRequested || _renderSuspended || !ReferenceEquals(program, _program))
            {
                renderer.Dispose(); return;
            }
            _gpuRenderer = renderer;
            renderer = null;
            if (AllowGpuRapidOverlay && ShowRapids)
            {
                var dpi = GetViewerDeviceScale();
                int width = (int)Math.Round(ActualWidth * dpi.DpiScaleX), height = (int)Math.Round(ActualHeight * dpi.DpiScaleY);
                _gpuRapidPreparing = true;
                _gpuRapidPreparationTask = PrepareOptionalGpuRapidsAsync(window, _gpuRenderer,
                    width, height, cancellation);
                await _gpuRapidPreparationTask;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error)
        {
            renderer?.Dispose();
            if (cancellation.IsCancellationRequested || !ReferenceEquals(program, _program)) return;
            _gpuUnavailable = true;
            GpuFallbackReason = error.Message;
        }
        if (cancellation.IsCancellationRequested || !ReferenceEquals(program, _program)) return;
        _gpuPreparing = false;
        _renderAwaiting = false;
        _geometryDirty = true;
        InvalidateVisual();
    }
}
