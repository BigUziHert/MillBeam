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
    private const string ViewportHelp = "Drag or Shift + middle drag to orbit · Mouse wheel to zoom at cursor · Right or middle drag to pan · Double-click to fit · Select cube faces, edges or corners to change view";
    private static readonly Brush BackgroundBrush = Brush("#F3F9FF");
    private static readonly Brush InkBrush = Brush("#193853");
    private static readonly Brush MutedBrush = Brush("#6C859A");
    private static readonly Brush PreviewBrush = Brush("#F5A623");
    private static readonly Brush LiveBrush = Brush("#125CD8");
    private static readonly Pen GridPen = Pen("#DCE7EF", 0.7);
    private static readonly Pen ZeroGridPen = Pen("#C3D5E2", 1);
    private static readonly Typeface TextTypeface = new("Segoe UI");

    public static readonly DependencyProperty ShowRapidsProperty = DependencyProperty.Register(
        nameof(ShowRapids), typeof(bool), typeof(ToolpathViewer),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayInchesProperty = DependencyProperty.Register(
        nameof(DisplayInches), typeof(bool), typeof(ToolpathViewer),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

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
    private AxisPosition _center = new(0, 0, 0);
    private AxisPosition? _toolPosition;
    private AxisPosition? _previewPosition;
    private double _zoom = 1;
    private double _scale = 1;
    private double _fitScale = 1;
    private bool _fitNeeded = true;
    private Vector _pan;
    private Point? _dragStart;
    private bool _panning;
    private bool _geometryDirty = true;
    private ToolpathRenderWorker? _renderWorker;
    private ToolpathRenderWorker.Frame? _pathFrame;
    private CancellationTokenSource _programRenderCancellation = new();
    private CancellationTokenSource? _viewRenderCancellation;
    private Task _renderTask = Task.CompletedTask;
    private readonly DispatcherTimer _detailTimer;
    private bool _interactiveRender;
    private bool _renderSuspended;
    private bool _renderAwaiting;
    private bool _renderRequestInteractive;
    private string? _renderError;

    internal bool RenderPending => !_renderSuspended && (_geometryDirty || _renderAwaiting);
    internal long RequestedRenderVersion { get; private set; }
    internal long PublishedRenderVersion { get; private set; }
    internal long DesiredViewVersion { get; private set; }
    internal long PublishedViewVersion { get; private set; }
    internal int RenderedSegmentCount => _pathFrame?.Segments ?? 0;
    internal double RenderMilliseconds => _pathFrame?.Milliseconds ?? 0;
    internal double RenderPixelError => _pathFrame?.PixelError ?? 0;
    internal bool RenderIsInteractive => _pathFrame?.Interactive ?? false;
    internal double ZoomFactor => _zoom;

    public ToolpathViewer()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        MinWidth = 120;
        MinHeight = 150;
        ToolTip = ViewportHelp;
        _detailTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(160) };
        _detailTimer.Tick += (_, _) =>
        {
            if (IsMouseCaptured) return;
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

    public void SetProgram(GCodeProgram? program)
    {
        _programRenderCancellation.Cancel();
        _programRenderCancellation.Dispose();
        _programRenderCancellation = new CancellationTokenSource();
        _viewRenderCancellation?.Cancel();
        _renderAwaiting = false;
        _renderRequestInteractive = false;
        _renderWorker?.Dispose();
        _renderWorker = null;
        _pathFrame = null;
        _pathCamera = null;
        _renderError = null;
        _interactiveRender = false;
        _detailTimer.Stop();
        _program = program;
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
            ? new AxisPosition((program.Min.X + program.Max.X) / 2, (program.Min.Y + program.Max.Y) / 2,
                (program.Min.Z + program.Max.Z) / 2)
            : new AxisPosition(0, 0, 0);
        _zoom = 1;
        _pan = default;
        _fitNeeded = true;
        InvalidateGeometry();
    }

    /// <summary>Places the preview marker on the estimated timeline, including feed rates and dwells.</summary>
    public void SetProgress(double fraction)
    {
        if (_program is null || _program.Segments.Count == 0)
        {
            _previewPosition = null;
            InvalidateVisual();
            return;
        }

        fraction = double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) : 0;
        _previewPosition = _program.GetPreviewPosition(TimeSpan.FromSeconds(_program.EstimatedDuration.TotalSeconds * fraction));
        InvalidateVisual();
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
        _fitNeeded = true;
        InvalidateGeometry();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 1 || ActualHeight < 1) return;
        dc.DrawRectangle(BackgroundBrush, null, new Rect(RenderSize));
        UpdateScale();
        if (_geometryDirty && !_renderSuspended) RequestPathRender();
        // Present one camera snapshot for the whole scene. A cached path may lag
        // the desired camera during interaction, but its grid and markers must not.
        _displayedCamera = _pathFrame is not null && _pathCamera is { } camera ? camera : CurrentCamera();
        DrawGrid(dc, _displayedCamera);

        if (_program is { HasMotion: true })
        {
            if (_pathFrame is { } frame)
            {
                // These frozen bitmaps are retained between overlay updates.
                // Marker movement and cube hover never re-rasterize the path.
                var imageBounds = new Rect(0, 0, _displayedCamera.Width, _displayedCamera.Height);
                if (ShowRapids) dc.DrawImage(frame.Rapids, imageBounds);
                dc.DrawImage(frame.Cuts, imageBounds);
            }
            if (_pathFrame is not null) DrawMarker(dc);
        }
        else
        {
            DrawEmptyState(dc);
        }

        DrawViewCube(dc);
        DrawText(dc, $"Work coordinates · {(DisplayInches ? "in" : "mm")}", 12, 16, 13, MutedBrush);
        if (_program is { HasMotion: true })
        {
            var status = _renderError ?? (RenderPending ? "Updating preview…" : _pathFrame is not null && _program.Segments.Count >= 30_000
                ? "Adaptive preview · zoom in for detail" : null);
            if (status is not null) DrawText(dc, status, 11, 16, ActualHeight - 27, MutedBrush);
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
            await pending;
            if (!_geometryDirty && ReferenceEquals(pending, _renderTask))
            {
                if (_renderError is not null) throw new InvalidOperationException(_renderError);
                return;
            }
        }
    }

    private void RequestPathRender()
    {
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
            return;
        }
        _renderWorker ??= new ToolpathRenderWorker();
        var request = new ToolpathRenderWorker.Request(program, new Vector3D(_center.X, _center.Y, _center.Z),
            _cameraRight, _cameraUp, _scale, _pan.X, _pan.Y, ActualWidth, ActualHeight, _interactiveRender,
            _programRenderCancellation.Token, _viewRenderCancellation.Token);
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
                _pathCamera = new ToolpathCamera(request.Center, request.Right, request.Up, request.Scale,
                    request.PanX, request.PanY, request.Width, request.Height);
                PublishedRenderVersion = version;
                PublishedViewVersion = viewVersion;
                _renderAwaiting = false;
                ResolvePendingOrbitFocus();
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
        if (_program is not { HasMotion: true } program)
        {
            _fitScale = Math.Min(ActualWidth, ActualHeight) / 180;
            _scale = _fitScale * _zoom;
            _fitNeeded = false;
            return;
        }

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (double x in new[] { program.Min.X, program.Max.X })
        foreach (double y in new[] { program.Min.Y, program.Max.Y })
        foreach (double z in new[] { program.Min.Z, program.Max.Z })
        {
            var point = Rotate(x - _center.X, y - _center.Y, z - _center.Z);
            minX = Math.Min(minX, point.X); maxX = Math.Max(maxX, point.X);
            minY = Math.Min(minY, point.Y); maxY = Math.Max(maxY, point.Y);
        }
        _fitScale = Math.Min(Math.Max(40, ActualWidth - 100) / Math.Max(10, maxX - minX),
            Math.Max(40, ActualHeight - 120) / Math.Max(10, maxY - minY));
        _scale = _fitScale * _zoom;
        _fitNeeded = false;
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
        dc.DrawText(size, new Point(x, y));
    }

    private void DrawEmptyState(DrawingContext dc)
    {
        var title = MeasureText("Your project, in 3D", 21, InkBrush);
        var detail = MeasureText("Import G-code to inspect the toolpath.", 13, MutedBrush);
        var center = new Point(ActualWidth / 2, ActualHeight / 2 - 10);
        var cardWidth = Math.Min(ActualWidth - 24, Math.Max(title.Width, detail.Width) + 44);
        dc.DrawRoundedRectangle(BackgroundBrush, null, new Rect(center.X - cardWidth / 2, center.Y - 26, cardWidth, 88), 10, 10);
        dc.DrawText(title, new Point(center.X - title.Width / 2, center.Y - 16));
        dc.DrawText(detail, new Point(center.X - detail.Width / 2, center.Y + 18));
    }

    private Point Rotate(double x, double y, double z)
    {
        return new Point(x * _cameraRight.X + y * _cameraRight.Y + z * _cameraRight.Z,
            -(x * _cameraUp.X + y * _cameraUp.Y + z * _cameraUp.Z));
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Middle or MouseButton.Right)) return;
        Focus();
        if (e.ChangedButton == MouseButton.Left && BeginViewCubeDrag(e.GetPosition(this)))
        {
            _dragStart = e.GetPosition(this);
            _panning = false;
            CaptureMouse();
            e.Handled = true;
            return;
        }
        if (e.ClickCount == 2 && e.ChangedButton == MouseButton.Left)
        {
            Fit();
            e.Handled = true;
            return;
        }
        _dragStart = e.GetPosition(this);
        _panning = e.ChangedButton != MouseButton.Left
            && !(e.ChangedButton == MouseButton.Middle && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        if (_panning) ResetPointerOrbit();
        else BeginPointerOrbit();
        Cursor = _panning ? Cursors.ScrollAll : Cursors.SizeAll;
        CaptureMouse();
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
        var delta = current - previous;
        _dragStart = current;
        if (_cubeDragging)
        {
            _cubeDragDistance += delta.Length;
            if (_cubeDragDistance <= 4) return;
            _cubeHover = null;
        }
        if (_panning) PanInteractive(delta.X, delta.Y);
        else OrbitPointer(delta.X, delta.Y);
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragStart is null) return;
        if (_cubeDragging && _cubeDragDistance <= 4) ActivateViewCube(e.GetPosition(this));
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragStart = null;
        _cubeDragging = false;
        UpdateViewCubeHover(e.GetPosition(this));
        Cursor = Cursors.Hand;
        EndPointerOrbit();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!IsMouseCaptured) UpdateViewCubeHover(new Point(-1, -1));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Home or Key.F or Key.Left or Key.Right or Key.Up or Key.Down)
            ResetPointerOrbit();
        switch (e.Key)
        {
            case Key.Home: SetView("ISO"); break;
            case Key.F: Fit(); break;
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
        ZoomInteractive(Math.Pow(1.15, e.Delta / 120d), e.GetPosition(this));
        e.Handled = true;
    }

    private void InvalidateGeometry()
    {
        if (!_interactiveRender || !_renderAwaiting || !_renderRequestInteractive)
            _viewRenderCancellation?.Cancel();
        DesiredViewVersion++;
        _geometryDirty = true;
        InvalidateVisual();
    }

    private void MarkInteractiveRender()
    {
        _interactiveRender = true;
        _detailTimer.Stop();
        _detailTimer.Start();
    }

    /// <summary>Keep close inspection controllable without changing discrete cube/keyboard rotations.</summary>
    internal void OrbitPointer(double horizontalPixels, double verticalPixels)
    {
        if (!double.IsFinite(horizontalPixels) || !double.IsFinite(verticalPixels)) return;
        BeginPointerOrbit();
        // Boost close inspection, blending in before the last two wheel steps.
        double closeZoomBoost = 1 + 0.25 * Math.Clamp((_zoom - 12) / 6, 0, 1);
        double radiansPerPixel = 0.0028125 * (_zoom > 1 ? 1.35 : 1) * closeZoomBoost / Math.Sqrt(Math.Max(1, _zoom));
        if (_orbitFocusPending)
        {
            MarkInteractiveRender();
            _pendingOrbitHorizontal = WrapAngle(_pendingOrbitHorizontal + horizontalPixels * radiansPerPixel);
            _pendingOrbitPitch = WrapAngle(_pendingOrbitPitch + verticalPixels * radiansPerPixel);
            return;
        }
        OrbitInteractive(horizontalPixels * radiansPerPixel, verticalPixels * radiansPerPixel);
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
        InvalidateGeometry();
    }

    private static double NiceStep(double value)
    {
        var power = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(value, 0.000001))));
        var fraction = value / power;
        return (fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10) * power;
    }

    private FormattedText MeasureText(string text, double size, Brush brush) => new(text, CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight, TextTypeface, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void DrawText(DrawingContext dc, string text, double size, double x, double y, Brush brush) =>
        dc.DrawText(MeasureText(text, size, brush), new Point(x, y));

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
