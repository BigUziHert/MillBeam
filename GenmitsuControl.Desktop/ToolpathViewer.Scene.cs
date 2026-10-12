using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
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

internal readonly record struct ToolpathGridLine(Point Start, Point End, bool IsAxis);

public sealed partial class ToolpathViewer
{
    private ToolpathCamera? _pathCamera;
    private ToolpathCamera _displayedCamera;
    private IReadOnlyList<ToolpathGridLine> _displayedGridLines = Array.Empty<ToolpathGridLine>();
    private (ToolpathCamera Camera, double Width, double Height, double Floor, bool Inches)? _gridCacheKey;
    private bool _pointerOrbitActive;
    private bool _orbitFocusPending;
    private double _pendingOrbitHorizontal;
    private double _pendingOrbitPitch;

    internal AxisPosition OrbitCenter => _center;
    internal bool OrbitFocusPending => _orbitFocusPending;

    private ToolpathCamera CurrentCamera() => new(new Vector3D(_center.X, _center.Y, _center.Z),
        _cameraRight, _cameraUp, _scale, _pan.X, _pan.Y, ActualWidth, ActualHeight);

    internal ToolpathCamera GetDisplayedCamera() => _displayedCamera;
    internal ToolpathCamera? GetPublishedPathCamera() => _pathCamera;
    internal Point ProjectDisplayedPoint(AxisPosition position) => _displayedCamera.Project(position);
    internal IReadOnlyList<ToolpathGridLine> GetDisplayedGridLines() => _displayedGridLines;

    internal void PanInteractive(double horizontalPixels, double verticalPixels)
    {
        MarkInteractiveRender();
        _pan += new Vector(horizontalPixels, verticalPixels);
        InvalidateGeometry();
    }

    internal void ZoomInteractive(double factor, Point? anchor = null)
    {
        if (!double.IsFinite(factor) || factor <= 0) return;
        var cursor = anchor ?? new Point(ActualWidth / 2, ActualHeight / 2);
        if (!double.IsFinite(cursor.X) || !double.IsFinite(cursor.Y) || ActualWidth < 1 || ActualHeight < 1) return;
        RecenterOnViewport();
        // Resolve the desired scale for every wheel event, even when the last
        // event's image is still rendering. Use the clamped change at zoom limits.
        UpdateScale();
        double oldScale = _scale;
        double zoom = Math.Clamp(_zoom * factor, 0.12, 25);
        if (zoom == _zoom) return;
        MarkInteractiveRender();
        _zoom = zoom;
        UpdateScale();
        // Translate within the camera plane so the entire viewing ray beneath
        // the cursor keeps its screen position, at any depth or orientation.
        var offset = (_cameraRight * (cursor.X - ActualWidth / 2)
            - _cameraUp * (cursor.Y - ActualHeight / 2)) * (1 / oldScale - 1 / _scale);
        _center = new AxisPosition(_center.X + offset.X, _center.Y + offset.Y, _center.Z + offset.Z);
        InvalidateGeometry();
    }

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

    internal void BeginPointerOrbit()
    {
        if (_pointerOrbitActive) return;
        _pointerOrbitActive = true;
        if (_orbitFocusPending) return;
        RecenterOnViewport();
        UpdateScale();
        if (_program is not { HasMotion: true } || TryResolveOrbitFocus()) return;

        // A pan/zoom may still be rendering. Pick from that desired view before
        // rotating it, rather than using the old frame's unrelated center depth.
        // Input remains responsive; only camera deltas wait for this one frame.
        _orbitFocusPending = true;
        _pendingOrbitHorizontal = 0;
        _pendingOrbitPitch = _orbitPitch;
        InvalidateGeometry();
    }

    internal void EndPointerOrbit()
    {
        _pointerOrbitActive = false;
        EndInteractiveRender();
    }

    private void ResetPointerOrbit()
    {
        _pointerOrbitActive = false;
        _orbitFocusPending = false;
        _pendingOrbitHorizontal = 0;
    }

    private bool TryResolveOrbitFocus()
    {
        if (_pathCamera is not { } published || _pathFrame is not { } frame) return false;
        UpdateScale();
        var current = CurrentCamera();
        // Compare projections, not center/pan fields: folding pan into the center
        // and moving the center along its depth ray both preserve the image.
        var anchor = new AxisPosition(published.Center.X, published.Center.Y, published.Center.Z);
        if ((current.Right - published.Right).Length > 1e-10 || (current.Up - published.Up).Length > 1e-10
            || Math.Abs(current.Scale - published.Scale) > 1e-10
            || current.Width != published.Width || current.Height != published.Height
            || (current.Project(anchor) - published.Project(anchor)).Length > 1e-6) return false;
        if (frame.CenterFocus is { } focus)
        {
            var offset = _cameraDirection * Vector3D.DotProduct(focus - current.Center, _cameraDirection);
            _center = new AxisPosition(_center.X + offset.X, _center.Y + offset.Y, _center.Z + offset.Z);
        }
        // Empty space deliberately keeps the existing depth. Neither case changes
        // projection, and later drag frames must not choose a different pivot.
        return true;
    }

    private void ResolvePendingOrbitFocus()
    {
        if (!_orbitFocusPending || !TryResolveOrbitFocus()) return;
        double horizontal = _pendingOrbitHorizontal, vertical = _pendingOrbitPitch - _orbitPitch;
        _orbitFocusPending = false;
        _pendingOrbitHorizontal = 0;
        if (horizontal != 0 || vertical != 0) OrbitCamera(horizontal, vertical);
    }

    private void DrawGrid(DrawingContext dc, ToolpathCamera camera)
    {
        double floor = _program is { HasMotion: true } program ? Math.Min(0, program.Min.Z) : 0;
        var key = (camera, ActualWidth, ActualHeight, floor, DisplayInches);
        if (_gridCacheKey != key)
        {
            _displayedGridLines = BuildGrid(camera, ActualWidth, ActualHeight, floor, DisplayInches);
            _gridCacheKey = key;
        }
        foreach (var line in _displayedGridLines)
            dc.DrawLine(line.IsAxis ? ZeroGridPen : GridPen, line.Start, line.End);
    }

    /// <summary>
    /// Clip infinite, world-anchored grid lines to the viewport. Spacing adapts to
    /// projected density, so large pans, zooms and shallow views remain bounded.
    /// Front/side views use a vertical coordinate plane when XY becomes edge-on.
    /// </summary>
    private static IReadOnlyList<ToolpathGridLine> BuildGrid(ToolpathCamera camera,
        double width, double height, double floor, bool inches)
    {
        var lines = new List<ToolpathGridLine>();
        if (width <= 0 || height <= 0 || camera.Scale <= 0) return lines;
        var direction = Vector3D.CrossProduct(camera.Right, camera.Up);
        Vector3D u = new(1, 0, 0), v = new(0, 1, 0);
        var origin = new AxisPosition(0, 0, floor);
        if (Math.Abs(direction.Z) < 0.15)
        {
            origin = new AxisPosition(0, 0, 0);
            v = new Vector3D(0, 0, 1);
            if (Math.Abs(direction.X) > Math.Abs(direction.Y)) u = new Vector3D(0, 1, 0);
        }

        var anchor = camera.Project(origin);
        Vector ScreenVector(Vector3D vector) => new(Vector3D.DotProduct(vector, camera.Right) * camera.Scale,
            -Vector3D.DotProduct(vector, camera.Up) * camera.Scale);
        var a = ScreenVector(u);
        var b = ScreenVector(v);
        double determinant = Vector.CrossProduct(a, b);
        if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-24) return lines;
        var corners = new[] { new Point(0, 0), new Point(width, 0), new Point(width, height), new Point(0, height) };
        double minU = double.PositiveInfinity, maxU = double.NegativeInfinity;
        double minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
        foreach (var corner in corners)
        {
            var delta = corner - anchor;
            double x = Vector.CrossProduct(delta, b) / determinant;
            double y = Vector.CrossProduct(a, delta) / determinant;
            minU = Math.Min(minU, x); maxU = Math.Max(maxU, x);
            minV = Math.Min(minV, y); maxV = Math.Max(maxV, y);
        }
        double units = inches ? 25.4 : 1;
        double stepU = NiceStep(40 * b.Length / Math.Abs(determinant) / units) * units;
        double stepV = NiceStep(40 * a.Length / Math.Abs(determinant) / units) * units;
        AddFamily(minU, maxU, stepU, a, b);
        AddFamily(minV, maxV, stepV, b, a);
        return lines;

        void AddFamily(double min, double max, double step, Vector offset, Vector along)
        {
            double first = Math.Ceiling(min / step - 1e-10);
            double last = Math.Floor(max / step + 1e-10);
            // The projected spacing normally gives fewer than 100 lines; cap work
            // defensively even if a future camera or enormous window is unusual.
            for (int i = 0; i < 256 && first + i <= last; i++)
            {
                double coordinate = (first + i) * step;
                if (ClipGridLine(anchor + offset * coordinate, along, width, height, out var start, out var end))
                    lines.Add(new ToolpathGridLine(start, end, Math.Abs(coordinate) < step * 0.01));
            }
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
