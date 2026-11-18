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
            return checks;
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            viewer.RaiseEvent(new RoutedEventArgs(UnloadedEvent));
        }
    }
}
