using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    private ToolpathGpuRenderer? _gpuRapidRenderer;
    private bool _gpuRapidUnavailable, _gpuRapidPreparing, _gpuRapidOverlayDisplayed;
    private ToolpathCamera? _gpuRapidOverlayCamera;
    private double _gpuRapidProjectionError, _gpuRapidMilliseconds = -1;
    private long _gpuRapidKnownBufferBytes;
    private Task _gpuRapidPreparationTask = Task.CompletedTask;
    internal bool ForceCpuRapids { get; init; }
    private bool AllowGpuRapidOverlay => !ForceCpuRendering && !ForceCpuRapids
        && !UseReferenceRapidRasterizer && !ForceFullResolutionRapids;
    private bool HasCurrentGpuRapidOverlay => _gpuRapidOverlayDisplayed && (_gpuRapidRenderer is { HasFrame: true } or { UsesCutSurface: true })
        && _gpuRapidOverlayCamera is { } rapid && _pathCamera is { } path && SameProjection(rapid, path);
    internal string GpuRapidDisplayMode => !ShowRapids ? "Hidden"
        : _nativeDisplayed ? _nativePublication?.Rapids > 0 ? NativeDriver + "Retained" : "Hidden"
        : _gpuDisplaying && HasCurrentGpuRapidOverlay ? "GpuInteractive"
        : _gpuDisplaying && HasCurrentGpuRapidLayer ? _gpuRapidFullResolution ? "CpuFull" : "CpuReduced"
        : !_gpuDisplaying && _pathFrame is { } frame ? frame.Interactive ? "CpuReduced" : "CpuFull" : "Hidden";
    internal bool GpuRapidSettledPending => ShowRapids && _gpuDisplaying && HasCurrentGpuRapidOverlay;
    internal bool GpuRapidPathAvailable => AllowGpuRapidOverlay && !_gpuRapidUnavailable && _gpuRapidRenderer is not null;
    internal int GpuRapidSourceSegmentCount => _gpuRenderer?.Rapids.Length ?? 0;
    internal double GpuRapidProjectionError => _gpuDisplaying && HasCurrentGpuRapidOverlay ? _gpuRapidProjectionError : 0;
    internal long GpuRapidVertexBytes => _gpuRapidRenderer?.VertexBytes ?? 0;
    internal long GpuRapidKnownBufferBytes => _gpuRapidKnownBufferBytes;
    internal double GpuRapidRenderMilliseconds => _gpuRapidMilliseconds;
    internal long GpuRapidSurfaceLockMissCount { get; private set; }
    internal string? GpuRapidFallbackReason { get; private set; }

    private void ResetGpuRapidOverlay()
    {
        _gpuRapidRenderer?.Dispose(); _gpuRapidRenderer = null;
        _gpuRapidUnavailable = _gpuRapidPreparing = _gpuRapidOverlayDisplayed = false;
        _gpuRapidOverlayCamera = null;
        _gpuRapidProjectionError = 0; _gpuRapidMilliseconds = -1; _gpuRapidKnownBufferBytes = 0;
        GpuRapidFallbackReason = null;
        _gpuRapidPreparationTask = Task.CompletedTask;
    }

    private void DisableGpuRapidOverlay(Exception error)
    {
        // Optional device failures are sticky for this program. Preserve the working
        // cut renderer and existing CPU rapid path; never retry allocation per frame.
        _gpuRapidUnavailable = true;
        GpuRapidFallbackReason = error.Message;
        _gpuRapidOverlayDisplayed = false; _gpuRapidOverlayCamera = null;
        _gpuRapidRenderer?.Dispose(); _gpuRapidRenderer = null;
        _gpuRapidKnownBufferBytes = 0;
    }

    private void EnsureGpuRapidOverlayPreparation()
    {
        if (!AllowGpuRapidOverlay || !ShowRapids || _gpuRapidUnavailable || _gpuRapidPreparing
            || _gpuRapidRenderer is not null || _gpuRenderer is not { } renderer
            || PresentationSource.FromVisual(this) is not HwndSource source) return;
        var dpi = GetViewerDeviceScale();
        int width = (int)Math.Round(ActualWidth * dpi.DpiScaleX), height = (int)Math.Round(ActualHeight * dpi.DpiScaleY);
        _gpuRapidPreparing = true;
        _gpuRapidPreparationTask = PrepareOptionalGpuRapidsAsync(source.Handle, renderer,
            width, height, _programRenderCancellation.Token);
    }

    private async Task PrepareOptionalGpuRapidsAsync(IntPtr window, ToolpathGpuRenderer renderer,
        int width, int height, CancellationToken cancellation)
    {
        try
        {
            bool sharedSurface = ToolpathGpuRenderer.SharesCutSurface(renderer.Rapids.Length);
            var geometry = await Task.Run(() => ToolpathGpuRenderer.PrepareRapidGeometry(renderer.Rapids,
                cancellation, width, height, sharedSurface), cancellation);
            if (cancellation.IsCancellationRequested || _renderSuspended || !ShowRapids
                || !ReferenceEquals(_gpuRenderer, renderer)) return;
            if (geometry is null)
            {
                _gpuRapidUnavailable = true;
                GpuRapidFallbackReason = "Rapid segment count or surface size requires software rendering.";
                return;
            }
            // Only cold load/visibility preparation reaches this allocation. Neither
            // mouse movement nor the composition render callback creates/uploads a GPU layer.
            var rapidRenderer = await ToolpathGpuRenderer.CreateRapidAsync(window, geometry, renderer.FocusIndex, cancellation, renderer);
            if (cancellation.IsCancellationRequested || _renderSuspended || !ReferenceEquals(_gpuRenderer, renderer))
            {
                rapidRenderer.Dispose();
                return;
            }
            _gpuRapidRenderer = rapidRenderer;
            ToolpathGpuRenderer.TryGetRapidBufferBudget(geometry.Count, width, height, 0, 0, false, out _gpuRapidKnownBufferBytes, sharedSurface);
            if (_interactiveRender) InvalidateGeometry();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!cancellation.IsCancellationRequested && ReferenceEquals(_gpuRenderer, renderer)) DisableGpuRapidOverlay(error);
        }
        finally { if (ReferenceEquals(_gpuRenderer, renderer)) _gpuRapidPreparing = false; }
    }
}
