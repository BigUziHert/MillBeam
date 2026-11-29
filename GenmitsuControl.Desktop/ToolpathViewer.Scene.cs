using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>The exact orthographic projection used by a published toolpath image.</summary>
internal readonly record struct ToolpathCamera(Vector3D Center, Vector3D Right, Vector3D Up,
    double Scale, double PanX, double PanY, double Width, double Height)
{
    internal Point Project(AxisPosition position)
    {
        var relative = new Vector3D(position.X, position.Y, position.Z) - Center;
        return new Point(Width / 2 + PanX + Vector3D.DotProduct(relative, Right) * Scale,
            Height / 2 + PanY - Vector3D.DotProduct(relative, Up) * Scale);
    }
}

internal readonly record struct ToolpathGridLine(Point Start, Point End, bool IsAxis, int OpacityLevel);

public sealed partial class ToolpathViewer
{
    private ToolpathCamera? _pathCamera;
    private ToolpathCamera _displayedCamera;
    private IReadOnlyList<ToolpathGridLine>? _displayedGridLines;
    private (ToolpathCamera Camera, double Width, double Height, double Floor, bool Inches, double ScaleX, double ScaleY, Point PixelOffset)? _gridCacheKey;
    private DrawingGroup? _gridDrawing;
    private static readonly Brush[] GridBrushes = Enumerable.Range(0, 17).Select(level =>
    {
        var brush = new SolidColorBrush(GridColor(level));
        brush.Freeze();
        return (Brush)brush;
    }).ToArray();
    private GridFamily[] _gridFamilies = [];
    private readonly record struct GridFamily(Vector Normal, double AxisDistance, double Period, int Slots, int Fine, int Coarse, int Blend)
    {
        internal double Phase => Math.IEEERemainder(AxisDistance, Period);
        internal double Step => Period / Slots;
        internal (int First, int Last) Range(double width, double height)
        {
            double min = Math.Min(0, Normal.X * width) + Math.Min(0, Normal.Y * height);
            double max = Math.Max(0, Normal.X * width) + Math.Max(0, Normal.Y * height);
            return ((int)Math.Ceiling((min - Phase) / Step - 1e-9), (int)Math.Floor((max - Phase) / Step + 1e-9));
        }
        internal int Opacity(int slot)
        {
            bool fine = slot % Fine == 0, coarse = slot % Coarse == 0;
            return fine && coarse ? 16 : fine ? 16 - Blend : coarse ? Blend : 0;
        }
    }

    private bool _pointerOrbitActive;
    private bool _orbitFocusPending;
    private ToolpathRenderWorker? _focusWorker;
    private Task _focusTask = Task.CompletedTask;
    private Point _orbitTrackballCenter;
    private Point _orbitDragPosition;
    private double _orbitDragWidth;
    private double _orbitDragHeight;
    private CancellationTokenSource? _orbitFocusCancellation;


    internal AxisPosition OrbitCenter => _center;
    internal bool OrbitFocusPending => _orbitFocusPending;
    internal long CompletedOrbitFocusQueries { get; private set; }
    internal double LastOrbitFocusWorkerMilliseconds { get; private set; } = -1;
    internal double LastOrbitFocusDispatchQueueMilliseconds { get; private set; } = -1;
    internal double LastOrbitFocusTotalMilliseconds { get; private set; } = -1;

    private ToolpathCamera CurrentCamera() => new(new Vector3D(_center.X, _center.Y, _center.Z),
        _cameraRight, _cameraUp, _scale, _pan.X, _pan.Y, ActualWidth, ActualHeight);

    internal ToolpathCamera GetDisplayedCamera() => _displayedCamera;
    internal ToolpathCamera? GetPublishedPathCamera() => _pathCamera;
    internal Point ProjectDisplayedPoint(AxisPosition position) => _displayedCamera.Project(position);
    internal IReadOnlyList<ToolpathGridLine> GetDisplayedGridLines()
    {
        if (_displayedGridLines is not null) return _displayedGridLines;
        var lines = new List<ToolpathGridLine>();
        if (_gridCacheKey is { } key)
        {
            foreach (var family in _gridFamilies)
            {
                var n = family.Normal;
                var (first, last) = family.Range(key.Width, key.Height);
                for (int i = first; i <= last; ++i)
                {
                    int opacity = family.Opacity(i);
                    if (opacity == 0) continue;
                    double distance = family.Phase + i * family.Step;
                    bool axis = Math.Abs(distance - family.AxisDistance) < 1e-6;
                    if (ClipGridLine((Point)(n * distance), new Vector(-n.Y, n.X), key.Width, key.Height, out var start, out var end))
                        lines.Add(new(start, end, axis, opacity));
                }
            }
        }
        return _displayedGridLines = lines;
    }

    internal void PanInteractive(double horizontalPixels, double verticalPixels)
    {
        MarkInteractiveRender();
        _pan += new Vector(horizontalPixels, verticalPixels);
        InvalidateGeometry();
    }

    internal void ZoomInteractive(double factor, Point? anchor = null, bool wheel = false)
    {
        if (!double.IsFinite(factor) || factor <= 0) return;
        var cursor = anchor ?? new Point(ActualWidth / 2, ActualHeight / 2);
        if (!double.IsFinite(cursor.X) || !double.IsFinite(cursor.Y) || ActualWidth < 1 || ActualHeight < 1) return;
        double zoom = _zoom * factor;
        if (!AllowedZoom(zoom) || zoom == _zoom) return;
        UpdateScale();
        double oldScale = _scale;
        bool holdingPivot = _pointerOrbitActive || _orbitFocusPending;
        if (!holdingPivot) RecenterOnViewport();
        MarkInteractiveRender(wheel);
        _zoom = zoom;
        UpdateScale();
        var viewportCenter = new Point(ActualWidth / 2, ActualHeight / 2);
        var anchorOffset = cursor - viewportCenter;
        if (holdingPivot)
        {
            // Keep the same world pivot and zoom around the cursor by translating
            // its screen projection. The depth query, if any, still refers to the grab.
            _pan = anchorOffset + (_pan - anchorOffset) * (_scale / oldScale);
            if (!_cubeDragging) _orbitTrackballCenter = viewportCenter + _pan;
        }
        else
        {
            var offset = (_cameraRight * anchorOffset.X - _cameraUp * anchorOffset.Y) * (1 / oldScale - 1 / _scale);
            _center = new AxisPosition(_center.X + offset.X, _center.Y + offset.Y, _center.Z + offset.Z);
        }
        InvalidateGeometry();
    }

    // Practical bounds relative to the job fit; an overshooting event leaves its anchor intact.
    private static bool AllowedZoom(double zoom) => zoom is >= .000005 and <= 10000;

    private void RecenterOnViewport()
    {
        if (_pan.LengthSquared == 0) return;
        // Convert the screen translation into a world-space focus at the existing
        // focus depth. The projection does not change, but the area just panned
        // into the viewport center becomes the next orbit/zoom pivot.
        UpdateScale();
        var offset = (-_cameraRight * _pan.X + _cameraUp * _pan.Y) / _scale;
        _center = new AxisPosition(_center.X + offset.X, _center.Y + offset.Y, _center.Z + offset.Z);
        _pan = default;
    }

    internal void BeginPointerOrbit(Point? start = null)
    {
        if (_pointerOrbitActive) return;
        _pointerOrbitActive = true;
        _orbitDragWidth = ActualWidth;
        _orbitDragHeight = ActualHeight;
        var viewportCenter = new Point(ActualWidth / 2, ActualHeight / 2);
        _orbitDragPosition = start ?? viewportCenter;
        _orbitTrackballCenter = _cubeDragging ? ProjectCube(default) : viewportCenter;
        if (_orbitFocusPending)
        {
            if (!_cubeDragging) _orbitTrackballCenter = viewportCenter + _pan;
            return;
        }
        RecenterOnViewport();
        UpdateScale();
        if (_program is not { HasMotion: true } program) return;
        var camera = CurrentCamera();
        var midpoint = ModelMidpoint(program);
        var projected = camera.Project(midpoint);
        var span = new Vector3D(program.Max.X - program.Min.X, program.Max.Y - program.Min.Y, program.Max.Z - program.Min.Z);
        double Extent(Vector3D axis) => _scale * (Math.Abs(axis.X) * span.X + Math.Abs(axis.Y) * span.Y + Math.Abs(axis.Z) * span.Z);
        double width = Extent(camera.Right), height = Extent(camera.Up);
        var bounds = new Rect(projected.X - width / 2, projected.Y - height / 2, width, height);
        // Approximate the fitted-view pivot switch measured in Fusion. A completely
        // offscreen job still rotates around the model rather than empty viewport space.
        if (!bounds.IntersectsWith(new Rect(RenderSize)) ||
            (bounds.Left >= -.18 * width && bounds.Right <= ActualWidth + .18 * width
            && bounds.Top >= -.18 * height && bounds.Bottom <= ActualHeight + .18 * height))
        {
            UseModelOrbitCenter(midpoint, projected);
            return;
        }
        if (!TryResolveOrbitFocus()) RequestOrbitFocus();
    }

    private void UseModelOrbitCenter(AxisPosition midpoint, Point projected)
    {
        _center = midpoint;
        _pan = projected - new Point(ActualWidth / 2, ActualHeight / 2);
        if (!_cubeDragging) _orbitTrackballCenter = projected;
    }

    private static AxisPosition ModelMidpoint(GCodeProgram program) => new((program.Min.X + program.Max.X) / 2,
        (program.Min.Y + program.Max.Y) / 2, (program.Min.Z + program.Max.Z) / 2);

    internal void EndPointerOrbit()
    {
        _pointerOrbitActive = false;
        EndInteractiveRender();
    }

    private void ResetPointerOrbit()
    {
        _orbitFocusCancellation?.Cancel();
        _orbitFocusCancellation?.Dispose();
        _orbitFocusCancellation = null;
        _pointerOrbitActive = false;
        _orbitFocusPending = false;
    }

    private bool TryResolveOrbitFocus()
    {
        if (UsesGpuRendering) return false;
        if (_pathCamera is not { } published || _pathFrame is not { } frame) return false;
        UpdateScale();
        var current = CurrentCamera();
        // A frame stores the nearest cut only. If there was no centre hit,
        // the gesture worker also checks whether any cuts are on screen.
        if (!SameProjection(current, published) || !frame.CenterFocus.HasValue) return false;
        ApplyOrbitFocus(frame.CenterFocus, current);
        return true;
    }

    private static bool SameProjection(ToolpathCamera current, ToolpathCamera published)
    {
        // Compare projections, not center/pan fields: folding pan into the center
        // and moving the center along its depth ray both preserve the image.
        var anchor = new AxisPosition(published.Center.X, published.Center.Y, published.Center.Z);
        if ((current.Right - published.Right).Length > 1e-10 || (current.Up - published.Up).Length > 1e-10
            || Math.Abs(current.Scale - published.Scale) > 1e-10
            || current.Width != published.Width || current.Height != published.Height
            || (current.Project(anchor) - published.Project(anchor)).Length > 1e-6) return false;
        return true;
    }

    private void ApplyOrbitFocus(Vector3D? position, ToolpathCamera source)
    {
        if (position is { } focus)
        {
            var direction = Vector3D.CrossProduct(source.Right, source.Up);
            var offset = direction * Vector3D.DotProduct(focus - source.Center, direction);
            _center = new AxisPosition(_center.X + offset.X, _center.Y + offset.Y, _center.Z + offset.Z);
        }
        // Empty space deliberately keeps the existing depth. Neither case changes
        // projection, and later drag frames must not choose a different pivot.
    }

    private void RequestOrbitFocus()
    {
        var camera = CurrentCamera();
        _orbitFocusPending = true;
        var cancellation = new CancellationTokenSource();
        _orbitFocusCancellation = cancellation;
        // Rendering and picking have independent queues so neither can cancel the
        // other's pending work. GPU-prepared geometry already includes the pick index.
        _focusWorker ??= new ToolpathRenderWorker();
        if (_gpuRenderer is { } renderer) _focusWorker.SetPreparedFocusIndex(renderer.FocusIndex);
        else if (_nativePresenter?.FocusIndex is { } nativeIndex) _focusWorker.SetPreparedFocusIndex(nativeIndex);
        var request = new ToolpathRenderWorker.Request(_program!, camera.Center, camera.Right, camera.Up,
            camera.Scale, camera.PanX, camera.PanY, camera.Width, camera.Height, _interactiveRender,
            _programRenderCancellation.Token, cancellation.Token);
        _renderError = null;
        // Capture renderer eligibility on the UI thread. Only the measured GPU
        // cut-only route changes priority; CPU travel and precision fallbacks keep
        // their existing dispatch behavior.
        var completionPriority = GetOrbitFocusCompletionPriority(camera);
        _focusTask = ResolveOrbitFocusAsync(_focusWorker, request, camera, cancellation, completionPriority);
    }

    private DispatcherPriority GetOrbitFocusCompletionPriority(ToolpathCamera camera) =>
        !UseLegacyInteractionScheduling && !ForceCpuRendering && !_gpuUnavailable
        && _gpuRenderer is { Rapids.Length: 0 } renderer
        && renderer.ProjectionError(camera) is >= 0 and <= 0.05
            ? DispatcherPriority.Input : DispatcherPriority.Background;

    private async Task ResolveOrbitFocusAsync(ToolpathRenderWorker worker, ToolpathRenderWorker.Request request,
        ToolpathCamera camera, CancellationTokenSource cancellation, DispatcherPriority completionPriority)
    {
        bool IsCurrent() => !_renderSuspended && _orbitFocusPending
            && ReferenceEquals(cancellation, _orbitFocusCancellation)
            && !request.Cancellation.IsCancellationRequested && !request.ProgramCancellation.IsCancellationRequested
            && ReferenceEquals(request.Program, _program);
        try
        {
            long focusStarted = Stopwatch.GetTimestamp();
            var focus = await worker.FocusAsync(request).ConfigureAwait(false);
            long focusCompleted = Stopwatch.GetTimestamp();
            double workerMilliseconds = Stopwatch.GetElapsedTime(focusStarted, focusCompleted).TotalMilliseconds;
            await Dispatcher.InvokeAsync(() =>
            {
                long focusDispatched = Stopwatch.GetTimestamp();
                if (!IsCurrent()) return;
                // Report only a query accepted for the current camera. Worker timing includes
                // enqueue, index/query work and its continuation; dispatch timing isolates the
                // subsequent UI queue wait. Neither includes GPU rendering or presentation.
                LastOrbitFocusWorkerMilliseconds = workerMilliseconds;
                LastOrbitFocusDispatchQueueMilliseconds = Stopwatch.GetElapsedTime(focusCompleted, focusDispatched).TotalMilliseconds;
                LastOrbitFocusTotalMilliseconds = Stopwatch.GetElapsedTime(focusStarted, focusDispatched).TotalMilliseconds;
                CompletedOrbitFocusQueries++;
                if (focus.NoVisibleCuts)
                {
                    var midpoint = ModelMidpoint(request.Program);
                    // Preserve the live image if rotation began while picking.
                    UseModelOrbitCenter(midpoint, CurrentCamera().Project(midpoint));
                }
                else ApplyOrbitFocus(focus.Position, camera);
                _orbitFocusPending = false;
                _orbitFocusCancellation = null;
                cancellation.Dispose();
                InvalidateGeometry();
            }, completionPriority);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (Dispatcher.HasShutdownStarted) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrent()) return;
                // A failed pick can keep its initial depth while rendering continues.
                Trace.WriteLine("Preview focus failed: " + error.Message);
                _orbitFocusPending = false;
                _orbitFocusCancellation = null;
                cancellation.Dispose();
                InvalidateVisual();
            }, DispatcherPriority.Background);
        }
    }

    private void DrawGrid(DrawingContext dc, ToolpathCamera camera)
    {
        double floor = _program is { HasMotion: true } program ? Math.Min(0, program.Min.Z) : 0;
        var dpi = GetViewerDeviceScale(out var origin);
        var key = (camera, ActualWidth, ActualHeight, floor, DisplayInches, dpi.DpiScaleX, dpi.DpiScaleY,
            new Point(origin.X - Math.Floor(origin.X), origin.Y - Math.Floor(origin.Y)));
        if (_gridCacheKey == key)
        {
            dc.DrawDrawing(_gridDrawing);
            return;
        }
        _gridFamilies = ProjectGrid(camera, ActualWidth, ActualHeight, floor, DisplayInches);
        _displayedGridLines = null;
        var drawing = new DrawingGroup();
        var bounds = new Rect(RenderSize);
        double thickness = 1 / Math.Min(dpi.DpiScaleX, dpi.DpiScaleY);
        using (var context = drawing.Open())
        {
            foreach (var family in _gridFamilies)
            {
                bool vertical = Math.Abs(family.Normal.Y) < 1e-12;
                bool horizontal = Math.Abs(family.Normal.X) < 1e-12;
                if (!vertical && !horizontal)
                {
                    context.DrawRectangle(GridBrush(family, thickness), null, bounds);
                    continue;
                }
                // A periodic gradient can soften cardinal lines when their
                // fractional spacing changes. Device-aligned rectangles keep
                // the original single-pixel strokes in top and side views.
                var (first, last) = family.Range(bounds.Width, bounds.Height);
                double deviceScale = vertical ? dpi.DpiScaleX : dpi.DpiScaleY;
                double offset = vertical ? origin.X : origin.Y;
                double sign = vertical ? family.Normal.X : family.Normal.Y;
                for (int i = first; i <= last; i++)
                {
                    int opacity = family.Opacity(i);
                    double distance = family.Phase + i * family.Step;
                    if (opacity == 0 || Math.Abs(distance - family.AxisDistance) < 1e-6) continue;
                    double center = (Math.Floor(sign * distance * deviceScale + offset) + .5 - offset) / deviceScale;
                    var rectangle = vertical ? new Rect(center - thickness / 2, 0, thickness, bounds.Height)
                        : new Rect(0, center - thickness / 2, bounds.Width, thickness);
                    context.DrawRectangle(GridBrushes[opacity], null, rectangle);
                }
            }
            foreach (var family in _gridFamilies)
            {
                var n = family.Normal;
                if (!ClipGridLine((Point)(n * family.AxisDistance), new Vector(-n.Y, n.X), bounds.Width, bounds.Height,
                    out var start, out var end)) continue;
                if (Math.Abs(start.X - end.X) < 1e-8)
                    start.X = end.X = (Math.Floor(start.X * dpi.DpiScaleX + origin.X) + .5 - origin.X) / dpi.DpiScaleX;
                if (Math.Abs(start.Y - end.Y) < 1e-8)
                    start.Y = end.Y = (Math.Floor(start.Y * dpi.DpiScaleY + origin.Y) + .5 - origin.Y) / dpi.DpiScaleY;
                context.DrawLine(Pen("#9AB9CE", thickness), start, end);
            }
        }
        drawing.Freeze();
        _gridDrawing = drawing;
        _gridCacheKey = key;
        dc.DrawDrawing(drawing);
    }

    // Each repeating gradient contains a full common period of both world-space
    // spacings. Changing the camera updates two fills, independent of line count.
    private static LinearGradientBrush GridBrush(GridFamily family, double thickness)
    {
        var n = family.Normal;
        var start = (Point)(n * family.Phase);
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute, SpreadMethod = GradientSpreadMethod.Repeat,
            StartPoint = start, EndPoint = start + n * family.Period
        };
        double radius = thickness / family.Period;
        for (int i = 0; i <= family.Slots; i++)
        {
            int opacity = family.Opacity(i);
            if (opacity == 0) continue;
            double offset = (double)i / family.Slots;
            if (i > 0) brush.GradientStops.Add(new(GridColor(0), offset - radius));
            brush.GradientStops.Add(new(GridColor(opacity), offset));
            if (i < family.Slots) brush.GradientStops.Add(new(GridColor(0), offset + radius));
        }
        brush.Freeze();
        return brush;
    }

    private static Color GridColor(int level) => Color.FromArgb((byte)(255 * level / 16), 191, 210, 224);

    private static GridFamily[] ProjectGrid(ToolpathCamera camera, double width, double height, double floor, bool inches)
    {
        if (width <= 0 || height <= 0 || camera.Scale <= 0) return [];
        var direction = Vector3D.CrossProduct(camera.Right, camera.Up);
        Vector3D u = new(1, 0, 0), v = new(0, 1, 0);
        var origin = new AxisPosition(0, 0, floor);
        if (Math.Abs(direction.Z) < .15)
        {
            origin = new AxisPosition(0, 0, 0);
            v = new Vector3D(0, 0, 1);
            if (Math.Abs(direction.X) > Math.Abs(direction.Y)) u = new Vector3D(0, 1, 0);
        }
        var anchor = (Vector)camera.Project(origin);
        Vector ScreenVector(Vector3D vector) => new(Vector3D.DotProduct(vector, camera.Right) * camera.Scale,
            -Vector3D.DotProduct(vector, camera.Up) * camera.Scale);
        var a = ScreenVector(u);
        var b = ScreenVector(v);
        double determinant = Math.Abs(Vector.CrossProduct(a, b));
        if (!double.IsFinite(determinant) || determinant < 1e-24) return [];
        double units = inches ? 25.4 : 1;
        double spacing = Math.Max(40, Math.Sqrt(width * width + height * height) / 85);
        return [MakeFamily(a), MakeFamily(b)];

        GridFamily MakeFamily(Vector along)
        {
            var normal = new Vector(-along.Y, along.X) / along.Length;
            double separation = determinant / along.Length;
            double ideal = spacing / separation;
            double decade = units * Math.Pow(10, Math.Floor(Math.Log10(ideal / units)));
            double fraction = ideal / decade;
            int fine = fraction < 2 ? 1 : fraction < 5 ? 2 : 5;
            int coarse = fraction < 2 ? 2 : fraction < 5 ? 5 : 10;
            int common = fraction < 2 ? 2 : 10;
            int blend = Math.Clamp((int)Math.Round(16 * Math.Log(fraction / fine) / Math.Log((double)coarse / fine)), 0, 16);
            return new(normal, Vector.Multiply(anchor, normal), common * decade * separation, common, fine, coarse, blend);
        }
    }

    private static bool ClipGridLine(Point origin, Vector direction, double width, double height,
        out Point start, out Point end)
    {
        start = end = default;
        double first = double.NegativeInfinity, last = double.PositiveInfinity;
        bool Slab(double position, double delta, double maximum)
        {
            if (Math.Abs(delta) < 1e-20) return position >= -1e-7 && position <= maximum + 1e-7;
            double a = -position / delta, b = (maximum - position) / delta;
            if (a > b) (a, b) = (b, a);
            first = Math.Max(first, a); last = Math.Min(last, b);
            return first <= last;
        }
        if (!Slab(origin.X, direction.X, width) || !Slab(origin.Y, direction.Y, height)
            || !double.IsFinite(first) || !double.IsFinite(last)) return false;
        var p = origin + direction * first;
        var q = origin + direction * last;
        start = new Point(Math.Clamp(p.X, 0, width), Math.Clamp(p.Y, 0, height));
        end = new Point(Math.Clamp(q.X, 0, width), Math.Clamp(q.Y, 0, height));
        return (end - start).LengthSquared > 1e-10;
    }
}
