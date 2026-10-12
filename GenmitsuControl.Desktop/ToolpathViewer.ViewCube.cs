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
    private double _orbitHeading = Math.PI / 4;
    private double _orbitPitch = Math.Asin(1 / Math.Sqrt(3));
    private double _orbitRoll;
    private string? _cubeHover;
    private bool _cubeAreaHovered;
    private bool _cubeDragging;
    private double _cubeDragDistance;

    internal Vector3D CameraDirection => _cameraDirection;
    internal Vector3D CameraRight => _cameraRight;
    internal Vector3D CameraUp => _cameraUp;
    internal double OrbitHeading => _orbitHeading;
    internal double OrbitPitch => _orbitPitch;
    internal double OrbitRoll => _orbitRoll;
    internal double ViewCubeOpacity => _cubeAreaHovered || _cubeDragging ? 1 : 0.45;
    internal sealed record ViewCubeTarget(string Name, string Kind, Point Center);

    private sealed record CubeSurface(string Name, string Kind, Vector3D Normal, Vector3D[] Vertices);
    private sealed record CubeTarget(string Name, string Kind, Point Center, Geometry Geometry, Vector3D Direction);

    private Rect CubeBounds => new(Math.Max(4, ActualWidth - 164), 8, 156, 154);
    private bool IsCubeFaceOn => Math.Max(Math.Abs(_cameraDirection.X),
        Math.Max(Math.Abs(_cameraDirection.Y), Math.Abs(_cameraDirection.Z))) > 1 - 1e-8;

    /// <summary>Visible hit regions, used by the same geometry hit-test as pointer input.</summary>
    internal IReadOnlyList<ViewCubeTarget> GetViewCubeTargets() => BuildCubeTargets()
        .Select(target => new ViewCubeTarget(target.Name, target.Kind, target.Center)).ToArray();

    internal bool ActivateViewCube(Point point)
    {
        var target = HitCube(point);
        if (target is null) return false;
        ResetPointerOrbit();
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
        UpdateViewCubeHover(point);
        if (HitCube(point) is null) return false;
        _cubeDragging = true;
        _cubeDragDistance = 0;
        return true;
    }

    internal void UpdateViewCubeHover(Point point)
    {
        // Keep the controls visible while crossing the transparent gaps between
        // the cube and its arrows; blank space still uses normal viewport input.
        var areaHovered = CubeBounds.Contains(point);
        var wasHovered = _cubeAreaHovered;
        _cubeAreaHovered = areaHovered;
        var hover = HitCube(point)?.Name;
        if (_cubeHover == hover && wasHovered == areaHovered) return;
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
        InvalidateVisual();
    }

    private CubeTarget? HitCube(Point point) => CubeBounds.Contains(point)
        ? BuildCubeTargets().LastOrDefault(target => target.Geometry.FillContains(point)) : null;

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
        _orbitHeading = direction.X * direction.X + direction.Y * direction.Y > 1e-20
            ? Math.Atan2(direction.X, -direction.Y) : 0;
        _orbitPitch = Math.Asin(Math.Clamp(direction.Z, -1, 1));
        _orbitRoll = 0;
        ApplyOrbitOrientation();
    }

    private void OrbitCamera(double horizontal, double vertical)
    {
        if (!double.IsFinite(horizontal) || !double.IsFinite(vertical)) return;
        RecenterOnViewport();
        // Heading always rotates around world Z. Elevation stops at the poles,
        // while its heading remains defined even when the eye is exactly above
        // or below the project. Dragging back therefore cannot flip the view.
        _orbitHeading = WrapAngle(_orbitHeading - horizontal);
        _orbitPitch = Math.Clamp(_orbitPitch + vertical, -Math.PI / 2, Math.PI / 2);
        ApplyOrbitOrientation();
    }

    private void RollCamera(double angle)
    {
        RecenterOnViewport();
        _orbitRoll = WrapAngle(_orbitRoll + angle);
        ApplyOrbitOrientation();
    }

    private void SelectAdjacentView(Vector3D axis, double angle)
    {
        RecenterOnViewport();
        // Cube arrows select a neighboring face using the displayed screen
        // axes, including at Top/Bottom. They are discrete view selections,
        // rather than constrained drag steps that could stop at the pole.
        var direction = _cameraDirection * Math.Cos(angle)
            + Vector3D.CrossProduct(axis, _cameraDirection) * Math.Sin(angle)
            + axis * Vector3D.DotProduct(axis, _cameraDirection) * (1 - Math.Cos(angle));
        SetCameraDirection(direction);
    }

    private void ApplyOrbitOrientation()
    {
        double sinHeading = Math.Sin(_orbitHeading), cosHeading = Math.Cos(_orbitHeading);
        double sinPitch = Math.Sin(_orbitPitch), cosPitch = Math.Cos(_orbitPitch);
        _cameraDirection = Unit(new Vector3D(sinHeading * cosPitch, -cosHeading * cosPitch, sinPitch));
        var uprightRight = new Vector3D(cosHeading, sinHeading, 0);
        var uprightUp = new Vector3D(-sinHeading * sinPitch, cosHeading * sinPitch, cosPitch);
        // Only an explicit roll control changes roll; ordinary mixed dragging
        // cannot accumulate it. Rebuilding this basis also prevents drift.
        _cameraRight = Unit(uprightRight * Math.Cos(_orbitRoll) + uprightUp * Math.Sin(_orbitRoll));
        _cameraUp = Unit(Vector3D.CrossProduct(_cameraDirection, _cameraRight));
        InvalidateGeometry();
    }

    private static double WrapAngle(double value) => Math.IEEERemainder(value, Math.PI * 2);

    private static Vector3D Unit(Vector3D value)
    {
        value.Normalize();
        return value;
    }

    private List<CubeTarget> BuildCubeTargets()
    {
        var bounds = CubeBounds;
        var targets = new List<CubeTarget>(33);
        var regions = new Dictionary<string, (string Kind, Vector3D Direction, GeometryGroup Geometry, Point Center, double Area)>();
        // Full square faces provide the visible silhouette. These invisible tiles
        // select faces, edges and corners without cutting bevels into the cube.
        double[] divisions = { -1, -0.68, 0.68, 1 };
        foreach (var face in CubeFaces)
        {
            if (Vector3D.DotProduct(face.Normal, _cameraDirection) <= 0.00001) continue;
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
                    ProjectCube(face.Normal + uAxis * divisions[u] + vAxis * divisions[v]),
                    ProjectCube(face.Normal + uAxis * divisions[u + 1] + vAxis * divisions[v]),
                    ProjectCube(face.Normal + uAxis * divisions[u + 1] + vAxis * divisions[v + 1]),
                    ProjectCube(face.Normal + uAxis * divisions[u] + vAxis * divisions[v + 1])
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
        void Button(string name, double x, double y, double width = 26, double height = 26)
        {
            var rect = new Rect(bounds.X + x, bounds.Y + y, width, height);
            targets.Add(new CubeTarget(name, "Control", new Point(rect.X + width / 2, rect.Y + height / 2),
                new RectangleGeometry(rect, 5, 5), new Vector3D()));
        }
        if (_cubeAreaHovered) Button("HOME", 10, 7);
        // Head-on faces expose two curved rotation arrows around the upper-right
        // corner. Angled views and an inactive cube show no rotation controls.
        if (_cubeAreaHovered && IsCubeFaceOn)
        {
            Button("ROTATE-LEFT", 96, 6, 34, 28);
            Button("ROTATE-RIGHT", 126, 28, 28, 36);
            Button("VIEW-LEFT", 20, 74, 22, 26);
            Button("VIEW-RIGHT", 110, 74, 22, 26);
            Button("VIEW-UP", 63, 33, 26, 18);
            Button("VIEW-DOWN", 63, 123, 26, 20);
        }
        return targets;
    }

    private void DrawViewCube(DrawingContext dc)
    {
        dc.PushOpacity(ViewCubeOpacity);
        var visibleFaces = CubeFaces.Where(face => Vector3D.DotProduct(face.Normal, _cameraDirection) > 0.00001).ToArray();
        foreach (var face in visibleFaces)
        {
            var fill = face.Normal.Z > 0 ? CubeTopBrush : face.Normal.X != 0 ? CubeSideBrush : CubeFrontBrush;
            dc.DrawGeometry(fill, CubeEdgePen, Polygon(face.Vertices.Select(ProjectCube).ToArray()));
        }
        var targets = BuildCubeTargets();
        // Nothing is painted behind the cube or the floating controls.
        foreach (var target in targets)
        {
            if (target.Kind == "Control")
            {
                DrawCubeControl(dc, target);
                continue;
            }
            if (target.Name == _cubeHover) dc.DrawGeometry(CubeHoverBrush, null, target.Geometry);
        }
        foreach (var face in visibleFaces)
        {
            // Keep true cube edges and labels clear above the hover highlight.
            dc.DrawGeometry(null, CubeEdgePen, Polygon(face.Vertices.Select(ProjectCube).ToArray()));
            if (Vector3D.DotProduct(face.Normal, _cameraDirection) > 0.18)
                DrawCubeLabel(dc, targets.Single(target => target.Name == face.Name));
        }
        dc.Pop();
    }

    private Point ProjectCube(Vector3D vertex)
    {
        var p = Rotate(vertex.X, vertex.Y, vertex.Z);
        return new Point(CubeBounds.X + 76 + p.X * 32, CubeBounds.Y + 87 + p.Y * 32);
    }

    private void DrawCubeLabel(DrawingContext dc, CubeTarget target)
    {
        var (right, up) = target.Name switch
        {
            "TOP" => (new Vector3D(1, 0, 0), new Vector3D(0, 1, 0)),
            "BOTTOM" => (new Vector3D(1, 0, 0), new Vector3D(0, -1, 0)),
            "FRONT" => (new Vector3D(1, 0, 0), new Vector3D(0, 0, 1)),
            "BACK" => (new Vector3D(-1, 0, 0), new Vector3D(0, 0, 1)),
            "RIGHT" => (new Vector3D(0, 1, 0), new Vector3D(0, 0, 1)),
            _ => (new Vector3D(0, -1, 0), new Vector3D(0, 0, 1))
        };
        var x = Rotate(right.X, right.Y, right.Z);
        var y = Rotate(-up.X, -up.Y, -up.Z);
        var label = MeasureText(target.Name, 13, InkBrush);
        label.SetFontWeight(FontWeights.SemiBold);
        dc.PushTransform(new MatrixTransform(new Matrix(x.X, x.Y, y.X, y.Y, target.Center.X, target.Center.Y)));
        dc.DrawText(label, new Point(-label.Width / 2, -label.Height / 2));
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

    private void DrawCubeControl(DrawingContext dc, CubeTarget target)
    {
        var c = target.Center;
        var iconBrush = target.Name == _cubeHover ? CubeActiveIconBrush : InkBrush;
        if (target.Name == "HOME")
        {
            dc.DrawGeometry(iconBrush, null, Polygon(new Point(c.X - 9, c.Y - 1), new Point(c.X, c.Y - 9),
                new Point(c.X + 9, c.Y - 1), new Point(c.X + 6, c.Y - 1), new Point(c.X + 6, c.Y + 7),
                new Point(c.X + 2, c.Y + 7), new Point(c.X + 2, c.Y + 2), new Point(c.X - 2, c.Y + 2),
                new Point(c.X - 2, c.Y + 7), new Point(c.X - 6, c.Y + 7), new Point(c.X - 6, c.Y - 1)));
        }
        else if (target.Name.StartsWith("ROTATE", StringComparison.Ordinal))
        {
            var clockwise = target.Name == "ROTATE-RIGHT";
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
            var direction = target.Name switch
            {
                "VIEW-LEFT" => new Vector(-1, 0), "VIEW-RIGHT" => new Vector(1, 0),
                "VIEW-UP" => new Vector(0, -1), _ => new Vector(0, 1)
            };
            var perpendicular = new Vector(-direction.Y, direction.X);
            dc.DrawGeometry(target.Name == _cubeHover ? CubeActiveIconBrush : MutedBrush, null, Polygon(c + direction * 5, c - direction * 3 + perpendicular * 5,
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
