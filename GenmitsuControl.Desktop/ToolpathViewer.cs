using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>
/// An orthographic 3D toolpath viewport. All model positions are millimetres, in work
/// coordinates. This shows commanded motion, not simulated material removal.
/// </summary>
public sealed partial class ToolpathViewer : FrameworkElement
{
    private const string ViewportHelp = "Left or middle drag to orbit · Right or Shift + middle drag to pan · Wheel to zoom at cursor · Ctrl + Shift + middle drag to zoom to a box · Shift + Alt + left/middle/right drag to rotate about a screen axis · F, F6, or middle double-click to fit · Home for fitted isometric view · Arrow keys to orbit 15°";
    private static readonly Brush BackgroundBrush = Brush("#F3F9FF");
    private static readonly Brush InkBrush = Brush("#193853");
    private static readonly Brush MutedBrush = Brush("#6C859A");
    private static readonly Brush PreviewBrush = Brush("#F5A623");
    private static readonly Brush LiveBrush = Brush("#125CD8");
    private DrawingGroup? _borderCorners;
    private static readonly Typeface TextTypeface = new("Segoe UI");
    private const int TextDrawingCacheLimit = 32;
    private readonly Dictionary<TextDrawingKey, TextDrawing> _textDrawingCache = new();
    private readonly record struct TextDrawingKey(string Text, double Size, Brush Brush, FontWeight Weight,
        double PixelsPerDip, CultureInfo Culture, bool Centered);
    private sealed record TextDrawing(double Width, double Height, DrawingGroup Drawing);

    public static readonly DependencyProperty ShowRapidsProperty = DependencyProperty.Register(
        nameof(ShowRapids), typeof(bool), typeof(ToolpathViewer),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender,
            (sender, _) => ((ToolpathViewer)sender).OnRapidVisibilityChanged()));

    public static readonly DependencyProperty DisplayInchesProperty = DependencyProperty.Register(
        nameof(DisplayInches), typeof(bool), typeof(ToolpathViewer),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, (sender, _) =>
        {
            var viewer = (ToolpathViewer)sender;
            if (viewer.NativeRequested) viewer.InvalidateGeometry();
        }));

    public bool ShowRapids
    {
        get => (bool)GetValue(ShowRapidsProperty);
        set => SetValue(ShowRapidsProperty, value);
    }

    public bool DisplayInches
    {
        get => (bool)GetValue(DisplayInchesProperty);
        set => SetValue(DisplayInchesProperty, value);
    }

    private GCodeProgram? _program;
    private GCodeProgram? _previewTimeline;
    public static readonly DependencyProperty ColorByZProperty = DependencyProperty.Register(
        nameof(ColorByZ), typeof(bool), typeof(ToolpathViewer),
        new PropertyMetadata(false, (sender, _) =>
        {
            var viewer = (ToolpathViewer)sender;
            viewer._viewRenderCancellation?.Cancel();
            viewer.InvalidateGeometry();
        }));
    public bool ColorByZ
    {
        get => (bool)GetValue(ColorByZProperty);
        set => SetValue(ColorByZProperty, value);
    }
    private AxisPosition _center = new(0, 0, 0);
    private AxisPosition? _toolPosition;
    private AxisPosition? _previewPosition;
    private double _zoom = 1;
    private double _scale = 1;
    private double _fitScale = 1;
    private bool _fitNeeded = true;
    private Vector _pan;
    private Point? _dragStart;
    private enum Gesture { None, Orbit, Pan, ZoomBox, RotateX, RotateY, RotateZ }
    private Gesture _gesture;
    private MouseButton? _gestureButton;
    private Point _pressPosition;
    private bool _dragging;
    private static readonly Pen ZoomBoxPen = Pen("#125CD8", 1.5);
    public static readonly DependencyProperty ReverseZoomDirectionProperty = DependencyProperty.Register(
        nameof(ReverseZoomDirection), typeof(bool), typeof(ToolpathViewer), new PropertyMetadata(false));
    public bool ReverseZoomDirection
    {
        get => (bool)GetValue(ReverseZoomDirectionProperty);
        set => SetValue(ReverseZoomDirectionProperty, value);
    }
    private bool _geometryDirty = true;
    private ToolpathRenderWorker? _renderWorker;
    private ToolpathRenderWorker.Frame? _pathFrame;
    private CancellationTokenSource _programRenderCancellation = new();
    private CancellationTokenSource? _viewRenderCancellation;
    private Task _renderTask = Task.CompletedTask;
    private readonly DispatcherTimer _detailTimer;
    private static readonly TimeSpan DetailDelay = TimeSpan.FromMilliseconds(350);
    private long _lastUncapturedInput;
    private bool _interactiveRender;
    private bool _wheelZoomInteractive;
    private bool _renderSuspended;
    private bool _renderAwaiting;
    private bool _renderRequestInteractive;
    private string? _renderError;

    internal bool RenderPending => !_renderSuspended && (_geometryDirty || _renderAwaiting || _orbitFocusPending);
    internal long RequestedRenderVersion { get; private set; }
    internal long PublishedRenderVersion { get; private set; }
    internal long DesiredViewVersion { get; private set; }
    internal long PublishedViewVersion { get; private set; }
    internal int RenderedSegmentCount => _nativeDisplayed && _nativePublication is { } native ? native.Cuts + native.Rapids
        : _gpuDisplaying && _gpuRenderer is { } renderer
        ? renderer.PublishedCutCount + (ShowRapids ? renderer.Rapids.Length : 0) : _pathFrame?.Segments ?? 0;
    internal double RenderMilliseconds => _nativeDisplayed ? _nativePublication?.DrawAndPresentMilliseconds ?? 0
        : _gpuDisplaying ? _gpuMilliseconds : _pathFrame?.Milliseconds ?? 0;
    internal double RenderPixelError => _gpuDisplaying ? _gpuPixelError : _pathFrame?.PixelError ?? 0;
    internal bool RenderIsInteractive => UsesGpuRendering ? _interactiveRender : _pathFrame?.Interactive ?? false;
    internal double ZoomFactor => _zoom;
    // Offline comparison switch: keep the old compositor/focus policy available
    // in the same binary so fast-drag measurements compare identical geometry.
    internal bool UseLegacyInteractionScheduling { get; init; }
    internal long RenderVisualCount { get; private set; }
    internal long GeometryVisualInvalidationCount { get; private set; }
    internal long DetailTimerRestartCount { get; private set; }

    public ToolpathViewer()
    {
        Focusable = true;
        ClipToBounds = true;

        Cursor = Cursors.Hand;
        MinWidth = 120;
        MinHeight = 150;
        ToolTip = ViewportHelp;
        _detailTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = DetailDelay };
        _detailTimer.Tick += (_, _) =>
        {
            if (IsMouseCaptured) { _detailTimer.Stop(); return; }
            var remaining = DetailDelay - Stopwatch.GetElapsedTime(_lastUncapturedInput);
            if (remaining > TimeSpan.Zero)
            {
                _detailTimer.Interval = remaining;
                return;
            }
            EndInteractiveRender();
        };
        Unloaded += (_, _) =>
        {
            ResetPointerOrbit();
            _renderSuspended = true;
            _renderAwaiting = false;
            _interactiveRender = false;
            _detailTimer.Stop();
            _programRenderCancellation.Cancel();
            _viewRenderCancellation?.Cancel();
            _renderWorker?.Dispose();
            _renderWorker = null;
            _focusWorker?.Dispose();
            _focusWorker = null;
            ResetGpuRenderer();
            NotifyGraphicsBackend();
        };
        Loaded += (_, _) =>
        {
            _renderSuspended = false;
            if (_programRenderCancellation.IsCancellationRequested)
            {
                _programRenderCancellation.Dispose();
                _programRenderCancellation = new CancellationTokenSource();
            }
            InvalidateGeometry();
        };
    }

    protected override void OnToolTipOpening(System.Windows.Controls.ToolTipEventArgs e)
    {
        string? detail = GraphicsFallbackReason ?? _rapidRasterFailure;
        ToolTip = detail is null ? ViewportHelp : $"{ViewportHelp}{Environment.NewLine}{detail}";
        base.OnToolTipOpening(e);
    }

    public void SetProgram(GCodeProgram? program)
    {
        _previewTimeline = program;
        if (program is not null && !ReferenceEquals(program, _program) && ReferenceEquals(program.Segments, _program?.Segments))
            return;
        _programRenderCancellation.Cancel();
        _programRenderCancellation.Dispose();
        _programRenderCancellation = new CancellationTokenSource();
        _viewRenderCancellation?.Cancel();
        ResetGpuRenderer();
        _renderAwaiting = false;
        _renderRequestInteractive = false;
        _renderWorker?.Dispose();
        _renderWorker = null;
        _focusWorker?.Dispose();
        _focusWorker = null;
        _pathFrame = null;
        _pathCamera = null;
        _renderError = null;
        _interactiveRender = false;
        _detailTimer.Stop();
        _program = program;
        _viewFallback = null;
        NotifyGraphicsBackend();
        _toolPosition = null;
        _previewPosition = null;
        SetProgress(0);
        Fit();
    }

    public void SetView(string view)
    {
        SetCameraDirection(ViewDirection(view));
        Fit();
    }

    public void Fit()
    {
        ResetPointerOrbit();
        _center = _program is { HasMotion: true } program
            ? ModelMidpoint(program)
            : new AxisPosition(0, 0, 0);
        _zoom = 1;
        _pan = default;
        _fitNeeded = true;
        InvalidateGeometry();
    }

    /// <summary>Places the preview marker on the estimated timeline, including feed rates and dwells.</summary>
    public void SetProgress(double fraction)
    {
        fraction = double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) : 0;
        AxisPosition? position = _previewTimeline is { HasMotion: true } timeline
            ? timeline.GetPreviewPosition(TimeSpan.FromSeconds(timeline.EstimatedDuration.TotalSeconds * fraction)) : null;
        if (Equals(_previewPosition, position)) return;
        _previewPosition = position;
        if (_toolPosition is null) InvalidateVisual();
    }

    /// <summary>Pass a current work-coordinate position, or null to show the preview marker.</summary>
    public void SetToolPosition(AxisPosition? position)
    {
        if (position is not null && (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(position.Z)))
            position = null;
        if (Equals(_toolPosition, position)) return;
        _toolPosition = position;
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _borderCorners = null;
        InvalidateGeometry();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateGeometry();
    }

    protected override void OnRender(DrawingContext dc)
    {
        RenderVisualCount++;
        base.OnRender(dc);
        if (ActualWidth < 1 || ActualHeight < 1) return;
        dc.DrawRectangle(BackgroundBrush, null, new Rect(RenderSize));
        UpdateScale();
        if (_geometryDirty && !_renderSuspended) RequestPathRender();
        NotifyGraphicsBackend();
        // Present one camera snapshot for the whole scene. A cached path may lag
        // the desired camera during interaction, but its grid and markers must not.
        _displayedCamera = (UsesGpuRendering || _pathFrame is not null) && _pathCamera is { } camera ? camera : CurrentCamera();
        if (_nativeDisplayed && _nativeHost is not null)
        {
            UpdateNativeOverlay(_nativeHost);
            return;
        }
        DrawGrid(dc, _displayedCamera);

        if (_program is { HasMotion: true })
        {
            if (_gpuDisplaying && _gpuRenderer is { HasFrame: true } gpu)
            {
                var imageBounds = new Rect(0, 0, _displayedCamera.Width, _displayedCamera.Height);
                if (ShowRapids && HasCurrentGpuRapidOverlay)
                {
                    if (_gpuRapidRenderer is { UsesCutSurface: false } rapidGpu) dc.DrawImage(rapidGpu.Image, imageBounds);
                }
                else if (ShowRapids && HasCurrentGpuRapidLayer && _gpuRapids is { } rapids) dc.DrawImage(rapids.Image, imageBounds);
                dc.DrawImage(gpu.Image, imageBounds);
            }
            else if (_pathFrame is { } frame)
            {
                // These frozen bitmaps are retained between overlay updates.
                // Marker movement and cube hover never re-rasterize the path.
                var imageBounds = new Rect(0, 0, _displayedCamera.Width, _displayedCamera.Height);
                if (ShowRapids) dc.DrawImage(frame.Rapids, imageBounds);
                dc.DrawImage(frame.Cuts, imageBounds);
            }
            if (_gpuDisplaying || _pathFrame is not null) DrawMarker(dc);
        }
        else
        {
            DrawEmptyState(dc);
        }

        DrawViewportChrome(dc);
    }

    private void DrawViewportChrome(DrawingContext dc)
    {
        DrawViewCube(dc);
        DrawViewportAnnotations(dc);
    }

    private void DrawViewportAnnotations(DrawingContext dc)
    {
        if (_gesture == Gesture.ZoomBox && _dragging && _dragStart is { } boxEnd)
            dc.DrawRectangle(null, ZoomBoxPen, new Rect(_pressPosition, boxEnd));
        DrawText(dc, $"Work coordinates · {(DisplayInches ? "in" : "mm")}", 12, 16, 13, MutedBrush);
        if (_program is { HasMotion: true })
        {
            var status = _nativeDisplayed ? null : _renderError ?? (_gpuDisplaying && ShowRapids && _rapidRasterFailure is not null && !HasCurrentGpuRapidOverlay
                ? "Rapid preview unavailable" : !_gpuDisplaying && GpuFallbackReason is not null
                ? "Software preview" : RenderPending ? "Updating preview…" : !_gpuDisplaying && _pathFrame is not null && _program.Segments.Count >= 30_000
                ? "Adaptive preview · zoom in for detail" : null);
            if (status is not null) DrawText(dc, status, 11, 16, ActualHeight - 27, MutedBrush);
        }
        if (Parent is System.Windows.Controls.Border { CornerRadius.TopLeft: > 0 } border)
        {
            // Clip only the four corners optically. A rounded visual-tree clip forces
            // WPF to mask the full D3D surface again on every composition.
            if (_borderCorners is null)
            {
                var bounds = new Rect(RenderSize);
                double radius = border.CornerRadius.TopLeft, stroke = border.BorderThickness.Left;
                var rectangle = new RectangleGeometry(bounds);
                var inner = new RectangleGeometry(bounds, Math.Max(0, radius - stroke), Math.Max(0, radius - stroke));
                var outerBounds = bounds;
                outerBounds.Inflate(stroke, stroke);
                var outer = new RectangleGeometry(outerBounds, radius, radius);
                _borderCorners = new DrawingGroup();
                using (var corner = _borderCorners.Open())
                {
                    corner.DrawGeometry(border.BorderBrush, null, new CombinedGeometry(GeometryCombineMode.Exclude, rectangle, inner));
                    corner.DrawGeometry(TryFindResource("Panel") as Brush ?? BackgroundBrush, null,
                        new CombinedGeometry(GeometryCombineMode.Exclude, rectangle, outer));
                }
                if (_borderCorners.CanFreeze) _borderCorners.Freeze();
            }
            dc.DrawDrawing(_borderCorners);
        }
    }

    /// <summary>Waits for the latest requested camera, never an obsolete pending frame.</summary>
    internal async Task WaitForRenderAsync()
    {
        if (_interactiveRender && !IsMouseCaptured)
            EndInteractiveRender();
        while (!_renderSuspended)
        {
            if (_geometryDirty) { UpdateScale(); RequestPathRender(); }
            var pending = _renderTask;
            await Task.WhenAll(pending, _focusTask);
            if (!_geometryDirty && !_orbitFocusPending && ReferenceEquals(pending, _renderTask))
            {
                if (_renderError is not null) throw new InvalidOperationException(_renderError);
                return;
            }
        }
    }

    private void RequestPathRender()
    {
        if (TryRequestNativeRender()) return;
        if (TryRequestGpuRender()) return;
        // Input may arrive much faster than even a coarse frame can finish.
        // Keep only the desired camera dirty while one interactive frame runs.
        if (_interactiveRender && _renderAwaiting && _renderRequestInteractive
            && _viewRenderCancellation?.IsCancellationRequested == false) return;
        _geometryDirty = false;
        _viewRenderCancellation?.Cancel();
        _viewRenderCancellation?.Dispose();
        _viewRenderCancellation = new CancellationTokenSource();
        var version = ++RequestedRenderVersion;
        var viewVersion = DesiredViewVersion;
        if (_program is not { HasMotion: true } program || ActualWidth < 1 || ActualHeight < 1)
        {
            _pathFrame = null;
            _pathCamera = null;
            PublishedRenderVersion = version;
            PublishedViewVersion = viewVersion;
            _renderAwaiting = false;
            _renderTask = Task.CompletedTask;
            NotifyGraphicsBackend();
            return;
        }
        _renderWorker ??= new ToolpathRenderWorker();
        // Precision fallback can precede the first orbit. Reuse the immutable
        // index prepared with GPU geometry instead of allocating and scanning twice.
        if (_gpuRenderer is { } renderer) _renderWorker.SetPreparedFocusIndex(renderer.FocusIndex);
        var dpi = GetViewerDeviceScale();
        var request = new ToolpathRenderWorker.Request(program, new Vector3D(_center.X, _center.Y, _center.Z),
            _cameraRight, _cameraUp, _scale, _pan.X, _pan.Y, ActualWidth, ActualHeight, _interactiveRender,
            _programRenderCancellation.Token, _viewRenderCancellation.Token, dpi.DpiScaleX, dpi.DpiScaleY, ColorByZ);
        _renderError = null;
        _renderAwaiting = true;
        _renderRequestInteractive = request.Interactive;
        _renderTask = RenderAndPublishAsync(_renderWorker, request, version, viewVersion);
    }

    private async Task RenderAndPublishAsync(ToolpathRenderWorker worker, ToolpathRenderWorker.Request request, long version, long viewVersion)
    {
        try
        {
            var frame = await worker.RenderAsync(request).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                bool mayPresentInteractiveFrame = request.Interactive && _interactiveRender;
                if (_renderSuspended || _geometryDirty && !mayPresentInteractiveFrame || request.Cancellation.IsCancellationRequested
                    || request.ProgramCancellation.IsCancellationRequested || version != RequestedRenderVersion || version <= PublishedRenderVersion
                    || !ReferenceEquals(request.Program, _program)) return;
                _pathFrame = frame;
                _gpuDisplaying = false;
                _pathCamera = new ToolpathCamera(request.Center, request.Right, request.Up, request.Scale,
                    request.PanX, request.PanY, request.Width, request.Height);
                PublishedRenderVersion = version;
                PublishedViewVersion = viewVersion;
                _renderAwaiting = false;
                NotifyGraphicsBackend();
                InvalidateVisual();
                if (_geometryDirty && _interactiveRender)
                {
                    UpdateScale();
                    RequestPathRender();
                }
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (Dispatcher.HasShutdownStarted) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (version != RequestedRenderVersion || _renderSuspended || request.Cancellation.IsCancellationRequested
                    || request.ProgramCancellation.IsCancellationRequested || !ReferenceEquals(request.Program, _program)) return;
                _pathFrame = null;
                _pathCamera = null;
                _renderError = "Preview rendering failed: " + error.Message;
                _renderAwaiting = false;
                ResetPointerOrbit();
                NotifyGraphicsBackend();
                InvalidateVisual();
            }, DispatcherPriority.Background);
        }
    }

    private void UpdateScale()
    {
        if (!_fitNeeded)
        {
            _scale = _fitScale * _zoom;
            return;
        }
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        _fitScale = _program is { HasMotion: true } program
            ? FitScale(program.Min, program.Max)
            : Math.Min(ActualWidth, ActualHeight) / 180;
        _scale = _fitScale * _zoom;
        _fitNeeded = false;
    }

    private double FitScale(AxisPosition first, AxisPosition second)
    {
        // Projection of an axis-aligned box onto an orthographic camera axis.
        var span = new Vector3D(Math.Abs(second.X - first.X), Math.Abs(second.Y - first.Y), Math.Abs(second.Z - first.Z));
        double padding = span.Length * .05;
        span += new Vector3D(padding, padding, padding);
        if (span.LengthSquared == 0) return Math.Min(ActualWidth, ActualHeight) / 10;
        double ProjectSpan(Vector3D axis) =>
            Math.Abs(axis.X) * span.X + Math.Abs(axis.Y) * span.Y + Math.Abs(axis.Z) * span.Z;
        return Math.Min(ActualWidth / ProjectSpan(_cameraRight), ActualHeight / ProjectSpan(_cameraUp));
    }

    private void ZoomToBox(Point first, Point last)
    {
        if (first == last) return;
        UpdateScale();
        var camera = CurrentCamera();
        AxisPosition Unproject(Point point)
        {
            var offset = camera.Right * ((point.X - camera.Width / 2 - camera.PanX) / camera.Scale)
                - camera.Up * ((point.Y - camera.Height / 2 - camera.PanY) / camera.Scale);
            return new AxisPosition(_center.X + offset.X, _center.Y + offset.Y, _center.Z + offset.Z);
        }
        var a = Unproject(first);
        var b = Unproject(last);
        double zoom = FitScale(a, b) / _fitScale;
        if (!AllowedZoom(zoom)) return;
        _center = new AxisPosition((a.X + b.X) / 2, (a.Y + b.Y) / 2, (a.Z + b.Z) / 2);
        _pan = default;
        _zoom = zoom;
        UpdateScale();
        InvalidateGeometry();
    }

    private void DrawMarker(DrawingContext dc)
    {
        var position = _toolPosition ?? _previewPosition;
        if (position is null) return;
        var point = ProjectDisplayedPoint(position);
        if (point.X < -12 || point.Y < -12 || point.X > ActualWidth + 12 || point.Y > ActualHeight + 12) return;
        var brush = _toolPosition is null ? PreviewBrush : LiveBrush;
        dc.DrawEllipse(Brushes.White, FrozenPen(brush, 2), point, 6, 6);
        dc.DrawEllipse(brush, null, point, 2.5, 2.5);
        dc.DrawLine(FrozenPen(brush, 1.5), new Point(point.X, point.Y - 12), new Point(point.X, point.Y - 7));
        dc.DrawLine(FrozenPen(brush, 1.5), new Point(point.X + 7, point.Y), new Point(point.X + 12, point.Y));
        var label = _toolPosition is null ? "PREVIEW" : "LIVE TOOL";
        var size = MeasureText(label, 10, brush);
        double x = Math.Clamp(point.X + 13, 8, Math.Max(8, ActualWidth - size.Width - 8));
        double y = Math.Clamp(point.Y - 22, 38, Math.Max(38, ActualHeight - 24));
        dc.DrawRoundedRectangle(Brushes.White, null, new Rect(x - 4, y - 2, size.Width + 8, size.Height + 4), 3, 3);
        DrawText(dc, size, new Point(x, y));
    }

    private void DrawEmptyState(DrawingContext dc)
    {
        var title = MeasureText("Your project, in 3D", 21, InkBrush);
        var detail = MeasureText("Import G-code to inspect the toolpath.", 13, MutedBrush);
        var center = new Point(ActualWidth / 2, ActualHeight / 2 - 10);
        var cardWidth = Math.Min(ActualWidth - 24, Math.Max(title.Width, detail.Width) + 44);
        dc.DrawRoundedRectangle(BackgroundBrush, null, new Rect(center.X - cardWidth / 2, center.Y - 26, cardWidth, 88), 10, 10);
        DrawText(dc, title, new Point(center.X - title.Width / 2, center.Y - 16));
        DrawText(dc, detail, new Point(center.X - detail.Width / 2, center.Y + 18));
    }

    private static Gesture GetGesture(MouseButton button, ModifierKeys modifiers) => (button, modifiers) switch
    {
        (MouseButton.Middle, ModifierKeys.Control | ModifierKeys.Shift) => Gesture.ZoomBox,
        (MouseButton.Left, ModifierKeys.Shift | ModifierKeys.Alt) => Gesture.RotateX,
        (MouseButton.Middle, ModifierKeys.Shift | ModifierKeys.Alt) => Gesture.RotateY,
        (MouseButton.Right, ModifierKeys.Shift | ModifierKeys.Alt) => Gesture.RotateZ,
        (MouseButton.Middle, ModifierKeys.Shift) or (MouseButton.Right, ModifierKeys.None) => Gesture.Pan,
        (MouseButton.Middle or MouseButton.Left, ModifierKeys.None) => Gesture.Orbit,
        _ => Gesture.None
    };

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (_gestureButton.HasValue) return;
        var gesture = GetGesture(e.ChangedButton, Keyboard.Modifiers);
        if (gesture == Gesture.None) return;
        Focus();
        if (e.ClickCount == 2 && e.ChangedButton == MouseButton.Middle && gesture == Gesture.Orbit)
        {
            Fit();
            e.Handled = true;
            return;
        }
        if (!CaptureMouse()) return;
        _gesture = gesture;
        _gestureButton = e.ChangedButton;
        _pressPosition = e.GetPosition(this);
        _dragStart = _pressPosition;
        _dragging = false;
        if (gesture == Gesture.Orbit && e.ChangedButton == MouseButton.Left) BeginViewCubeDrag(_pressPosition);
        if (gesture is Gesture.Pan or Gesture.ZoomBox) ResetPointerOrbit();
        Cursor = gesture switch { Gesture.Pan => Cursors.ScrollAll, Gesture.ZoomBox => Cursors.Cross, _ => Cursors.SizeAll };
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var current = e.GetPosition(this);
        if (_dragStart is not Point previous || !IsMouseCaptured)
        {
            UpdateViewCubeHover(current);
            return;
        }
        if (!_dragging)
        {
            var displacement = current - _pressPosition;
            if (Math.Abs(displacement.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(displacement.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _dragging = true;
            _cubeHover = null;
        }
        var delta = current - previous;
        if (delta.X == 0 && delta.Y == 0) { e.Handled = true; return; }
        _dragStart = current;
        switch (_gesture)
        {
            case Gesture.Pan: PanInteractive(delta.X, delta.Y); break;
            case Gesture.ZoomBox: InvalidateVisual(); break;
            case Gesture.Orbit:
                BeginPointerOrbit(previous);
                OrbitPointer(delta.X, delta.Y);
                break;
            default:
                if (delta.Y == 0) break;
                BeginPointerOrbit(previous);
                RotateAboutScreenAxis(_gesture, delta.Y);
                break;
        }
        e.Handled = true;
    }

    private void RotateAboutScreenAxis(Gesture gesture, double vertical)
    {
        if (vertical == 0 || ActualHeight <= 0) return;
        var axis = gesture switch { Gesture.RotateX => _cameraRight, Gesture.RotateY => _cameraUp, _ => _cameraDirection };
        double halfAngle = -vertical * 2 * Math.PI / ActualHeight;
        MarkInteractiveRender();
        _orbitOrientation = RotateOrbit(_orbitOrientation, axis * Math.Sin(halfAngle), Math.Cos(halfAngle));
        ApplyOrbitOrientation();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton != _gestureButton) return;
        if (_cubeDragging && !_dragging) ActivateViewCube(e.GetPosition(this));
        if (_gesture == Gesture.ZoomBox && _dragging) ZoomToBox(_pressPosition, e.GetPosition(this));
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        bool clearZoomBox = _gesture == Gesture.ZoomBox && _dragging;
        double previousCubeOpacity = ViewCubeOpacity;
        _gestureButton = null;
        _gesture = Gesture.None;
        _dragStart = null;
        _cubeDragging = false;
        _dragging = false;
        UpdateViewCubeHover(e.GetPosition(this), ReadCubePose(out _), previousCubeOpacity);
        Cursor = Cursors.Hand;
        EndPointerOrbit();
        // Hover changes and software detail settlement invalidate their own display.
        // A plain click or release has no additional viewport pixels to update.
        if (clearZoomBox) InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!IsMouseCaptured) UpdateViewCubeHover(new Point(-1, -1));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key is Key.Home or Key.F or Key.F6 or Key.Left or Key.Right or Key.Up or Key.Down)
            ResetPointerOrbit();
        switch (e.Key)
        {
            case Key.Home: SetView("ISO"); break;
            case Key.F:
            case Key.F6: Fit(); break;
            case Key.Left: OrbitCamera(-Math.PI / 12, 0); break;
            case Key.Right: OrbitCamera(Math.PI / 12, 0); break;
            case Key.Up: OrbitCamera(0, Math.PI / 12); break;
            case Key.Down: OrbitCamera(0, -Math.PI / 12); break;
            default: return;
        }
        InvalidateGeometry();
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        ZoomWheel(e.Delta, e.GetPosition(this));
        e.Handled = true;
    }

    internal void ZoomWheel(int delta, Point anchor)
    {
        // Fusion's PowerMill preset changes orthographic view extent linearly:
        // +120 -> 110%, -120 -> 90%, +360 -> 130% (measured through its camera API).
        // Scale is the inverse of extent. Keep sub-notch deltas proportional and
        // ignore an event that would make the extent zero or negative.
        double extentFactor = 1 + (ReverseZoomDirection ? -1d : 1d) * delta / 1200d;
        if (extentFactor > 0) ZoomInteractive(1 / extentFactor, anchor, wheel: true);
    }

    private void InvalidateGeometry()
    {
        if (!_interactiveRender || !_renderAwaiting || !_renderRequestInteractive)
            _viewRenderCancellation?.Cancel();
        DesiredViewVersion++;
        // Wake WPF on the first camera change after publication. Waiting only for
        // its next Rendering callback can leave a dirty camera idle for several
        // refreshes. Later input packets share that wake and the latest camera.
        if (_geometryDirty && _gpuFrameScheduled && _gpuDisplaying && _interactiveRender) return;
        _geometryDirty = true;
        if (NativeRequested && _nativeHost is { Target: not 0 } && _program is not null && !_renderSuspended)
        {
            UpdateScale();
            // The child HWND consumes the new camera immediately. Its publication updates
            // the overlays. Redrawing the previous view here only adds compositor work.
            if (TryRequestNativeRender() && _nativeDisplayed) return;
        }
        GeometryVisualInvalidationCount++;
        InvalidateVisual();
    }

    private void MarkInteractiveRender(bool wheel = false)
    {
        if (!_interactiveRender && _gpuRapidWork is { } work && !work.Cancellation.IsCancellationRequested)
            InvalidateGpuRapidFrame();
        _interactiveRender = true;
        _wheelZoomInteractive = wheel;
        // A captured gesture settles at LostMouseCapture. Wheel and synthetic input
        // have no release event, so extend one idle deadline without rescheduling a
        // dispatcher operation for each high-resolution input packet.
        if (IsMouseCaptured)
        {
            if (_detailTimer.IsEnabled) _detailTimer.Stop();
            return;
        }
        _lastUncapturedInput = Stopwatch.GetTimestamp();
        if (!_detailTimer.IsEnabled)
        {
            _detailTimer.Interval = DetailDelay;
            _detailTimer.Start();
            DetailTimerRestartCount++;
        }
    }

    /// <summary>Accumulate trackball rotations between consecutive input samples.</summary>
    internal void OrbitPointer(double horizontalPixels, double verticalPixels)
    {
        if (!double.IsFinite(horizontalPixels) || !double.IsFinite(verticalPixels)) return;
        BeginPointerOrbit();
        var position = _orbitDragPosition + new Vector(horizontalPixels, verticalPixels);
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y)) return;
        MarkInteractiveRender();
        _orbitOrientation = TrackballOrbit(_orbitOrientation, _orbitDragPosition, position,
            _orbitDragWidth, _orbitDragHeight, _orbitTrackballCenter);
        _orbitDragPosition = position;
        ApplyOrbitOrientation();
    }

    /// <summary>Shared camera/render scheduling for pointer input and the performance harness.</summary>
    internal void OrbitInteractive(double horizontalRadians, double verticalRadians)
    {
        MarkInteractiveRender();
        OrbitCamera(horizontalRadians, verticalRadians);
    }

    internal void EndInteractiveRender()
    {
        _detailTimer.Stop();
        if (!_interactiveRender) return;
        _interactiveRender = false;
        // Native geometry, rapids and LOD already use their final quality during a drag.
        // The pending last input (if any) will still publish its matching camera.
        if (_nativeActive) { _renderRequestInteractive = false; return; }
        InvalidateGeometry();
    }

    private TextDrawing MeasureText(string text, double size, Brush brush, FontWeight? weight = null, bool centered = false) =>
        GetTextDrawing(new TextDrawingKey(text, size, brush, weight ?? FontWeights.Normal,
            VisualTreeHelper.GetDpi(this).PixelsPerDip, CultureInfo.CurrentCulture, centered));

    private TextDrawing GetTextDrawing(TextDrawingKey key)
    {
        if (_textDrawingCache.TryGetValue(key, out var cached)) return cached;
        cached = CreateTextDrawing(key);
        if (_textDrawingCache.Count >= TextDrawingCacheLimit) _textDrawingCache.Clear();
        _textDrawingCache.Add(key, cached);
        return cached;
    }

    private static TextDrawing CreateTextDrawing(TextDrawingKey key)
    {
        var text = new FormattedText(key.Text, key.Culture, FlowDirection.LeftToRight, TextTypeface,
            key.Size, key.Brush, null, TextFormattingMode.Display, key.PixelsPerDip);
        if (key.Weight != FontWeights.Normal) text.SetFontWeight(key.Weight);
        var drawing = new DrawingGroup();
        double width = text.Width, height = text.Height;
        // Keep the cube label's original local baseline inside the drawing. Adding
        // a separate centering transform changes subpixel rounding in oblique views.
        using (var context = drawing.Open())
            context.DrawText(text, key.Centered ? new Point(-width / 2, -height / 2) : new Point());
        drawing.Freeze();
        return new TextDrawing(width, height, drawing);
    }

    private static void DrawText(DrawingContext dc, TextDrawing text, Point point)
    {
        dc.PushTransform(new TranslateTransform(point.X, point.Y));
        dc.DrawDrawing(text.Drawing);
        dc.Pop();
    }

    private void DrawText(DrawingContext dc, string text, double size, double x, double y, Brush brush)
    {
        var dpi = GetViewerDeviceScale();
        DrawText(dc, MeasureText(text, size, brush),
            new Point(Math.Round(x * dpi.DpiScaleX) / dpi.DpiScaleX, Math.Round(y * dpi.DpiScaleY) / dpi.DpiScaleY));
    }

    private static Brush Brush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private static Pen Pen(string color, double width) => FrozenPen(Brush(color), width);

    private static Pen FrozenPen(Brush brush, double width, DashStyle? dash = null)
    {
        var pen = new Pen(brush, width);
        if (dash is not null) pen.DashStyle = dash;
        pen.Freeze();
        return pen;
    }
}
