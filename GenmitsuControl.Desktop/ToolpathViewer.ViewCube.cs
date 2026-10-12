using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    private static readonly Brush CubePanelBrush = Brush("#F9FCFF");
    private static readonly Pen CubePanelPen = Pen("#D5E3ED", 1);
    private static readonly Pen CubeEdgePen = Pen("#91A7B8", 0.8);
    private static readonly Brush CubeHoverBrush = Brush("#8DCCE9");
    private static readonly Brush CubeSelectedBrush = Brush("#BCDFF1");
    private static readonly Brush CubeBevelBrush = Brush("#D6E2EB");
    private static readonly Brush CubeCornerBrush = Brush("#C5D5E1");
    private static readonly Brush CubeTopBrush = Brush("#FFFFFF");
    private static readonly Brush CubeFrontBrush = Brush("#EDF3F7");
    private static readonly Brush CubeSideBrush = Brush("#E1EAF1");
    private static readonly Brush CubeButtonHoverBrush = Brush("#DCEFFA");
    private static readonly Pen CubeIconPen = FrozenPen(InkBrush, 1.5);
    private static readonly IReadOnlyList<CubeSurface> CubeSurfaces = CreateCubeSurfaces();

    private Vector3D _cameraDirection = Unit(new Vector3D(1, -1, 1));
    private Vector3D _cameraRight = Unit(new Vector3D(1, 1, 0));
    private Vector3D _cameraUp = Unit(new Vector3D(-1, 1, 2));
    private string? _cubeHover;
    private bool _cubeDragging;
    private double _cubeDragDistance;

    internal Vector3D CameraDirection => _cameraDirection;
    internal Vector3D CameraUp => _cameraUp;
    internal sealed record ViewCubeTarget(string Name, string Kind, Point Center);

    private sealed record CubeSurface(string Name, string Kind, Vector3D Normal, Vector3D[] Vertices);
    private sealed record CubeTarget(string Name, string Kind, Point Center, Geometry Geometry, Vector3D Direction);

    private Rect CubeBounds => new(Math.Max(4, ActualWidth - 164), 8, 156, 174);

    /// <summary>Visible hit regions, used by the same geometry hit-test as pointer input.</summary>
    internal IReadOnlyList<ViewCubeTarget> GetViewCubeTargets() => BuildCubeTargets()
        .Select(target => new ViewCubeTarget(target.Name, target.Kind, target.Center)).ToArray();

    internal bool ActivateViewCube(Point point)
    {
        var target = HitCube(point);
        if (target is null) return false;
        switch (target.Name)
        {
            case "HOME": SetView("ISO"); break;
            case "ROTATE-LEFT": RotateCamera(_cameraDirection, -Math.PI / 2); break;
            case "ROTATE-RIGHT": RotateCamera(_cameraDirection, Math.PI / 2); break;
            case "VIEW-LEFT": OrbitCamera(Math.PI / 2, 0); break;
            case "VIEW-RIGHT": OrbitCamera(-Math.PI / 2, 0); break;
            case "VIEW-UP": OrbitCamera(0, Math.PI / 2); break;
            case "VIEW-DOWN": OrbitCamera(0, -Math.PI / 2); break;
            default: SetCameraDirection(target.Direction); Fit(); break;
        }
        _cubeHover = null;
        InvalidateGeometry();
        return true;
    }

    private bool BeginViewCubeDrag(Point point)
    {
        if (!CubeBounds.Contains(point)) return false;
        _cubeDragging = true;
        _cubeDragDistance = 0;
        return true;
    }

    private void UpdateViewCubeHover(Point point)
    {
        var hover = HitCube(point)?.Name;
        if (_cubeHover == hover) return;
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
        _cameraDirection = Unit(direction);
        var referenceUp = Math.Abs(_cameraDirection.Z) > 0.999
            ? new Vector3D(0, Math.Sign(_cameraDirection.Z), 0) : new Vector3D(0, 0, 1);
        _cameraRight = Unit(Vector3D.CrossProduct(referenceUp, _cameraDirection));
        _cameraUp = Unit(Vector3D.CrossProduct(_cameraDirection, _cameraRight));
        InvalidateGeometry();
    }

    private void OrbitCamera(double horizontal, double vertical)
    {
        RotateCamera(_cameraUp, -horizontal);
        RotateCamera(_cameraRight, -vertical);
    }

    private void RotateCamera(Vector3D axis, double angle)
    {
        axis = Unit(axis);
        static Vector3D RotateAround(Vector3D value, Vector3D axis, double angle) =>
            value * Math.Cos(angle) + Vector3D.CrossProduct(axis, value) * Math.Sin(angle)
            + axis * Vector3D.DotProduct(axis, value) * (1 - Math.Cos(angle));
        _cameraDirection = Unit(RotateAround(_cameraDirection, axis, angle));
        _cameraUp = Unit(RotateAround(_cameraUp, axis, angle));
        // Re-orthogonalize after every interaction so long drag sessions do not accumulate skew.
        _cameraRight = Unit(Vector3D.CrossProduct(_cameraUp, _cameraDirection));
        _cameraUp = Unit(Vector3D.CrossProduct(_cameraDirection, _cameraRight));
        InvalidateGeometry();
    }

    private static Vector3D Unit(Vector3D value)
    {
        value.Normalize();
        return value;
    }

    private List<CubeTarget> BuildCubeTargets()
    {
        var bounds = CubeBounds;
        var center = new Point(bounds.X + 78, bounds.Y + 100);
        const double cubeScale = 32;
        var targets = new List<CubeTarget>(33);
        foreach (var surface in CubeSurfaces)
        {
            if (Vector3D.DotProduct(surface.Normal, _cameraDirection) <= 0.00001) continue;
            var points = surface.Vertices.Select(vertex =>
            {
                var p = Rotate(vertex.X, vertex.Y, vertex.Z);
                return new Point(center.X + p.X * cubeScale, center.Y + p.Y * cubeScale);
            }).ToArray();
            var centroid = new Point(points.Average(point => point.X), points.Average(point => point.Y));
            targets.Add(new CubeTarget(surface.Name, surface.Kind, centroid, Polygon(points), surface.Normal));
        }
        void Button(string name, double x, double y, double width = 26, double height = 26)
        {
            var rect = new Rect(bounds.X + x, bounds.Y + y, width, height);
            targets.Add(new CubeTarget(name, "Control", new Point(rect.X + width / 2, rect.Y + height / 2),
                new RectangleGeometry(rect, 5, 5), new Vector3D()));
        }
        Button("HOME", 8, 7);
        Button("ROTATE-LEFT", 92, 7);
        Button("ROTATE-RIGHT", 122, 7);
        // Adjacent-view arrows appear for an orthographic face, matching CAD view-cube behavior.
        if (Math.Max(Math.Abs(_cameraDirection.X), Math.Max(Math.Abs(_cameraDirection.Y), Math.Abs(_cameraDirection.Z))) > 0.999)
        {
            Button("VIEW-LEFT", 3, 87, 22, 26);
            Button("VIEW-RIGHT", 131, 87, 22, 26);
            Button("VIEW-UP", 65, 46, 26, 18);
            Button("VIEW-DOWN", 65, 137, 26, 23);
        }
        return targets;
    }

    private void DrawViewCube(DrawingContext dc)
    {
        var bounds = CubeBounds;
        dc.DrawRoundedRectangle(CubePanelBrush, CubePanelPen, bounds, 10, 10);
        foreach (var target in BuildCubeTargets())
        {
            if (target.Kind == "Control")
            {
                if (target.Name == _cubeHover) dc.DrawGeometry(CubeButtonHoverBrush, null, target.Geometry);
                DrawCubeControl(dc, target);
                continue;
            }
            var selected = Vector3D.DotProduct(Unit(target.Direction), _cameraDirection) > 0.999;
            var fill = target.Name == _cubeHover ? CubeHoverBrush : selected ? CubeSelectedBrush
                : target.Kind == "Corner" ? CubeCornerBrush : target.Kind == "Edge" ? CubeBevelBrush
                : target.Direction.Z > 0 ? CubeTopBrush : target.Direction.X != 0 ? CubeSideBrush : CubeFrontBrush;
            dc.DrawGeometry(fill, CubeEdgePen, target.Geometry);
            if (target.Kind == "Face" && Vector3D.DotProduct(target.Direction, _cameraDirection) > 0.18)
                DrawCubeLabel(dc, target);
        }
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
        var label = MeasureText(target.Name, 10, InkBrush);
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
        if (target.Name == "HOME")
        {
            dc.DrawGeometry(InkBrush, null, Polygon(new Point(c.X - 9, c.Y - 1), new Point(c.X, c.Y - 9),
                new Point(c.X + 9, c.Y - 1), new Point(c.X + 6, c.Y - 1), new Point(c.X + 6, c.Y + 7),
                new Point(c.X + 2, c.Y + 7), new Point(c.X + 2, c.Y + 2), new Point(c.X - 2, c.Y + 2),
                new Point(c.X - 2, c.Y + 7), new Point(c.X - 6, c.Y + 7), new Point(c.X - 6, c.Y - 1)));
        }
        else if (target.Name.StartsWith("ROTATE", StringComparison.Ordinal))
        {
            var clockwise = target.Name == "ROTATE-RIGHT";
            var geometry = new StreamGeometry();
            var sign = clockwise ? 1 : -1;
            using (var context = geometry.Open())
            {
                context.BeginFigure(new Point(c.X, c.Y + 8), false, false);
                context.ArcTo(new Point(c.X + sign * 8, c.Y), new Size(8, 8), 0, true,
                    clockwise ? SweepDirection.Clockwise : SweepDirection.Counterclockwise, true, false);
            }
            geometry.Freeze();
            dc.DrawGeometry(null, CubeIconPen, geometry);
            dc.DrawGeometry(InkBrush, null, Polygon(new Point(c.X + sign * 8, c.Y + 2),
                new Point(c.X + sign * 4, c.Y - 4), new Point(c.X + sign * 11, c.Y - 4)));
        }
        else
        {
            var direction = target.Name switch
            {
                "VIEW-LEFT" => new Vector(-1, 0), "VIEW-RIGHT" => new Vector(1, 0),
                "VIEW-UP" => new Vector(0, -1), _ => new Vector(0, 1)
            };
            var perpendicular = new Vector(-direction.Y, direction.X);
            dc.DrawGeometry(MutedBrush, null, Polygon(c + direction * 5, c - direction * 3 + perpendicular * 5,
                c - direction * 3 - perpendicular * 5));
        }
    }

    private static IReadOnlyList<CubeSurface> CreateCubeSurfaces()
    {
        const double bevel = 0.64;
        var surfaces = new List<CubeSurface>(26);
        static Vector3D V(double[] coordinates) => new(coordinates[0], coordinates[1], coordinates[2]);
        static string Name(Vector3D n) => string.Join('-', new[]
        {
            n.X > 0 ? "RIGHT" : n.X < 0 ? "LEFT" : null,
            n.Y > 0 ? "BACK" : n.Y < 0 ? "FRONT" : null,
            n.Z > 0 ? "TOP" : n.Z < 0 ? "BOTTOM" : null
        }.Where(part => part is not null));
        for (var axis = 0; axis < 3; axis++)
        foreach (var sign in new[] { -1, 1 })
        {
            var a = (axis + 1) % 3;
            var b = (axis + 2) % 3;
            var normal = new double[3]; normal[axis] = sign;
            var vertices = new List<Vector3D>();
            foreach (var (s, t) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
            {
                var p = new double[3]; p[axis] = sign; p[a] = s * bevel; p[b] = t * bevel;
                vertices.Add(V(p));
            }
            surfaces.Add(new CubeSurface(Name(V(normal)), "Face", V(normal), vertices.ToArray()));
        }
        for (var freeAxis = 0; freeAxis < 3; freeAxis++)
        foreach (var signA in new[] { -1, 1 })
        foreach (var signB in new[] { -1, 1 })
        {
            var a = (freeAxis + 1) % 3;
            var b = (freeAxis + 2) % 3;
            var normal = new double[3]; normal[a] = signA; normal[b] = signB;
            var vertices = new List<Vector3D>();
            foreach (var (swap, sign) in new[] { (false, -1), (false, 1), (true, 1), (true, -1) })
            {
                var p = new double[3]; p[freeAxis] = sign * bevel;
                p[a] = signA * (swap ? bevel : 1); p[b] = signB * (swap ? 1 : bevel);
                vertices.Add(V(p));
            }
            surfaces.Add(new CubeSurface(Name(V(normal)), "Edge", V(normal), vertices.ToArray()));
        }
        foreach (var x in new[] { -1, 1 })
        foreach (var y in new[] { -1, 1 })
        foreach (var z in new[] { -1, 1 })
        {
            var normal = new Vector3D(x, y, z);
            surfaces.Add(new CubeSurface(Name(normal), "Corner", normal,
                new[] { new Vector3D(x, y * bevel, z * bevel), new Vector3D(x * bevel, y, z * bevel),
                    new Vector3D(x * bevel, y * bevel, z) }));
        }
        return surfaces;
    }
}
