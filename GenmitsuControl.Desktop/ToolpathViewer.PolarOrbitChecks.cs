using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    internal static IReadOnlyList<string> ValidateFusionBoxCaptures()
    {
        // November 17 orthographic captures used visible world width as the scale
        // reference. Fusion's viewExtents changes meaning after a fit or box zoom.
        var checks = new List<string>();
        var viewer = new ToolpathViewer { _renderSuspended = true };
        viewer.Measure(new Size(2560, 1202));
        viewer.Arrange(new Rect(0, 0, 2560, 1202));
        var samples = new (string View, Point Offset, Vector Size, double Magnification)[]
        {
            ("TOP", new(100, -200), new(400, 200), 5.4056),
            ("TOP", new(-400, -250), new(150, 400), 2.8527),
            ("TOP", new(-400, 100), new(800, 100), 3.0465),
            ("TOP", new(-150, -150), new(300, 300), 3.7421),
            ("TOP", new(-640, -300), new(1280, 601), 1.7895),
            ("TOP", new(200, 100), new(60, 40), 27.5653),
            ("TOP", new(800, -560), new(400, 200), 5.4056),
            ("ISO", new(100, -200), new(400, 200), 2.9991),
            ("ISO", new(-400, -250), new(150, 400), 2.7640),
            ("ISO", new(-400, 100), new(800, 100), 2.0223),
            ("ISO", new(-150, -150), new(300, 300), 2.9472)
        };
        var center = new Point(1280, 601);
        foreach (var sample in samples)
        {
            viewer.SetView(sample.View);
            viewer.UpdateScale();
            var before = viewer.CurrentCamera();
            var a = new Point(center.X + sample.Offset.X, center.Y + sample.Offset.Y);
            var b = a + sample.Size;
            var midpoint = (a - center) + sample.Size / 2;
            var picked = before.Center + (before.Right * midpoint.X - before.Up * midpoint.Y) / before.Scale;
            viewer.ZoomToBox(a, b);
            var after = viewer.CurrentCamera();
            var projected = after.Project(new AxisPosition(picked.X, picked.Y, picked.Z));
            if (Math.Abs(after.Scale / before.Scale - sample.Magnification) > .00012 || (projected - center).Length > 1e-8)
                throw new InvalidOperationException($"Fusion {sample.View} {sample.Size.X} × {sample.Size.Y} box replay failed.");
            checks.Add($"Fusion {sample.View} box at ({sample.Offset.X}, {sample.Offset.Y}) reproduces its measured {sample.Magnification:F4}× scale and centre");
        }
        viewer.RaiseEvent(new RoutedEventArgs(UnloadedEvent));
        return checks;
    }

    /// <summary>World-space regressions for sideways orbit from a polar view, without hardware.</summary>
    internal static async Task<IReadOnlyList<string>> ValidatePolarOrbitAsync(bool requireGpu = false)
    {
        requireGpu |= Environment.GetEnvironmentVariable("MILLBEAM_REQUIRE_GPU_TESTS") == "1";
        var checks = new List<string>();
        checks.AddRange(ValidateFusionBoxCaptures());
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Polar orbit check failed: " + description);
            checks.Add(description);
            Trace.WriteLine("Polar orbit check passed: " + description);
        }
        static bool SameBasis(ToolpathViewer left, ToolpathViewer right) =>
            (left.CameraDirection - right.CameraDirection).Length < 1e-9
            && (left.CameraRight - right.CameraRight).Length < 1e-9
            && (left.CameraUp - right.CameraUp).Length < 1e-9;
        static bool ValidBasis(ToolpathViewer item) =>
            Math.Abs(item.CameraDirection.Length - 1) < 1e-10
            && Math.Abs(item.CameraRight.Length - 1) < 1e-10
            && Math.Abs(item.CameraUp.Length - 1) < 1e-10
            && (Vector3D.CrossProduct(item.CameraRight, item.CameraUp) - item.CameraDirection).Length < 1e-10;
        static void Release(ToolpathViewer item)
        {
            item.EndPointerOrbit();
            item.UpdateLayout();
            item.RaiseEvent(new RoutedEventArgs(UnloadedEvent));
            item._programRenderCancellation.Dispose();
            item._viewRenderCancellation?.Dispose();
            item._viewRenderCancellation = null;
        }

        // Captured native Fusion camera bases validate the controller independently.
        // Translate native input by the fitted sphere-center offset: MillBeam's sphere
        // uses the supplied projected pivot in the captured camera.
        var topBasis = new OrbitOrientation(new(0, 0, 1), new(1, 0, 0), new(0, 1, 0));
        var fusionSamples = new (string Name, Point Start, Point End, Vector3D Direction, Vector3D Up)[]
        {
            ("controlled-top-center-horizontal-100", new(600, 216), new(700, 216),
                new(-0.45043335631177378, 0.0060184826945515737, 0.89278976774365304), new(0.021114102418499349, 0.99976941534410491, 0.0039129044925253018)),
            ("controlled-top-center-horizontal-25", new(600, 216), new(625, 216),
                new(-0.11633979067360366, -0.00035259103178800639, 0.99320940832514593), new(0.0051775332162864998, 0.99998613426820704, 0.00096146821147621549)),
            ("controlled-top-center-horizontal-150", new(600, 216), new(750, 216),
                new(-0.65927155680137206, 0.017386775569141484, 0.75170387416056572), new(0.033405005300577766, 0.99942278426394671, 0.0061809315616135792)),
            ("controlled-top-upper-horizontal-100", new(600, 116), new(700, 116),
                new(-0.4062021210840509, -0.052442004776693599, 0.91227719085912662), new(-0.19579617830850185, 0.98015966914403974, -0.030836334789208122)),
            ("controlled-top-lower-horizontal-100", new(600, 316), new(700, 316),
                new(-0.38298852775889747, 0.061722494835312246, 0.92168873337823598), new(0.23802581517534613, 0.97066689058058309, 0.033904259920170675)),
            ("controlled-top-center-horizontal-300", new(600, 216), new(900, 216),
                new(-0.98673909874114452, 0.062251466673212068, 0.14990232123802508), new(0.066297238007941628, 0.99755425392039776, 0.022140160745523031)),
            ("controlled-top-center-horizontal-220", new(600, 216), new(820, 216),
                new(-0.90388717141772335, 0.045216624481962481, 0.42537446822408659), new(0.055346426704994289, 0.99840123238701017, 0.01147833694783839)),
        };
        foreach (var sample in fusionSamples)
        {
            var offset = new Vector(600 - 639.42212583, 216.5 - 206.26591151);
            var actual = TrackballOrbit(topBasis, sample.Start + offset, sample.End + offset, 1200, 433);
            Check((actual.Direction - sample.Direction).Length < 1e-9 && (actual.Up - sample.Up).Length < 1e-9,
                "Fusion native " + sample.Name + " camera basis matches including off-center roll and the outer hyperbola");
        }
        var reference = new ToolpathViewer();
        reference.Measure(new Size(1000, 700));
        reference.Arrange(new Rect(0, 0, 1000, 700));
        try
        {
            Check(GetGesture(MouseButton.Middle, ModifierKeys.None) == Gesture.Orbit
                && GetGesture(MouseButton.Middle, ModifierKeys.Shift) == Gesture.Pan
                && GetGesture(MouseButton.Left, ModifierKeys.None) == Gesture.Orbit
                && GetGesture(MouseButton.Right, ModifierKeys.None) == Gesture.Pan
                && GetGesture(MouseButton.Middle, ModifierKeys.Shift | ModifierKeys.Control) == Gesture.ZoomBox
                && GetGesture(MouseButton.Middle, ModifierKeys.Control) == Gesture.None,
                "plain, modified and unsupported mouse chords use their respective navigation bindings");

            reference.SetView("TOP");
            reference.UpdateScale();
            var camera = reference.CurrentCamera();
            var box = new Rect(180, 200, 400, 200);
            var boxMid = new Point(box.X + box.Width / 2, box.Y + box.Height / 2);
            var worldMid = camera.Center + camera.Right * ((boxMid.X - 500) / camera.Scale)
                - camera.Up * ((boxMid.Y - 350) / camera.Scale);
            reference.ZoomToBox(box.TopLeft, box.BottomRight);
            double padding = .05 * Math.Sqrt(400 * 400 + 200 * 200);
            double zoomRatio = Math.Min(1000 / (400 + padding), 700 / (200 + padding));
            Check(Math.Abs(reference._scale / camera.Scale - zoomRatio) < 1e-10
                && (reference.CurrentCamera().Center - worldMid).Length < 1e-10,
                "a box fit centres the selected rectangle and uses the diagonal-padded world bounds");
            var top = reference._orbitOrientation;
            foreach (var button in new[] { MouseButton.Left, MouseButton.Middle, MouseButton.Right })
            {
                reference.SetView("TOP");
                var gesture = GetGesture(button, ModifierKeys.Shift | ModifierKeys.Alt);
                reference.RotateAboutScreenAxis(gesture, -700 / 8d);
                var result = reference._orbitOrientation;
                bool quarterTurn = button switch
                {
                    MouseButton.Left => (result.Direction + top.Up).Length < 1e-10,
                    MouseButton.Middle => (result.Direction - top.Right).Length < 1e-10,
                    _ => (result.Right - top.Up).Length < 1e-10
                };
                Check(quarterTurn && ValidBasis(reference), $"{button} constrained upward drag turns 90 degrees in one eighth of a viewport height");
            }

            reference.SetView("TOP");
            reference.UpdateScale();
            var scale = reference._scale;
            reference.ReverseZoomDirection = true;
            reference.ZoomWheel(120, new Point(500, 350));
            Check(Math.Abs(reference._scale * .9 - scale) < 1e-9, "reversed wheel zoom increases scale on forward scroll");
            reference.ReverseZoomDirection = false;

            foreach (string pole in new[] { "TOP", "BOTTOM" })
            foreach (double zoom in new[] { 1d, 25d })
            foreach (int sign in new[] { -1, 1 })
            foreach (double roll in new[] { 0d, -Math.PI / 2, Math.PI / 2 })
            {
                reference.SetView(pole);
                reference._zoom = zoom;
                reference.RollCamera(roll);
                var direction = reference.CameraDirection;
                var right = reference.CameraRight;
                var up = reference.CameraUp;
                const int steps = 24;
                double stepAngle = sign * Math.PI * 2 / steps;
                bool exact = true;
                for (int step = 1; step <= steps; step++)
                {
                    var previous = reference.CameraDirection;
                    reference.BeginPointerOrbit();
                    reference.OrbitPointer(350 * Math.Sin(stepAngle), 0);
                    reference._detailTimer.Stop();
                    double angle = step * stepAngle;
                    var expectedDirection = direction * Math.Cos(angle) - right * Math.Sin(angle);
                    var expectedRight = right * Math.Cos(angle) + direction * Math.Sin(angle);
                    exact &= (reference.CameraDirection - expectedDirection).Length < 1e-9
                        && (reference.CameraRight - expectedRight).Length < 1e-9
                        && Math.Abs(Vector3D.AngleBetween(previous, reference.CameraDirection)
                            - Math.Abs(stepAngle) * 180 / Math.PI) < 1e-8
                        && ValidBasis(reference);
                    reference.EndPointerOrbit();
                }
                Check(exact && (reference.CameraDirection - direction).Length < 1e-9
                    && (reference.CameraRight - right).Length < 1e-9 && (reference.CameraUp - up).Length < 1e-9,
                    $"{pole} horizontal {(sign < 0 ? "left" : "right")} orbit at {zoom}x and roll {roll:F3} advances every re-grab and completes 360 degrees with Fusion viewport gain");
                reference.OrbitPointer(94, -45);
                reference.OrbitPointer(-94, 45);
                reference.EndPointerOrbit();
                Check((reference.CameraDirection - direction).Length < 1e-9
                    && (reference.CameraRight - right).Length < 1e-9 && (reference.CameraUp - up).Length < 1e-9,
                    $"{pole} mixed motion reverses exactly after a full sideways turn at {zoom}x with roll {roll:F3}");
            }
            reference.SetView("ISO");
            var ordinaryDirection = reference.CameraDirection;
            var ordinaryRight = reference.CameraRight;
            const double ordinaryYaw = .23;
            reference.OrbitCamera(ordinaryYaw, 0);
            var expectedOrdinary = ordinaryDirection * Math.Cos(ordinaryYaw) - ordinaryRight * Math.Sin(ordinaryYaw);
            Check((reference.CameraDirection - expectedOrdinary).Length < 1e-10,
                "keyboard orbit follows the displayed screen axes after an aligned view");

            var start = new Point(340, 280);
            reference.SetView("ISO");
            var original = reference._orbitOrientation;
            reference.BeginPointerOrbit(start);
            reference.OrbitPointer(290, 170);
            var direct = reference._orbitOrientation;
            reference.OrbitPointer(-210, -260);
            reference.OrbitPointer(-80, 90);
            Check((reference.CameraUp - original.Up).Length > .01 && ValidBasis(reference),
                "a closed pointer loop accumulates the measured trackball roll");
            reference.EndPointerOrbit();
            reference.SetView("ISO");
            reference.BeginPointerOrbit(start);
            reference.OrbitPointer(200, 0);
            reference.OrbitPointer(90, 170);
            Check((reference.CameraUp - direct.Up).Length > .01 && ValidBasis(reference),
                "the same pointer endpoints with a different path yield a different roll");
            reference.EndPointerOrbit();

            reference.SetView("TOP");
            reference.UpdateScale();
            double beforeResize = reference._scale;
            reference.BeginPointerOrbit(new Point(500, 350));
            reference.Measure(new Size(1400, 900));
            reference.Arrange(new Rect(0, 0, 1400, 900));
            reference.UpdateScale();
            Check(reference._scale == beforeResize, "resizing preserves pixels per millimetre");
            reference.OrbitPointer(350 * Math.Sin(.2), 0);
            Check((reference.CameraDirection - new Vector3D(-Math.Sin(.2), 0, Math.Cos(.2))).Length < 1e-10,
                "resizing during an active grab retains its original sphere and avoids a camera jump");
            reference.EndPointerOrbit();
        }
        finally { Release(reference); }

        var viewer = new ToolpathViewer();
        var window = new Window
        {
            Title = "MillBeam polar orbit checks (offline)", Content = viewer,
            Width = 1000, Height = 700, ShowInTaskbar = false, ShowActivated = false
        };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Loaded += (_, _) => loaded.TrySetResult();
        window.Show();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

        DrawingGroup DrawScene()
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen()) viewer.OnRender(context);
            return visual.Drawing;
        }
        async Task Ready()
        {
            window.UpdateLayout();
            var timer = Stopwatch.StartNew();
            while (viewer.RenderPending)
            {
                viewer.UpdateScale();
                viewer.RequestPathRender();
                await viewer._renderTask.WaitAsync(TimeSpan.FromSeconds(10));
                if (timer.Elapsed > TimeSpan.FromSeconds(10))
                    throw new TimeoutException("The polar orbit viewer did not publish its latest camera.");
                if (viewer.RenderPending) await Task.Delay(1);
            }
            DrawScene();
        }
        void CheckScene(string description)
        {
            viewer.SetToolPosition(viewer.OrbitCenter);
            var drawing = DrawScene();
            var camera = viewer.GetDisplayedCamera();
            var published = viewer.GetPublishedPathCamera();
            var center = new Point(viewer.ActualWidth / 2 + viewer._pan.X, viewer.ActualHeight / 2 + viewer._pan.Y);
            var marker = Descendants(drawing).OfType<GeometryDrawing>()
                .FirstOrDefault(item => item.Geometry is EllipseGeometry { RadiusX: 6, RadiusY: 6 });
            Check(published.HasValue && SameProjection(camera, published.Value)
                && SameProjection(viewer.CurrentCamera(), camera)
                && (camera.Project(viewer.OrbitCenter) - center).Length < 1e-7
                && marker?.Geometry is EllipseGeometry ellipse && (ellipse.Center - center).Length < 1e-7
                && viewer._gridCacheKey?.Camera == camera && viewer.GetDisplayedGridLines().Count > 0,
                description + ": the projected pivot, displayed marker, grid and published path share one camera");
        }

        try
        {
            var program = await Task.Run(() =>
            {
                var text = new StringBuilder("G21G90\nG1F1200\n");
                for (int row = 0; row < 200; row++)
                for (int point = 0; point < 250; point++)
                {
                    double x = -50 + (row % 2 == 0 ? point : 249 - point) * .4;
                    text.Append(CultureInfo.InvariantCulture,
                        $"G1X{x:F4}Y{row * .4 - 40:F4}Z{Math.Sin(point * .07) * 2:F4}\n");
                }
                return GCodeParser.Parse(text.ToString(), "polar-orbit-generated-50000-cuts.nc");
            });
            viewer.SetProgram(program);
            viewer.SetView("TOP");
            await Ready();
            Check(program.Segments.Count == 50_000 && (!requireGpu || viewer.UsesGpuRendering),
                "the 50,000-cut offline fixture publishes on the required rendering backend");
            bool usesGpu = viewer.UsesGpuRendering;
            object? renderer = viewer._gpuRenderer;

            foreach (string pole in new[] { "TOP", "BOTTOM" })
            foreach (double zoom in new[] { 1d, 25d })
            {
                viewer.SetView(pole);
                viewer.ZoomInteractive(zoom);
                await Ready();
                viewer.BeginPointerOrbit();
                await Ready();
                var pivot = viewer.OrbitCenter;
                var direction = viewer.CameraDirection;
                var right = viewer.CameraRight;
                const int steps = 16;
                bool continuous = true;
                for (int step = 1; step <= steps; step++)
                {
                    viewer.OrbitInteractive(Math.PI * 2 / steps, 0);
                    viewer._detailTimer.Stop();
                    await Ready();
                    double angle = step * Math.PI * 2 / steps;
                    continuous &= (viewer.CameraDirection - (direction * Math.Cos(angle) - right * Math.Sin(angle))).Length < 1e-9
                        && viewer.OrbitCenter == pivot && viewer.UsesGpuRendering == usesGpu
                        && (!usesGpu || ReferenceEquals(renderer, viewer._gpuRenderer))
                        && viewer.RenderIsInteractive && !viewer.RenderPending;
                }
                Check(continuous, $"displayed {pole} horizontal orbit completes every step through 360 degrees at {zoom}x while holding the selected pivot");
                CheckScene($"moving {pole} sideways orbit at {zoom}x");
                viewer.EndPointerOrbit();
                await Ready();
            }

            var sequences = new (string View, string Name, (double Horizontal, double Vertical)[] Deltas)[]
            {
                ("TOP", "horizontal then vertical", new[] { (60d, 0d), (0d, 38d) }),
                ("TOP", "vertical then horizontal", new[] { (0d, 38d), (60d, 0d) }),
                ("BOTTOM", "horizontal then vertical", new[] { (-60d, 0d), (0d, -38d) }),
                ("BOTTOM", "vertical then horizontal", new[] { (0d, -38d), (-60d, 0d) }),
                ("FRONT", "large upward drag then horizontal", new[] { (0d, 400d), (60d, 0d), (0d, 38d) }),
                ("FRONT", "large downward drag then horizontal", new[] { (0d, -400d), (-60d, 0d), (0d, -38d) }),
                ("TOP", "opposing vertical grabs then horizontal", new[] { (0d, 40d), (0d, -40d), (60d, 0d) })
            };
            foreach (var sequence in sequences)
            foreach (double zoom in new[] { 3d, 25d })
            {
                var immediate = new ToolpathViewer();
                immediate.Measure(new Size(viewer.ActualWidth, viewer.ActualHeight));
                immediate.Arrange(new Rect(0, 0, viewer.ActualWidth, viewer.ActualHeight));
                try
                {
                    immediate.SetView(sequence.View);
                    immediate._zoom = zoom;
                    viewer.SetView(sequence.View);
                    viewer.ZoomInteractive(zoom);
                    await Ready();
                    viewer.PanInteractive(7, -3);
                    var oldDirection = viewer.CameraDirection;
                    var oldPath = viewer.GetPublishedPathCamera();
                    for (int index = 0; index < sequence.Deltas.Length; index++)
                    {
                        var delta = sequence.Deltas[index];
                        immediate.OrbitPointer(delta.Horizontal, delta.Vertical);
                        viewer.OrbitPointer(delta.Horizontal, delta.Vertical);
                        // The second event starts a fresh drag while the same source-depth
                        // query is outstanding. No dispatcher yield can finish it here.
                        if (index == 0) { viewer.EndPointerOrbit(); immediate.EndPointerOrbit(); }
                    }
                    Check(viewer.OrbitFocusPending && viewer.CameraDirection != oldDirection
                        && viewer.GetPublishedPathCamera() == oldPath,
                        $"{sequence.View} {sequence.Name} at {zoom}x applies the desired orientation before asynchronous focus completes");
                    viewer.EndPointerOrbit();
                    await Ready();
                    Check(SameBasis(viewer, immediate) && !viewer.OrbitFocusPending && ValidBasis(viewer),
                        $"{sequence.View} {sequence.Name} at {zoom}x has identical ordered motion with immediate or delayed focus across release and re-drag");
                    CheckScene($"resolved {sequence.View} {sequence.Name} at {zoom}x");
                }
                finally { Release(immediate); }
            }

            var zoomReference = new ToolpathViewer();
            zoomReference.Measure(new Size(viewer.ActualWidth, viewer.ActualHeight));
            zoomReference.Arrange(new Rect(0, 0, viewer.ActualWidth, viewer.ActualHeight));
            try
            {
                zoomReference.SetView("TOP");
                zoomReference.ZoomInteractive(3);
                viewer.SetView("TOP");
                viewer.ZoomInteractive(3);
                await Ready();
                viewer.PanInteractive(5, -2);
                viewer.OrbitPointer(100, 0);
                zoomReference.OrbitPointer(100, 0);
                var staleToken = viewer._orbitFocusCancellation!.Token;
                viewer.ZoomInteractive(1.5);
                zoomReference.ZoomInteractive(1.5);
                viewer.RequestPathRender();
                viewer.OrbitPointer(0, 20);
                zoomReference.OrbitPointer(0, 20);
                Check(!staleToken.IsCancellationRequested && viewer.OrbitFocusPending,
                    "zoom while picking preserves the original grab depth query");
                viewer.EndPointerOrbit();
                await Ready();
                Check(SameBasis(viewer, zoomReference) && viewer.ZoomFactor == 4.5,
                    "asynchronous focus retains the complete pointer grab and zoom-independent trackball response");
                CheckScene("polar focus replaced by zoom");
            }
            finally { Release(zoomReference); }

            viewer.SetView("TOP");
            await Ready();
            viewer.OrbitPointer(110, 35);
            viewer.EndPointerOrbit();
            await Ready();
            var beforeZoom = viewer.CurrentCamera();
            var anchor = new Point(viewer.ActualWidth * .31, viewer.ActualHeight * .63);
            var beneathCursor = beforeZoom.Center
                + beforeZoom.Right * ((anchor.X - beforeZoom.Width / 2) / beforeZoom.Scale)
                - beforeZoom.Up * ((anchor.Y - beforeZoom.Height / 2) / beforeZoom.Scale)
                + viewer.CameraDirection * 3;
            var anchorPoint = new AxisPosition(beneathCursor.X, beneathCursor.Y, beneathCursor.Z);
            viewer.ZoomInteractive(2, anchor);
            Check((viewer.CurrentCamera().Project(anchorPoint) - anchor).Length < 1e-7,
                "cursor-centered zoom preserves the entire cursor ray after a polar sideways orbit");
            await Ready();
            viewer.PanInteractive(21, -13);
            viewer.BeginPointerOrbit();
            await Ready();
            var newPivot = viewer.OrbitCenter;
            viewer.OrbitPointer(17, -9);
            viewer._detailTimer.Stop();
            await Ready();
            Check(viewer.OrbitCenter == newPivot, "pan and cursor zoom followed by polar re-drag keep the newly selected focus fixed");
            CheckScene("pan and cursor zoom followed by polar re-drag");
            viewer.EndPointerOrbit();
            await Ready();
        }
        finally
        {
            viewer.SetProgram(null);
            window.Close();
        }
        return checks;

        static IEnumerable<Drawing> Descendants(Drawing drawing)
        {
            yield return drawing;
            if (drawing is DrawingGroup group)
                foreach (var child in group.Children)
                foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
