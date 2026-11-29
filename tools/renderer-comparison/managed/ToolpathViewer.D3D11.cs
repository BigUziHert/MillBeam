using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    private readonly bool _nativeRequested = Environment.GetEnvironmentVariable("MILLBEAM_VIEWER_D3D11") == "1";
    private readonly bool _nativeStamp = Environment.GetEnvironmentVariable("MILLBEAM_D3D11_STAMP") == "1";
    private D3D11ViewportHost? _nativeHost;
    private D3D11FramePresenter? _nativePresenter;
    private Task _previousPresenter = Task.CompletedTask;
    private TaskCompletionSource? _nativeReady;
    private bool _nativeDisplayed;
    private long _nativeSubmittedView = -1;
    private D3D11FramePresenter.Publication? _nativePublication;
    internal string? D3D11FailureReason { get; private set; }
    internal string ActualRenderBackend => _nativeDisplayed ? "D3D11" : _gpuDisplaying ? "D3D9" : "Software";
    internal int PresentedCutCount => _nativeDisplayed ? _nativePublication?.Cuts ?? 0 : _gpuRenderer?.PublishedCutCount ?? 0;

    private void InitializeNativeHost()
    {
        if (!_nativeRequested) return;
        _nativeHost = new D3D11ViewportHost(() =>
        {
            if (_renderSuspended || _program is null) return;
            InvalidateGeometry();
        }, StopNativePresenter, NativeFailed)
        { Visibility = Visibility.Collapsed, Focusable = false, IsHitTestVisible = false };
        AddVisualChild(_nativeHost);
        AddLogicalChild(_nativeHost);
    }

    protected override int VisualChildrenCount => _nativeHost is null ? 0 : 1;
    protected override Visual GetVisualChild(int index) =>
        index == 0 && _nativeHost is not null ? _nativeHost : throw new ArgumentOutOfRangeException(nameof(index));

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
        _nativeDisplayed = false;
        _nativePublication = null;
        _nativeSubmittedView = -1;
        _nativeReady?.TrySetResult();
        _nativeReady = null;
    }

    private void NativeFailed(Exception error)
    {
        D3D11FailureReason = error.GetBaseException().Message;
        StopNativePresenter();
        if (_nativeHost is not null) _nativeHost.Visibility = Visibility.Collapsed;
        if (!_renderSuspended) InvalidateGeometry();
    }

    private bool TryRequestNativeRender()
    {
        if (_nativeHost is null || ForceCpuRendering || D3D11FailureReason is not null || _renderSuspended
            || ColorByZ || DisplayInches || _program is not { HasMotion: true } program || ActualWidth < 1 || ActualHeight < 1)
        {
            if (_nativeHost is { Visibility: Visibility.Visible } host)
            {
                StopNativePresenter();
                host.Visibility = Visibility.Collapsed;
            }
            return false;
        }
        _nativeHost.Visibility = Visibility.Visible;
        _nativeReady ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _renderTask = _nativeReady.Task;
        _renderAwaiting = true;
        _renderRequestInteractive = _interactiveRender;
        if (_nativeHost.Target == 0) return true;
        _nativePresenter ??= new D3D11FramePresenter(_nativeHost.Target, program, _previousPresenter,
            (source, publication) => Dispatcher.BeginInvoke(DispatcherPriority.Render, () => PublishNative(source, publication)),
            (source, error) => Dispatcher.BeginInvoke(() => { if (ReferenceEquals(source, _nativePresenter)) NativeFailed(error); }));
        if (_nativeSubmittedView == DesiredViewVersion) return true;
        _nativeSubmittedView = DesiredViewVersion;
        var dpi = GetViewerDeviceScale();
        int width = Math.Max(1, (int)Math.Round(ActualWidth * dpi.DpiScaleX));
        int height = Math.Max(1, (int)Math.Round(ActualHeight * dpi.DpiScaleY));
        _nativePresenter.Request(new(CurrentCamera(), width, height, ShowRapids, _nativeStamp ? (int)(DesiredViewVersion & int.MaxValue) : -1,
            DesiredViewVersion, ++RequestedRenderVersion));
        return true;
    }

    private void PublishNative(D3D11FramePresenter source, D3D11FramePresenter.Publication publication)
    {
        if (!ReferenceEquals(source, _nativePresenter) || _renderSuspended) return;
        _nativePublication = publication;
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
        InvalidateVisual();
    }
}
