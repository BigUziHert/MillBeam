using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    /// <summary>Retained cube pixels and invalidation checks, without a GPU or a shown window.</summary>
    internal static IReadOnlyList<string> ValidateCubeDrawingCache()
    {
        var checks = new List<string>();
        var viewer = new ToolpathViewer { _renderSuspended = true, _gpuUnavailable = true };
        viewer.Measure(new Size(1000, 600));
        viewer.Arrange(new Rect(0, 0, 1000, 600));
        var originalCulture = CultureInfo.CurrentCulture;
        byte[] Render(bool retained, double outputScale)
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(BackgroundBrush, null, new Rect(viewer.RenderSize));
                if (retained) viewer.DrawViewCube(context);
                else viewer.DrawViewCubeContents(context);
            }
            var bitmap = new RenderTargetBitmap((int)(viewer.ActualWidth * outputScale), (int)(viewer.ActualHeight * outputScale),
                96 * outputScale, 96 * outputScale, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
            return pixels;
        }
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Cube drawing cache check failed: " + description);
            checks.Add(description);
        }
        void State(string name, Action change, bool shouldReuse)
        {
            var previous = viewer._cubeDrawing;
            change();
            foreach (double scale in new[] { 1d, 1.5 })
                Check(Render(false, scale).SequenceEqual(Render(true, scale)),
                    $"retained cube pixels match direct drawing after {name} at {scale}x output scale");
            Check(ReferenceEquals(previous, viewer._cubeDrawing) == shouldReuse && viewer._cubeDrawing!.IsFrozen,
                $"cube drawing {(shouldReuse ? "is reused" : "is rebuilt")} after {name}");
        }
        try
        {
            State("first display", () => viewer.SetView("ISO"), false);
            Check(viewer._cubeTargets is null, "drawing a non-hovered cube does not construct hit regions");
            State("unchanged display", () => { }, true);
            State("pan", () => viewer.PanInteractive(135, -72), true);
            State("cursor-centered zoom", () => viewer.ZoomInteractive(3, new Point(280, 360)), true);
            State("top view", () => viewer.SetView("TOP"), false);
            State("entering cube controls", () => viewer._cubeAreaHovered = true, false);
            State("face hover", () => viewer._cubeHover = "TOP", false);
            State("rotation-control hover", () => viewer._cubeHover = "ROTATE-RIGHT", false);
            State("adjacent-view hover", () => viewer._cubeHover = "VIEW-UP", false);
            State("home-control hover", () => viewer._cubeHover = "HOME", false);
            State("camera roll", () => viewer.RollCamera(.37), false);
            State("bottom view", () => viewer.SetView("BOTTOM"), false);
            State("corner view", () => viewer.SetView("FRONT-RIGHT-TOP"), false);
            State("corner hover", () => viewer._cubeHover = "FRONT-RIGHT-TOP", false);
            State("width change", () => { viewer.Measure(new Size(1100, 600)); viewer.Arrange(new Rect(0, 0, 1100, 600)); }, false);
            State("height-only change", () => { viewer.Measure(new Size(1100, 700)); viewer.Arrange(new Rect(0, 0, 1100, 700)); }, true);
            State("leaving cube", () => { viewer._cubeAreaHovered = false; viewer._cubeHover = null; }, false);
            State("cube drag opacity", () => viewer._cubeDragging = true, false);
            State("cube drag release", () => viewer._cubeDragging = false, false);
            State("culture change", () => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(
                originalCulture.Name == "ar-SA" ? "en-US" : "ar-SA"), false);
            for (int i = 0; i < 6; i++) State("orbit step " + i, () => viewer.OrbitCamera(.17, .11), false);

            // Seed a stale display-DPI key to exercise replacement without changing
            // system display settings or moving a window between physical monitors.
            var currentKey = viewer._cubeDrawingKey!.Value;
            viewer._cubeDrawingKey = currentKey with { PixelsPerDip = currentKey.PixelsPerDip * 1.5 };
            State("stale DPI key", () => { }, false);
            State("restored DPI key", () => { }, true);
            viewer.CheckNativeCubeMesh(Check);
            return checks;
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            viewer.RaiseEvent(new RoutedEventArgs(UnloadedEvent));
        }
    }

    private void CheckNativeCubeMesh(Action<bool, string> check)
    {
        var mesh = new NativeCubeMesh();
        SetView("TOP");
        var camera = CurrentCamera();
        var idle = new CubeState(null, false, false);
        const int topEdges = 4 * 18, isoEdges = 9 * 18;
        check(mesh.Update(camera, idle) && mesh.Count == 6 + topEdges && mesh.Vertices[7] == .45f,
            "a native top view uses one faded face in the same frame as the model");
        check(!mesh.Update(camera with { PanX = 200, Scale = camera.Scale * 3 }, idle),
            "native pan and zoom retain cube geometry when the orientation and bounds are unchanged");
        check(mesh.Update(camera, new("TOP", true, false)) && mesh.Count == (9 + 7) * 6 + topEdges && mesh.Vertices[7] == 1,
            "stationary face hover updates native highlight tiles, opacity and head-on controls");
        check(mesh.Update(camera, new(null, false, true)) && mesh.Count == 6 + topEdges && mesh.Vertices[7] == 1 &&
            mesh.Update(camera, idle) && mesh.Count == 6 + topEdges && mesh.Vertices[7] == .45f,
            "a native cube keeps drag opacity outside and fades on drag release or hover leave");
        var pose = ReadCubePose(out _);
        var target = BuildCubeTargets(pose, true).Single(t => t.Name == "TOP");
        var atlas = CubeAtlas.Load().GetAwaiter().GetResult();
        int topTile = CubeAtlas.FaceTile(CubeFaces.ToList().FindIndex(f => f.Name == "TOP"), true, false);
        int pixel = 4 * ((topTile / CubeAtlas.TilesAcross * CubeAtlas.TilePixels + CubeAtlas.Gutter + 14) * CubeAtlas.Width +
            topTile % CubeAtlas.TilesAcross * CubeAtlas.TilePixels + CubeAtlas.Gutter + 14);
        check(atlas.Pixels.AsSpan(pixel, 4).SequenceEqual(new byte[] { 255, 255, 255, 255 }) &&
            Math.Abs((mesh.Vertices[0] + mesh.Vertices[16] + 2) * camera.Width / 4 - target.Center.X) < .001 &&
            Math.Abs((2 - mesh.Vertices[1] - mesh.Vertices[17]) * camera.Height / 4 - target.Center.Y) < .001,
            "native face texture and projected center match the WPF top-face hit target");
        SetView("ISO");
        camera = CurrentCamera();
        check(mesh.Update(camera, idle) && mesh.Count == 3 * 6 + isoEdges && mesh.Update(camera, new("HOME", true, false)) &&
            mesh.Count == 4 * 6 + isoEdges, "an isometric native frame has three faces and exposes only Home on hover");
        static float FirstEdgePlateau(NativeCubeMesh m) => m.Vertices[(3 * 6 + 2) * 8 + 7];
        mesh.Update(camera, idle, (int)camera.Width, (int)camera.Height);
        check(Math.Abs(FirstEdgePlateau(mesh) - .8 * .45) < 1e-5 &&
            mesh.Update(camera, idle, (int)(1.5 * camera.Width), (int)(1.5 * camera.Height)) &&
            Math.Abs(FirstEdgePlateau(mesh) - .45) < 1e-5 && mesh.Count == 3 * 6 + isoEdges,
            "isometric outlines use nine unique antialiased .8-DIP screen strokes at both 100% and 150% DPI");
        float priorX = mesh.Vertices[0];
        check(mesh.Update(camera with { Width = camera.Width + 200 }, new("HOME", true, false)) && mesh.Vertices[0] > priorX,
            "a resized native viewport anchors its cube to the new right edge in normalized device coordinates");

        _nativeActive = true;
        var firstView = DesiredViewVersion;
        UpdateViewCubeHover(target.Center);
        check(_cubeAreaHovered && DesiredViewVersion == firstView + 1,
            "hover arriving before the first native publication requests the updated appearance");
        var outside = new Point(-1, -1);
        _cubeDragging = true;
        UpdateViewCubeHover(outside);
        var releasedView = DesiredViewVersion;
        double previousOpacity = ViewCubeOpacity;
        _cubeDragging = false;
        UpdateViewCubeHover(outside, ReadCubePose(out _), previousOpacity);
        check(DesiredViewVersion == releasedView + 1 && ViewCubeOpacity == .45,
            "releasing a cube drag outside requests the faded image at a stationary camera");
        UpdateViewCubeHover(outside, ReadCubePose(out _), ViewCubeOpacity);
        check(DesiredViewVersion == releasedView + 1, "an ordinary release outside the cube requests no extra native frame");
        _nativeActive = false;
    }
}
