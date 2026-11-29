using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Media.Media3D;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    private string _requestedDriver = "D3D9";
    private string? _nativeFailure, _viewFallback;
    private string _previousBackend = "Pending";
    private string? _previousFallback;
    private bool _nativeActive;
    private string NativeDriver => _requestedDriver == "Auto" ? "D3D11" : _requestedDriver;
    private bool NativeRequested => NativeDriver is "D3D11" or "D3D12" or "OpenGL";

    public string RequestedGraphicsDriver
    {
        get => _requestedDriver;
        set
        {
            VerifyAccess();
            if (value is not ("Auto" or "D3D11" or "D3D12" or "OpenGL" or "D3D9" or "Software"))
                throw new ArgumentOutOfRangeException(nameof(value));
            if (_requestedDriver == value) return;
            _requestedDriver = value;
            _nativeFailure = _viewFallback = null;
            // Discard in-flight work from the old driver without moving the camera or playhead.
            _programRenderCancellation.Cancel();
            _programRenderCancellation.Dispose();
            _programRenderCancellation = new CancellationTokenSource();
            _viewRenderCancellation?.Cancel();
            ResetPointerOrbit();
            ResetGpuRenderer();
            RetireNativeHost();
            _pathFrame = null;
            _pathCamera = null;
            _renderAwaiting = false;
            _renderRequestInteractive = false;
            if (NativeRequested && _nativeHost is null) InitializeNativeHost();
            InvalidateGeometry();
            NotifyGraphicsBackend();
        }
    }

    public event EventHandler? GraphicsBackendChanged;
    public string ActualRenderBackend => _nativeDisplayed ? NativeDriver : _gpuDisplaying ? "D3D9"
        : _pathFrame is not null && !_renderSuspended ? "Software" : "Pending";
    public string? GraphicsFallbackReason => _nativeDisplayed ? null : NativeRequested ? _nativeFailure ?? _viewFallback ?? GpuFallbackReason
        : _requestedDriver == "Software" ? null : GpuFallbackReason;
    private void NotifyGraphicsBackend()
    {
        var actual = ActualRenderBackend;
        var reason = GraphicsFallbackReason;
        if (actual == _previousBackend && reason == _previousFallback) return;
        _previousBackend = actual;
        _previousFallback = reason;
        GraphicsBackendChanged?.Invoke(this, EventArgs.Empty);
    }

    private VisualCollection? _nativeVisuals;
    private NativeViewportHost? _nativeHost;
    private NativeFramePresenter? _nativePresenter;
    private Task _previousPresenter = Task.CompletedTask;
    private TaskCompletionSource? _nativeReady;
    private bool _nativeDisplayed;
    private long _nativeSubmittedView = -1;
    private NativeFramePresenter.Publication? _nativePublication;
    private DrawingGroup? _nativeCubeDrawing;
    private (Size Size, double Dpi, CultureInfo Culture, Point? Point, bool Live)? _nativeMarkerKey;
    private (Size Size, double Dpi, CultureInfo Culture, bool Inches, Rect ZoomBox)? _nativeAnnotationKey;
    internal int PresentedCutCount => _nativeDisplayed ? _nativePublication?.Cuts ?? 0 : _gpuRenderer?.PublishedCutCount ?? 0;

    private void InitializeNativeHost()
    {
        NativeViewportHost? host = null;
        host = new NativeViewportHost(() =>
        {
            if (ReferenceEquals(host, _nativeHost) && !_renderSuspended && _program is not null)
                InvalidateGeometry();
        }, () =>
        {
            if (ReferenceEquals(host, _nativeHost)) StopNativePresenter();
        }, error =>
        {
            if (ReferenceEquals(host, _nativeHost)) NativeFailed(error);
        })
        { Visibility = Visibility.Collapsed, Focusable = false, IsHitTestVisible = false };
        _nativeHost = host;
        (_nativeVisuals ??= new VisualCollection(this)).Add(host);
        AddLogicalChild(host);
        InvalidateMeasure();
    }

    private void RetireNativeHost()
    {
        if (_nativeHost is not { } host) return;
        _nativeHost = null;
        // An HWND's pixel format and compositor surface belong to the graphics API that created
        // them. Keep its hidden window alive until Present and device teardown have finished.
        _ = RemoveHostAfterReleaseAsync(host, _previousPresenter);
    }

    private async Task RemoveHostAfterReleaseAsync(NativeViewportHost host, Task released)
    {
        try { await released; }
        finally
        {
            RemoveLogicalChild(host);
            _nativeVisuals?.Remove(host);
            host.Dispose();
            InvalidateMeasure();
        }
    }

    protected override int VisualChildrenCount => _nativeVisuals?.Count ?? 0;
    // VisualCollection clears the slot before disconnecting a child. WPF can walk this
    // subtree during that disconnection, and must see the temporarily empty slot.
    protected override Visual GetVisualChild(int index) => _nativeVisuals![index];

    protected override Size MeasureOverride(Size availableSize)
    {
        _nativeHost?.Measure(availableSize);
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _nativeHost?.Arrange(new Rect(finalSize));
        return base.ArrangeOverride(finalSize);
    }

    private void StopNativePresenter()
    {
        if (_nativePresenter is { } presenter)
        {
            _nativePresenter = null;
            presenter.Stop();
            _previousPresenter = presenter.Completion;
        }
        _nativeActive = false;
        if (_nativeHost is { Visibility: Visibility.Visible } host) host.Visibility = Visibility.Collapsed;
        _nativeDisplayed = false;
        _nativeCubeDrawing = null;
        _nativeMarkerKey = null;
        _nativeAnnotationKey = null;
        _nativePublication = null;
        _nativeSubmittedView = -1;
        _nativeReady?.TrySetResult();
        _nativeReady = null;
    }

    private void NativeFailed(Exception error)
    {
        _nativeFailure = error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            ? $"{NativeDriver} is unavailable in this installation."
            : $"{NativeDriver}: {error.GetBaseException().Message}";
        StopNativePresenter();
        if (_nativeHost is not null) _nativeHost.Visibility = Visibility.Collapsed;
        if (!_renderSuspended) InvalidateGeometry();
    }

    private bool TryRequestNativeRender()
    {
        if (_nativeHost is null || !NativeRequested) return false;
        _viewFallback = null;
        var program = _program;
        if (program is { HasMotion: true } && _nativeFailure is null
            && !NativePrecisionAvailable(CurrentCamera(), program))
            _viewFallback = "This camera requires higher projection precision.";
        if (ForceCpuRendering || _nativeFailure is not null || _viewFallback is not null || _renderSuspended
            || program is not { HasMotion: true } || ActualWidth < 1 || ActualHeight < 1)
        {
            // Keep the upload alive when a view-specific fallback is temporary. Ignore its late frames.
            if (_nativeActive)
            {
                _nativeActive = _nativeDisplayed = false;
                _nativeReady?.TrySetResult(); _nativeReady = null;
                _nativeSubmittedView = -1;
                _nativeHost.Visibility = Visibility.Collapsed;
                _renderAwaiting = false;
            }
            return false;
        }
        if (!_nativeActive)
        {
            InvalidateGpuRapidFrame();
            _viewRenderCancellation?.Cancel();
        }
        _nativeActive = true;
        if (_nativeHost.Visibility != Visibility.Visible) _nativeHost.Visibility = Visibility.Visible;
        if (_nativeDisplayed && PublishedViewVersion == DesiredViewVersion && _nativeSubmittedView == DesiredViewVersion)
        {
            _geometryDirty = _renderAwaiting = false;
            _renderTask = Task.CompletedTask;
            return true;
        }
        _nativeReady ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _renderTask = _nativeReady.Task;
        _renderAwaiting = true;
        _renderRequestInteractive = _interactiveRender;
        if (_nativeHost.Target == 0) return true;
        _nativePresenter ??= new NativeFramePresenter(NativeDriver, _nativeHost.Target, program, _previousPresenter,
            source => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (source.TakePublication() is { } latest) PublishNative(source, latest);
            }),
            (source, error) => Dispatcher.BeginInvoke(() => { if (ReferenceEquals(source, _nativePresenter)) NativeFailed(error); }));
        if (_nativeSubmittedView == DesiredViewVersion) return true;
        _nativeSubmittedView = DesiredViewVersion;
        var pixels = _nativeHost.ClientPixels;
        _nativePresenter.Request(new(CurrentCamera(), Math.Max(1, pixels.Width), Math.Max(1, pixels.Height), ShowRapids, DisplayInches, ColorByZ,
            DesiredViewVersion, ++RequestedRenderVersion, CurrentCubeState));
        return true;
    }

    private void PublishNative(NativeFramePresenter source, NativeFramePresenter.Publication publication)
    {
        if (!ReferenceEquals(source, _nativePresenter) || !_nativeActive || _renderSuspended
            || publication.Frame.Request <= PublishedRenderVersion) return;
        bool firstFrame = !_nativeDisplayed;
        _nativePublication = publication;
        _viewRenderCancellation?.Cancel();
        _nativeDisplayed = true;
        _gpuDisplaying = false;
        _pathFrame = null;
        _pathCamera = _displayedCamera = publication.Frame.Camera;
        PublishedViewVersion = publication.Frame.View;
        PublishedRenderVersion = publication.Frame.Request;
        _geometryDirty = PublishedViewVersion != DesiredViewVersion;
        if (!_geometryDirty)
        {
            _renderAwaiting = false;
            _renderRequestInteractive = false;
            _renderError = null;
            _nativeReady?.TrySetResult();
            _nativeReady = null;
            _renderTask = Task.CompletedTask;
        }
        NotifyGraphicsBackend();
        if (firstFrame && publication.NativeCube && _nativeHost is { } firstHost)
        {
            // A reused HWND can still hold a cube drawing from a previous fallback.
            using var clear = firstHost.Cube.RenderOpen();
            _nativeCubeDrawing = null;
        }
        if (_nativeHost is { } host) UpdateNativeOverlay(host);
        // WPF only needs to remove the previous software/D3DImage scene once. Subsequent
        // frames go straight to the child surface and the individual overlay visuals.
        if (firstFrame) InvalidateVisual();
    }

    private void UpdateNativeOverlay(NativeViewportHost host)
    {
        if (RenderSize.Width < 1 || RenderSize.Height < 1) return;
        host.UpdateScale(RenderSize);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var culture = CultureInfo.CurrentCulture;
        Point? point = (_toolPosition ?? _previewPosition) is { } position ? ProjectDisplayedPoint(position) : null;
        if (point is { } p && (p.X < -12 || p.Y < -12 || p.X > ActualWidth + 12 || p.Y > ActualHeight + 12))
            point = null;
        var marker = (RenderSize, dpi, culture, point, _toolPosition is not null);
        if (_nativeMarkerKey != marker)
        {
            _nativeMarkerKey = marker;
            using var dc = host.Marker.RenderOpen();
            if (point.HasValue) DrawMarker(dc);
        }
        var cube = _nativePublication?.NativeCube == true ? null : GetCubeDrawing();
        if (!ReferenceEquals(cube, _nativeCubeDrawing))
        {
            _nativeCubeDrawing = cube;
            using var dc = host.Cube.RenderOpen();
            if (cube is not null) dc.DrawDrawing(cube);
        }
        var box = _gesture == Gesture.ZoomBox && _dragging && _dragStart is { } end ? new Rect(_pressPosition, end) : Rect.Empty;
        var annotations = (RenderSize, dpi, culture, DisplayInches, box);
        if (_nativeAnnotationKey != annotations)
        {
            _nativeAnnotationKey = annotations;
            using var dc = host.Annotations.RenderOpen();
            DrawViewportAnnotations(dc);
        }
    }

    // Every retained group is centered before conversion to float. Bound its largest possible
    // projected offset and radius using the whole program box, including offscreen geometry.
    // A selected simplified tier can consume another 0.025 logical pixels of the error budget.
    private static bool NativePrecisionAvailable(ToolpathCamera camera, GCodeProgram program)
    {
        var lo = program.Min;
        var hi = program.Max;
        double rx = (hi.X - lo.X) / 2, ry = (hi.Y - lo.Y) / 2, rz = (hi.Z - lo.Z) / 2;
        var middle = new Vector3D(lo.X + rx, lo.Y + ry, lo.Z + rz) - camera.Center;
        double Bound(Vector3D axis, double screenOffset)
        {
            double center = Math.Abs(screenOffset) + Math.Abs(Vector3D.DotProduct(middle, axis)) * camera.Scale;
            double radius = (rx * Math.Abs(axis.X) + ry * Math.Abs(axis.Y) + rz * Math.Abs(axis.Z)) * camera.Scale;
            return (center + 2 * radius) * 5.6e-7;
        }
        double x = Bound(camera.Right, camera.Width / 2 + camera.PanX);
        double y = Bound(camera.Up, camera.Height / 2 + camera.PanY);
        double error = Math.Sqrt(x*x + y*y);
        return error <= (program.Segments.Count >= 100_000 ? .025 : .05);
    }
}
