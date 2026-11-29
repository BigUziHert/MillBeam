using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    private static readonly Pen CubeEdgePen = Pen("#91A7B8", 0.8);
    private static readonly Brush CubeHoverBrush = Brush("#8DCCE9");
    private static readonly Brush CubeTopBrush = Brush("#FFFFFF");
    private static readonly Brush CubeFrontBrush = Brush("#E8EDF2");
    private static readonly Brush CubeSideBrush = Brush("#CED8E2");
    private static readonly Brush CubeActiveIconBrush = Brush("#008CAD");
    private static readonly IReadOnlyList<CubeSurface> CubeFaces = CreateCubeFaces();

    private Vector3D _cameraDirection = Unit(new Vector3D(1, -1, 1));
    private Vector3D _cameraRight = Unit(new Vector3D(1, 1, 0));
    private Vector3D _cameraUp = Unit(new Vector3D(-1, 1, 2));
    private OrbitOrientation _orbitOrientation = new(Unit(new Vector3D(1, -1, 1)),
        Unit(new Vector3D(1, 1, 0)), Unit(new Vector3D(-1, 1, 2)));

    private readonly record struct OrbitOrientation(Vector3D Direction, Vector3D Right, Vector3D Up);
    private string? _cubeHover;
    private bool _cubeAreaHovered;
    private bool _cubeDragging;
    private List<CubeTarget>? _cubeTargets;
    private (CubePose Pose, bool Hovered) _cubeTargetsKey;
    private DrawingGroup? _cubeDrawing;
    private CubeDrawingKey? _cubeDrawingKey;
    private readonly record struct CubeDrawingKey(Vector3D Direction, Vector3D Right, Vector3D Up, Rect Bounds,
        string? Hover, bool AreaHovered, bool Dragging, double PixelsPerDip, CultureInfo Culture);

    internal Vector3D CameraDirection => _cameraDirection;
    internal Vector3D CameraRight => _cameraRight;
    internal Vector3D CameraUp => _cameraUp;
    internal double ViewCubeOpacity => _cubeAreaHovered || _cubeDragging ? 1 : 0.45;
    internal sealed record ViewCubeTarget(string Name, string Kind, Point Center);

    private sealed record CubeSurface(string Name, string Kind, Vector3D Normal, Vector3D[] Vertices);
    private sealed record CubeTarget(string Name, string Kind, Point Center, Geometry Geometry, Vector3D Direction);

    private static Rect CubeBoundsFor(double width) => new(Math.Max(4, width - 164), 8, 156, 154);
    private static OrbitOrientation OrientationOf(ToolpathCamera camera) =>
        new(Vector3D.CrossProduct(camera.Right, camera.Up), camera.Right, camera.Up);
    private readonly record struct CubePose(OrbitOrientation Orientation, Rect Bounds, double ScaleX, double ScaleY)
    {
        internal bool HeadOn => Math.Max(Math.Abs(Orientation.Direction.X),
            Math.Max(Math.Abs(Orientation.Direction.Y), Math.Abs(Orientation.Direction.Z))) > 1 - 1e-8;
        internal Point Rotate(Vector3D v) => new(Vector3D.DotProduct(v, Orientation.Right) * ScaleX,
            -Vector3D.DotProduct(v, Orientation.Up) * ScaleY);
        internal Point Project(Vector3D v)
        {
            var offset = Rotate(v);
            return new Point(Bounds.X + 76 * ScaleX + 32 * offset.X, Bounds.Y + 87 * ScaleY + 32 * offset.Y);
        }
    }
    private CubePose ReadCubePose(out bool controls)
    {
        controls = _cubeAreaHovered;
        if (_nativeDisplayed && _nativePresenter?.PresentedCubeFrame is { } frame)
        {
            // The swap chain may be stretched for an HWND resize before its next frame.
            var camera = frame.Camera;
            double sx = ActualWidth / camera.Width, sy = ActualHeight / camera.Height;
            var rect = CubeBoundsFor(camera.Width);
            rect.Scale(sx, sy);
            controls = frame.Cube.AreaHovered;
            return new(OrientationOf(camera), rect, sx, sy);
        }
        var orientation = _pathCamera.HasValue && _displayedCamera.Scale > 0 ? OrientationOf(_displayedCamera) : _orbitOrientation;
        return new(orientation, CubeBoundsFor(ActualWidth), 1, 1);
    }
    private Rect CubeBounds => ReadCubePose(out _).Bounds;
    private Point ProjectCube(Vector3D v) => ReadCubePose(out _).Project(v);

    /// <summary>Visible hit regions, used by the same geometry hit-test as pointer input.</summary>
    internal IReadOnlyList<ViewCubeTarget> GetViewCubeTargets() => BuildCubeTargets(ReadCubePose(out var controls), controls)
        .Select(target => new ViewCubeTarget(target.Name, target.Kind, target.Center)).ToArray();

    internal bool ActivateViewCube(Point point)
    {
        var pose = ReadCubePose(out var controls);
        var target = HitCube(point, pose, controls);
        if (target is null) return false;
        ResetPointerOrbit();
        if (target.Kind == "Control")
        {
            // A control acts on the pose on which its visible hit target was drawn.
            _orbitOrientation = pose.Orientation;
            ApplyOrbitOrientation();
        }
        switch (target.Name)
        {
            case "HOME": SetView("ISO"); break;
            case "ROTATE-LEFT": RollCamera(-Math.PI / 2); break;
            case "ROTATE-RIGHT": RollCamera(Math.PI / 2); break;
            case "VIEW-LEFT": SelectAdjacentView(_cameraUp, -Math.PI / 2); break;
            case "VIEW-RIGHT": SelectAdjacentView(_cameraUp, Math.PI / 2); break;
            case "VIEW-UP": SelectAdjacentView(_cameraRight, -Math.PI / 2); break;
            case "VIEW-DOWN": SelectAdjacentView(_cameraRight, Math.PI / 2); break;
            default: SetCameraDirection(target.Direction); Fit(); break;
        }
        _cubeHover = null;
        InvalidateGeometry();
        return true;
    }

    private bool BeginViewCubeDrag(Point point)
    {
        var pose = ReadCubePose(out var controls);
        UpdateViewCubeHover(point, pose);
        if (HitCube(point, pose, controls) is null) return false;
        _cubeDragging = true;
        return true;
    }

    internal void UpdateViewCubeHover(Point point) => UpdateViewCubeHover(point, ReadCubePose(out _));

    private void UpdateViewCubeHover(Point point, CubePose pose, double? previousOpacity = null)
    {
        // Keep the controls visible while crossing the transparent gaps between
        // the cube and its arrows; blank space still uses normal viewport input.
        var areaHovered = pose.Bounds.Contains(point);
        var wasHovered = _cubeAreaHovered;
        _cubeAreaHovered = areaHovered;
        var hover = HitCube(point, pose, areaHovered)?.Name;
        if (_cubeHover == hover && wasHovered == areaHovered &&
            (!previousOpacity.HasValue || previousOpacity.Value == ViewCubeOpacity)) return;
        _cubeHover = hover;
        ToolTip = hover switch
        {
            "HOME" => "Home · Isometric view and fit project (Home)",
            "ROTATE-LEFT" => "Rotate view 90° counterclockwise",
            "ROTATE-RIGHT" => "Rotate view 90° clockwise",
            "VIEW-LEFT" => "View from the left",
            "VIEW-RIGHT" => "View from the right",
            "VIEW-UP" => "View from above",
            "VIEW-DOWN" => "View from below",
            null => ViewportHelp,
            _ => $"{hover.Replace('-', ' ')} view · Click to align, drag to orbit"
        };
        // Hover can change while the first frame is still uploading.
        if (_nativeActive && _nativePublication?.NativeCube != false) InvalidateGeometry();
        else InvalidateVisual();
    }

    private CubeTarget? HitCube(Point point, CubePose pose, bool controls) => pose.Bounds.Contains(point)
        ? BuildCubeTargets(pose, controls).LastOrDefault(target => target.Geometry.FillContains(point)) : null;

    private static Vector3D ViewDirection(string view)
    {
        var direction = new Vector3D();
        foreach (var part in view.ToUpperInvariant().Split('-'))
        {
            direction += part switch
            {
                "TOP" => new Vector3D(0, 0, 1),
                "BOTTOM" => new Vector3D(0, 0, -1),
                "FRONT" => new Vector3D(0, -1, 0),
                "BACK" => new Vector3D(0, 1, 0),
                "RIGHT" => new Vector3D(1, 0, 0),
                "LEFT" => new Vector3D(-1, 0, 0),
                _ => new Vector3D()
            };
        }
        return direction.LengthSquared > 0 ? direction : new Vector3D(1, -1, 1);
    }

    private void SetCameraDirection(Vector3D direction)
    {
        direction = Unit(direction);
        double heading = direction.X * direction.X + direction.Y * direction.Y > 1e-20
            ? Math.Atan2(direction.X, -direction.Y) : 0;
        var right = new Vector3D(Math.Cos(heading), Math.Sin(heading), 0);
        _orbitOrientation = new(direction, right, Unit(Vector3D.CrossProduct(direction, right)));
        ApplyOrbitOrientation();
    }

    private void OrbitCamera(double horizontal, double vertical)
    {
        if (!double.IsFinite(horizontal) || !double.IsFinite(vertical)) return;
        RecenterOnViewport();
        _orbitOrientation = AdvanceOrbit(_orbitOrientation, horizontal, vertical);
        ApplyOrbitOrientation();
    }

    private static OrbitOrientation AdvanceOrbit(OrbitOrientation orientation, double horizontal, double vertical)
    {
        double angle = Math.Sqrt(horizontal * horizontal + vertical * vertical);
        if (angle == 0 || !double.IsFinite(angle)) return orientation;
        var axis = (-orientation.Right * vertical - orientation.Up * horizontal) / angle;
        return RotateOrbit(orientation, axis * Math.Sin(angle / 2), Math.Cos(angle / 2));
    }

    private static OrbitOrientation TrackballOrbit(OrbitOrientation anchor, Point start, Point end,
        double width, double height, Point? center = null)
    {
        if (start == end || !double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1)
            return anchor;
        double radius = Math.Max(1, Math.Floor(Math.Min(width, height) / 2));
        Vector3D Project(Point point)
        {
            var origin = center ?? new Point(width / 2, height / 2);
            double x = (point.X - origin.X) / radius, y = (origin.Y - point.Y) / radius;
            double distanceSquared = x * x + y * y;
            // The spherical center joins a hyperbolic sheet smoothly at r / sqrt(2),
            // matching Fusion's PowerMill trackball both inside and beyond its rim.
            double z = distanceSquared <= .5 ? Math.Sqrt(1 - distanceSquared) : .5 / Math.Sqrt(distanceSquared);
            return Unit(new Vector3D(x, y, z));
        }
        var first = Project(start);
        var last = Project(end);
        var vector = Vector3D.CrossProduct(last, first);
        double scalar = 1 + Vector3D.DotProduct(last, first);
        double length = Math.Sqrt(vector.LengthSquared + scalar * scalar);
        if (!double.IsFinite(length) || length < 1e-15) return anchor;
        vector /= length;
        scalar /= length;
        // End-to-start rotation follows the camera rather than rotating the model.
        var worldVector = anchor.Right * vector.X + anchor.Up * vector.Y + anchor.Direction * vector.Z;
        return RotateOrbit(anchor, worldVector, scalar);
    }

    private static OrbitOrientation RotateOrbit(OrbitOrientation orientation, Vector3D vector, double scalar)
    {
        Vector3D Rotate(Vector3D value)
        {
            var twiceCross = 2 * Vector3D.CrossProduct(vector, value);
            return value + scalar * twiceCross + Vector3D.CrossProduct(vector, twiceCross);
        }
        var direction = Unit(Rotate(orientation.Direction));
        var right = Rotate(orientation.Right);
        right = Unit(right - direction * Vector3D.DotProduct(right, direction));
        return new(direction, right, Unit(Vector3D.CrossProduct(direction, right)));
    }

    private void RollCamera(double angle)
    {
        if (!double.IsFinite(angle)) return;
        RecenterOnViewport();
        _orbitOrientation = RotateOrbit(_orbitOrientation, _cameraDirection * Math.Sin(angle / 2), Math.Cos(angle / 2));
        ApplyOrbitOrientation();
    }

    private void SelectAdjacentView(Vector3D axis, double angle)
    {
        RecenterOnViewport();
        // Cube arrows select a neighboring face using the displayed screen
        // axes, including at Top/Bottom. These discrete selections restore
        // the upright orientation of the chosen face.
        var direction = _cameraDirection * Math.Cos(angle)
            + Vector3D.CrossProduct(axis, _cameraDirection) * Math.Sin(angle)
            + axis * Vector3D.DotProduct(axis, _cameraDirection) * (1 - Math.Cos(angle));
        SetCameraDirection(direction);
    }

    private void ApplyOrbitOrientation()
    {
        _cameraDirection = _orbitOrientation.Direction;
        _cameraRight = _orbitOrientation.Right;
        _cameraUp = _orbitOrientation.Up;
        InvalidateGeometry();
    }

    private static Vector3D Unit(Vector3D value)
    {
        value.Normalize();
        return value;
    }

    private List<CubeTarget> BuildCubeTargets(CubePose pose, bool controls)
    {
        var key = (pose, controls);
        if (_cubeTargets != null && _cubeTargetsKey == key) return _cubeTargets;
        var targets = new List<CubeTarget>(33);
        var regions = new Dictionary<string, (string Kind, Vector3D Direction, GeometryGroup Geometry, Point Center, double Area)>();
        // Full square faces provide the visible silhouette. These invisible tiles
        // select faces, edges and corners without cutting bevels into the cube.
        double[] divisions = { -1, -0.68, 0.68, 1 };
        foreach (var face in CubeFaces)
        {
            if (Vector3D.DotProduct(face.Normal, pose.Orientation.Direction) <= 0.00001) continue;
            var uAxis = (face.Vertices[1] - face.Vertices[0]) / 2;
            var vAxis = (face.Vertices[3] - face.Vertices[0]) / 2;
            for (int u = 0; u < 3; u++)
            for (int v = 0; v < 3; v++)
            {
                var direction = face.Normal + uAxis * (u - 1) + vAxis * (v - 1);
                var name = CubeDirectionName(direction);
                var kind = u == 1 && v == 1 ? "Face" : u == 1 || v == 1 ? "Edge" : "Corner";
                var points = new[]
                {
                    pose.Project(face.Normal + uAxis * divisions[u] + vAxis * divisions[v]),
                    pose.Project(face.Normal + uAxis * divisions[u + 1] + vAxis * divisions[v]),
                    pose.Project(face.Normal + uAxis * divisions[u + 1] + vAxis * divisions[v + 1]),
                    pose.Project(face.Normal + uAxis * divisions[u] + vAxis * divisions[v + 1])
                };
                var centroid = new Point(points.Average(p => p.X), points.Average(p => p.Y));
                var area = Math.Abs(Vector.CrossProduct(points[1] - points[0], points[3] - points[0]));
                if (!regions.TryGetValue(name, out var region))
                    region = (kind, direction, new GeometryGroup { FillRule = FillRule.Nonzero }, centroid, area);
                region.Geometry.Children.Add(Polygon(points));
                if (area > region.Area) { region.Center = centroid; region.Area = area; }
                regions[name] = region;
            }
        }
        foreach (var (name, region) in regions)
        {
            region.Geometry.Freeze();
            targets.Add(new CubeTarget(name, region.Kind, region.Center, region.Geometry, region.Direction));
        }
        targets.AddRange(CubeControls(pose, controls));
        _cubeTargetsKey = key;
        return _cubeTargets = targets;
    }

    private static readonly (string Name, Rect Bounds)[] CubeButtons =
    [
        ("HOME", new(10, 7, 26, 26)), ("ROTATE-LEFT", new(96, 6, 34, 28)),
        ("ROTATE-RIGHT", new(126, 28, 28, 36)), ("VIEW-LEFT", new(20, 74, 22, 26)),
        ("VIEW-RIGHT", new(110, 74, 22, 26)), ("VIEW-UP", new(63, 33, 26, 18)),
        ("VIEW-DOWN", new(63, 123, 26, 20))
    ];

    private static IEnumerable<CubeTarget> CubeControls(CubePose pose, bool controls)
    {
        if (!controls) yield break;
        var bounds = pose.Bounds;
        for (int index = 0; index < (pose.HeadOn ? CubeButtons.Length : 1); index++)
        {
            var (name, rect) = CubeButtons[index];
            rect.Scale(pose.ScaleX, pose.ScaleY);
            rect.Offset(bounds.X, bounds.Y);
            yield return new CubeTarget(name, "Control", new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2),
                new RectangleGeometry(rect, 5, 5), new Vector3D());
        }
    }

    private void DrawViewCube(DrawingContext dc) => dc.DrawDrawing(GetCubeDrawing());

    private DrawingGroup GetCubeDrawing()
    {
        var pose = ReadCubePose(out _);
        var key = new CubeDrawingKey(pose.Orientation.Direction, pose.Orientation.Right, pose.Orientation.Up, pose.Bounds,
            _cubeHover, _cubeAreaHovered, _cubeDragging, VisualTreeHelper.GetDpi(this).PixelsPerDip, CultureInfo.CurrentCulture);
        if (_cubeDrawingKey != key || _cubeDrawing is null)
        {
            var drawing = new DrawingGroup();
            using (var context = drawing.Open()) DrawViewCubeContents(context, pose);
            drawing.Freeze();
            // Keep one exact orientation, including its labels and controls. Pan,
            // zoom and marker updates can reuse it without rebuilding hit regions.
            _cubeDrawing = drawing;
            _cubeDrawingKey = key;
        }
        return _cubeDrawing;
    }

    private void DrawViewCubeContents(DrawingContext dc) => DrawViewCubeContents(dc, ReadCubePose(out _));
    private void DrawViewCubeContents(DrawingContext dc, CubePose pose)
    {
        dc.PushOpacity(ViewCubeOpacity);
        var orientation = pose.Orientation;
        var visible = new List<(CubeSurface Face, StreamGeometry Outline, double Facing)>(3);
        foreach (var face in CubeFaces)
        {
            double facing = Vector3D.DotProduct(face.Normal, orientation.Direction);
            if (facing <= .00001) continue;
            var outline = Polygon(face.Vertices.Select(pose.Project).ToArray());
            var fill = face.Normal.Z > 0 ? CubeTopBrush : face.Normal.X != 0 ? CubeSideBrush : CubeFrontBrush;
            dc.DrawGeometry(fill, CubeEdgePen, outline);
            visible.Add((face, outline, facing));
        }
        // The centre of a projected face is exactly the projection of its centre.
        // Hit tiles are needed only by picking and by the active highlight.
        if (_cubeHover is not null && _cubeAreaHovered)
        {
            var highlighted = BuildCubeTargets(pose, true).Find(target => target.Name == _cubeHover && target.Kind != "Control");
            if (highlighted is not null) dc.DrawGeometry(CubeHoverBrush, null, highlighted.Geometry);
        }
        if (_cubeAreaHovered)
            foreach (var control in CubeControls(pose, true)) DrawCubeControl(dc, control.Name, control.Center, _cubeHover);
        foreach (var (face, outline, facing) in visible)
        {
            dc.DrawGeometry(null, CubeEdgePen, outline);
            if (facing > .18) DrawCubeLabel(dc, face.Name, pose.Project(face.Normal), pose);
        }
        dc.Pop();
    }

    private static (Vector3D Right, Vector3D Up) CubeLabelAxes(string name) => name switch
        {
            "TOP" => (new Vector3D(1, 0, 0), new Vector3D(0, 1, 0)),
            "BOTTOM" => (new Vector3D(1, 0, 0), new Vector3D(0, -1, 0)),
            "FRONT" => (new Vector3D(1, 0, 0), new Vector3D(0, 0, 1)),
            "BACK" => (new Vector3D(-1, 0, 0), new Vector3D(0, 0, 1)),
            "RIGHT" => (new Vector3D(0, 1, 0), new Vector3D(0, 0, 1)),
            _ => (new Vector3D(0, -1, 0), new Vector3D(0, 0, 1))
        };
    private void DrawCubeLabel(DrawingContext dc, string name, Point center, CubePose pose)
    {
        var (right, up) = CubeLabelAxes(name);
        var x = pose.Rotate(right);
        var y = pose.Rotate(-up);
        var label = MeasureText(name, 13, InkBrush, FontWeights.SemiBold, centered: true);
        dc.PushTransform(new MatrixTransform(new Matrix(x.X, x.Y, y.X, y.Y, center.X, center.Y)));
        dc.DrawDrawing(label.Drawing);
        dc.Pop();
    }

    private static StreamGeometry Polygon(params Point[] points)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(points[0], true, true);
            context.PolyLineTo(points.Skip(1).ToArray(), true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static void DrawCubeControl(DrawingContext dc, string name, Point c, string? hover)
    {
        var iconBrush = name == hover ? CubeActiveIconBrush : InkBrush;
        if (name == "HOME")
        {
            dc.DrawGeometry(iconBrush, null, Polygon(new Point(c.X - 9, c.Y - 1), new Point(c.X, c.Y - 9),
                new Point(c.X + 9, c.Y - 1), new Point(c.X + 6, c.Y - 1), new Point(c.X + 6, c.Y + 7),
                new Point(c.X + 2, c.Y + 7), new Point(c.X + 2, c.Y + 2), new Point(c.X - 2, c.Y + 2),
                new Point(c.X - 2, c.Y + 7), new Point(c.X - 6, c.Y + 7), new Point(c.X - 6, c.Y - 1)));
        }
        else if (name.StartsWith("ROTATE", StringComparison.Ordinal))
        {
            var clockwise = name == "ROTATE-RIGHT";
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                if (clockwise)
                {
                    context.BeginFigure(new Point(c.X - 7, c.Y - 12), false, false);
                    context.BezierTo(new Point(c.X, c.Y - 7), new Point(c.X + 3, c.Y),
                        new Point(c.X + 2, c.Y + 8), true, false);
                }
                else
                {
                    context.BeginFigure(new Point(c.X + 13, c.Y + 8), false, false);
                    context.BezierTo(new Point(c.X + 7, c.Y + 1), new Point(c.X - 1, c.Y - 2),
                        new Point(c.X - 10, c.Y - 2), true, false);
                }
            }
            geometry.Freeze();
            dc.DrawGeometry(null, FrozenPen(iconBrush, 3), geometry);
            dc.DrawGeometry(iconBrush, null, clockwise
                ? Polygon(new Point(c.X + 2, c.Y + 14), new Point(c.X - 4, c.Y + 6), new Point(c.X + 8, c.Y + 6))
                : Polygon(new Point(c.X - 15, c.Y - 2), new Point(c.X - 7, c.Y - 8), new Point(c.X - 7, c.Y + 4)));
        }
        else
        {
            var direction = name switch
            {
                "VIEW-LEFT" => new Vector(-1, 0), "VIEW-RIGHT" => new Vector(1, 0),
                "VIEW-UP" => new Vector(0, -1), _ => new Vector(0, 1)
            };
            var perpendicular = new Vector(-direction.Y, direction.X);
            dc.DrawGeometry(name == hover ? CubeActiveIconBrush : MutedBrush, null, Polygon(c + direction * 5, c - direction * 3 + perpendicular * 5,
                c - direction * 3 - perpendicular * 5));
        }
    }

    private static string CubeDirectionName(Vector3D n) => string.Join('-', new[]
    {
        n.X > 0 ? "RIGHT" : n.X < 0 ? "LEFT" : null,
        n.Y > 0 ? "BACK" : n.Y < 0 ? "FRONT" : null,
        n.Z > 0 ? "TOP" : n.Z < 0 ? "BOTTOM" : null
    }.Where(part => part is not null));

    private static IReadOnlyList<CubeSurface> CreateCubeFaces()
    {
        var surfaces = new List<CubeSurface>(6);
        static Vector3D V(double[] coordinates) => new(coordinates[0], coordinates[1], coordinates[2]);
        for (var axis = 0; axis < 3; axis++)
        foreach (var sign in new[] { -1, 1 })
        {
            var a = (axis + 1) % 3;
            var b = (axis + 2) % 3;
            var normal = new double[3]; normal[axis] = sign;
            var vertices = new List<Vector3D>();
            foreach (var (s, t) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
            {
                var p = new double[3]; p[axis] = sign; p[a] = s; p[b] = t;
                vertices.Add(V(p));
            }
            surfaces.Add(new CubeSurface(CubeDirectionName(V(normal)), "Face", V(normal), vertices.ToArray()));
        }
        return surfaces;
    }
}
