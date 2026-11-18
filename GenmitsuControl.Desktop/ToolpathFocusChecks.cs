using System.Windows;
using System.Windows.Media.Media3D;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    internal static async Task<IReadOnlyList<string>> ValidateFocusQueriesAsync()
    {
        var checks = new List<string>();
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Focus query check failed: " + message);
            checks.Add(message);
        }
        var program = GCodeParser.Parse("G21G90\nG0X-10Z-4\nG1X10F100\nG0X-10Z6\nG1X10", "focus-check.nc");
        var request = new Request(program, default, new Vector3D(1, 0, 0), new Vector3D(0, 1, 0),
            10, 0, 0, 1000, 700, true, CancellationToken.None, CancellationToken.None);
        using var worker = new ToolpathRenderWorker();
        var cold = await worker.FocusAsync(request);
        Check(cold.Position == new Vector3D(0, 0, 6) && cold.Distance == 0 && worker._cachedProgram is null,
            "a cold focus-only query selects the exact frontmost cut without constructing display caches");
        var frame = await worker.RenderAsync(request);
        var warm = await worker.FocusAsync(request);
        Check(warm == cold && warm.Position == frame.CenterFocus && warm.Distance == frame.CenterFocusDistance,
            "focus-only and raster-frame queries return identical unsimplified-source depth and distance");
        var blank = await worker.FocusAsync(request with { PanY = 100 });
        Check(blank.Position is null && !blank.NoVisibleCuts && double.IsPositiveInfinity(blank.Distance),
            "focus-only queries preserve the 24-pixel empty-space fallback");

        var separated = GCodeParser.Parse("G21G90\nG0X-150Y15\nG1X-140F100\nG0X140\nG1X150", "two-separated-cuts.nc");
        var crossing = GCodeParser.Parse("G21G90\nG0X-150Y15\nG1X150F100", "crossing-cut.nc");
        foreach (var fixture in new[] { separated, crossing })
        {
            var view = request with { Program = fixture };
            var result = await worker.FocusAsync(view);
            var builder = new FocusIndexBuilder(fixture, CancellationToken.None);
            foreach (var segment in fixture.Segments) builder.AddSegment(segment);
            var visible = builder.Complete().HasVisibleCut(view);
            Check(result.Position is null && result.NoVisibleCuts == (fixture == separated) && visible == (fixture == crossing),
                fixture == separated ? "offscreen cuts select the model pivot even with a rapid crossing their enclosing box"
                    : "a cut crossing the viewport away from its centre keeps the current depth with both endpoints offscreen");
        }

        // Force a stale spatial index that would reject the next program's centered cut.
        worker._sourceBlocks = BuildSourceBlocks(program.Segments, CancellationToken.None);
        var replacement = GCodeParser.Parse("G21G90\nG0X990Z20\nG1X1010F100", "replacement-focus-check.nc");
        var different = await worker.FocusAsync(request with { Program = replacement, Center = new Vector3D(1000, 0, 0) });
        Check(different.Position == new Vector3D(1000, 0, 20),
            "focus queries never reuse another program's source-block index");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        bool canceled = false;
        try { await worker.FocusAsync(request with { Cancellation = cancellation.Token }); }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled, "obsolete focus work observes view cancellation");
        canceled = false;
        try { await worker.FocusAsync(request with { ProgramCancellation = cancellation.Token }); }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled, "obsolete focus work observes program cancellation");
        worker.Dispose();
        canceled = false;
        try { await worker.FocusAsync(request); }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled, "an unloaded worker completes new focus work as canceled");
        return checks;
    }
}

public sealed partial class ToolpathViewer
{
    // Independent closed-form reference for small drags from the trackball center.
    // This covers scheduling, composition of re-drags and zoom invariance; the
    // separate camera checks cover measured off-center and hyperbolic motion.
    internal static (Vector3D Direction, Vector3D Right, Vector3D Up) CenteredOrbitForChecks(
        (Vector3D Direction, Vector3D Right, Vector3D Up) basis, double dx, double dy, double width, double height)
    {
        double radius = Math.Floor(Math.Min(width, height) / 2);
        double x = dx / radius, y = -dy / radius, z = Math.Sqrt(1 - x * x - y * y);
        double denominator = 1 + z;
        return (-x * basis.Right - y * basis.Up + z * basis.Direction,
            (1 - x * x / denominator) * basis.Right - x * y / denominator * basis.Up + x * basis.Direction,
            -x * y / denominator * basis.Right + (1 - y * y / denominator) * basis.Up + y * basis.Direction);
    }

    internal static (Vector3D Direction, Vector3D Right, Vector3D Up) CenteredOrbitForChecks(
        ToolpathViewer viewer, double dx, double dy) => CenteredOrbitForChecks(
            (viewer.CameraDirection, viewer.CameraRight, viewer.CameraUp), dx, dy, viewer.ActualWidth, viewer.ActualHeight);

    internal static bool MatchesOrbitForChecks(ToolpathViewer viewer,
        (Vector3D Direction, Vector3D Right, Vector3D Up) expected) =>
        (viewer.CameraDirection - expected.Direction).Length < 1e-9
        && (viewer.CameraRight - expected.Right).Length < 1e-9
        && (viewer.CameraUp - expected.Up).Length < 1e-9;

    internal static async Task<IReadOnlyList<string>> ValidateFocusSchedulingAsync()
    {
        var checks = new List<string>();
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Orbit scheduling check failed: " + message);
            checks.Add(message);
        }
        var viewer = new ToolpathViewer();
        viewer.Measure(new Size(1000, 700));
        viewer.Arrange(new Rect(0, 0, 1000, 700));
        var program = GCodeParser.Parse("G21G90\nG0X-100Z-4\nG1X100F100\nG0X-100Z6\nG1X100", "orbit-focus-check.nc");
        try
        {
            viewer.SetProgram(program);
            viewer.SetView("TOP");
            await viewer.WaitForRenderAsync();
            viewer.PanInteractive(30, 0);
            var fittedCenter = new AxisPosition(0, 0, 1);
            var fittedScreen = viewer.CurrentCamera().Project(fittedCenter);
            viewer.BeginPointerOrbit();
            viewer.OrbitPointer(25, 12);
            Check(!viewer.OrbitFocusPending && viewer.OrbitCenter == fittedCenter
                && (viewer.CurrentCamera().Project(fittedCenter) - fittedScreen).Length < 1e-8,
                "orbiting a panned fitted job keeps its bounding-box centre fixed on screen");
            viewer.EndPointerOrbit();
            viewer.SetView("TOP");
            viewer.ZoomInteractive(3);
            await viewer.WaitForRenderAsync();
            var published = viewer._pathFrame;
            var publishedCamera = viewer._pathCamera;
            long version = viewer.RequestedRenderVersion;
            viewer.PanInteractive(30, 0);
            var expected = CenteredOrbitForChecks(viewer, 18, 8);
            expected = CenteredOrbitForChecks(expected, 4, -2, viewer.ActualWidth, viewer.ActualHeight);
            viewer.OrbitPointer(18, 8);
            viewer.EndPointerOrbit();
            viewer.OrbitPointer(4, -2);
            viewer.EndPointerOrbit();
            Check(viewer.OrbitFocusPending && viewer.RequestedRenderVersion == version
                && ReferenceEquals(viewer._pathFrame, published) && viewer._pathCamera == publishedCamera,
                "pan-then-orbit queries focus without requesting or publishing an intermediate bitmap");
            await viewer.WaitForRenderAsync();
            Check(!viewer.OrbitFocusPending && !viewer.RenderPending && viewer.RequestedRenderVersion > version
                && MatchesOrbitForChecks(viewer, expected)
                && Math.Abs(viewer.OrbitCenter.Z - 6) < 1e-9,
                "release and re-drag preserve all pending motion exactly once and publish the corrected camera");
            Check(viewer._pathCamera is { } path && SameProjection(viewer.CurrentCamera(), path)
                && (path.Project(viewer.OrbitCenter) - new Point(500, 350)).Length < 1e-6,
                "focus resolution retains a centered pivot and matching published path camera");

            viewer.SetView("TOP");
            await viewer.WaitForRenderAsync();
            viewer.ZoomInteractive(3);
            expected = CenteredOrbitForChecks(viewer, 10, 0);
            viewer.OrbitPointer(10, 0);
            var staleCameraToken = viewer._orbitFocusCancellation!.Token;
            viewer.ZoomInteractive(1.5);
            viewer.RequestPathRender();
            Check(!staleCameraToken.IsCancellationRequested && viewer.OrbitFocusPending,
                "a zoom during pending focus retains the original gesture query");
            viewer.EndPointerOrbit();
            await viewer.WaitForRenderAsync();
            Check(!viewer.OrbitFocusPending && !viewer.RenderPending && viewer.ZoomFactor == 4.5
                && MatchesOrbitForChecks(viewer, expected),
                "the depth correction preserves the applied trackball motion independently of zoom");

            viewer.SetView("TOP");
            await viewer.WaitForRenderAsync();
            viewer.PanInteractive(0, 1000);
            viewer.OrbitPointer(12, 0);
            double emptyDepth = viewer.OrbitCenter.Z;
            viewer.EndPointerOrbit();
            await viewer.WaitForRenderAsync();
            Check(Math.Abs(viewer.OrbitCenter.Z - emptyDepth) < 1e-9,
                "an orbit over empty space keeps the previous focus depth");

            viewer.SetView("TOP");
            await viewer.WaitForRenderAsync();
            viewer.ZoomInteractive(3);
            viewer.PanInteractive(20, 0);
            viewer.OrbitPointer(40, 20);
            var beforePanSwitch = viewer.CameraDirection;
            viewer.ResetPointerOrbit();
            await viewer.WaitForRenderAsync();
            Check(!viewer.OrbitFocusPending && !viewer.RenderPending && viewer.CameraDirection == beforePanSwitch
                && viewer._pathCamera is { } resetPath && SameProjection(viewer.CurrentCamera(), resetPath),
                "switching to pan before further movement cancels orbit but still renders the desired view");

            viewer.SetView("FRONT");
            await viewer.WaitForRenderAsync();
            viewer.ZoomInteractive(3);
            viewer.PanInteractive(20, 0);
            viewer.OrbitPointer(40, 20);
            var staleFitTask = viewer._focusTask;
            var beforeFit = viewer.CameraDirection;
            viewer.Fit();
            await viewer.WaitForRenderAsync();
            await staleFitTask;
            Check(!viewer.OrbitFocusPending && !viewer.RenderPending && viewer.CameraDirection == beforeFit,
                "fit cancels pending depth and prevents a late gesture from rotating the reset view");

            viewer.ZoomInteractive(3);
            viewer.OrbitPointer(40, 20);
            var staleProgramTask = viewer._focusTask;
            var beforeProgram = viewer.CameraDirection;
            var replacement = GCodeParser.Parse("G21G90\nG0X100Z20\nG1X120F100", "new-orbit-focus-check.nc");
            viewer.SetProgram(replacement);
            await viewer.WaitForRenderAsync();
            await staleProgramTask;
            Check(!viewer.OrbitFocusPending && !viewer.RenderPending && viewer.CameraDirection == beforeProgram
                && viewer.OrbitCenter == new AxisPosition(60, 0, 10),
                "program replacement rejects old depth and queued orbit motion");

            viewer.SetProgram(GCodeParser.Parse("G21G90\nG0X-150Y15\nG1X-140F100\nG0X140\nG1X150", "separated-pivot-check.nc"));
            viewer.SetView("TOP");
            viewer.ZoomInteractive(12);
            viewer.PanInteractive(80, -20);
            await viewer.WaitForRenderAsync();
            viewer.OrbitPointer(25, 15);
            var duringSelection = viewer.CurrentCamera();
            var modelCenter = new AxisPosition(0, 7.5, 0);
            var projectedBefore = duringSelection.Project(modelCenter);
            await viewer._focusTask;
            Check(viewer.OrbitCenter == modelCenter && (viewer.CurrentCamera().Project(modelCenter) - projectedBefore).Length < 1e-9
                && (viewer._orbitTrackballCenter - projectedBefore).Length < 1e-9,
                "an empty viewport between separated cuts adopts their off-centre model pivot without shifting the in-flight image");
            viewer.EndPointerOrbit();

            viewer.ZoomInteractive(3);
            viewer.OrbitPointer(40, 20);
            var staleUnloadTask = viewer._focusTask;
            var beforeUnload = viewer.CameraDirection;
            viewer.RaiseEvent(new RoutedEventArgs(UnloadedEvent));
            await viewer.WaitForRenderAsync();
            await staleUnloadTask;
            Check(!viewer.OrbitFocusPending && !viewer.RenderPending && viewer.CameraDirection == beforeUnload,
                "unloading cancels focus and prevents late publication or rotation");
        }
        finally
        {
            viewer.RaiseEvent(new RoutedEventArgs(UnloadedEvent));
            viewer._programRenderCancellation.Dispose();
            viewer._viewRenderCancellation?.Dispose();
        }
        return checks;
    }
}
