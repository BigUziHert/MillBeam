namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    // Failure-only offline harness snapshot. No native queries, IO, process enumeration,
    // bitmap capture, or mutation; call on the viewer dispatcher before teardown.
    internal object CaptureEnduranceRenderDiagnostics()
    {
        Dispatcher.VerifyAccess();
        var camera = CurrentCamera();
        var rapid = _gpuRapidWork;
        return new
        {
            DesiredViewVersion, PublishedViewVersion, RequestedRenderVersion, PublishedRenderVersion,
            RenderPending, RenderedSegmentCount, ZoomFactor, ActualWidth, ActualHeight,
            geometryDirty = _geometryDirty, renderAwaiting = _renderAwaiting,
            renderRequestInteractive = _renderRequestInteractive, interactiveRender = _interactiveRender,
            renderSuspended = _renderSuspended, renderError = _renderError,
            orbitFocusPending = _orbitFocusPending, pointerOrbitActive = _pointerOrbitActive,
            orbitFocusCancellationRequested = _orbitFocusCancellation?.IsCancellationRequested,
            viewCancellationRequested = _viewRenderCancellation?.IsCancellationRequested,
            programCancellationRequested = _programRenderCancellation.IsCancellationRequested,
            renderTaskStatus = _renderTask.Status.ToString(),
            gpuPreparing = _gpuPreparing, gpuUnavailable = _gpuUnavailable, gpuDisplaying = _gpuDisplaying,
            gpuRendererPresent = _gpuRenderer is not null, gpuHasFrame = _gpuRenderer?.HasFrame,
            gpuSourceRapidCount = _gpuRenderer?.Rapids.Length,
            gpuPreparationTaskStatus = _gpuPreparationTask.Status.ToString(),
            gpuFrameScheduled = _gpuFrameScheduled, insideGpuFrame = _insideGpuFrame,
            lastCompositionFrameTicks = _lastGpuFrameTime.Ticks,
            gpuFrameWaitStatus = _gpuFrameReady?.Task.Status.ToString(),
            renderTaskIsGpuFrameWait = ReferenceEquals(_renderTask, _gpuFrameReady?.Task),
            renderTaskIsGpuPreparation = ReferenceEquals(_renderTask, _gpuPreparationTask),
            pathCameraMatchesDesired = _pathCamera is { } path && SameProjection(camera, path),
            rapidCameraMatchesDesired = _gpuRapidCamera is { } rapidCamera && SameProjection(camera, rapidCamera),
            HasCurrentGpuRapidLayer, ShowRapids, GpuFallbackReason,
            GpuRapidRasterWidth, GpuRapidRasterHeight, GpuRapidRasterPixelScale,
            GpuRapidRasterFullResolution, GpuRapidRasterPixelFootprint,
            ForceCpuRapids, GpuRapidDisplayMode, GpuRapidPathAvailable, GpuRapidSourceSegmentCount,
            GpuRapidProjectionError, GpuRapidVertexBytes, GpuRapidKnownBufferBytes,
            GpuRapidRenderMilliseconds, GpuRapidSurfaceLockMissCount, GpuRapidFallbackReason, GpuRapidSettledPending,
            RapidPublicationLockMissCount, GpuSurfaceLockMissCount,
            LastRapidPublicationLockMilliseconds, MaximumRapidPublicationLockMilliseconds,
            LastRapidPublicationCopyMilliseconds, MaximumRapidPublicationCopyMilliseconds,
            fullRapidCachePresent = _gpuFullRapidCache is not null,
            reducedRapidCachePresent = _gpuReducedRapidCache is not null,
            camera = new
            {
                centerX = camera.Center.X, centerY = camera.Center.Y, centerZ = camera.Center.Z,
                camera.Scale, camera.PanX, camera.PanY, camera.Width, camera.Height
            },
            rapidWork = rapid is null ? null : new
            {
                rapid.Ready, cancellationRequested = rapid.Cancellation.IsCancellationRequested,
                rapid.Version, rapid.ViewVersion, rapid.DpiX, rapid.DpiY,
                width = rapid.Size.Width, height = rapid.Size.Height, pixelScale = rapid.Size.Scale,
                matchesCurrentRenderer = ReferenceEquals(rapid.Renderer, _gpuRenderer),
                matchesDesiredCamera = SameProjection(rapid.Camera, camera),
                matchesPublishedLayer = ReferenceEquals(rapid.Layer, _gpuRapids),
                matchesFullCache = ReferenceEquals(rapid.Layer, _gpuFullRapidCache?.Layer),
                matchesReducedCache = ReferenceEquals(rapid.Layer, _gpuReducedRapidCache?.Layer),
                cameraScale = rapid.Camera.Scale,
                cameraWidth = rapid.Camera.Width, cameraHeight = rapid.Camera.Height
            }
        };
    }
}
