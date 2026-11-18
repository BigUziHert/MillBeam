using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    // Compare the actual WPF fill with independently rasterized world-grid
    // lines. Checking the line list alone cannot detect a missing/reversed tile.
    internal static IReadOnlyList<string> ValidateGridPixels()
    {
        const int width = 620, height = 380;
        var viewer = new ToolpathViewer { _renderSuspended = true, _gpuUnavailable = true };
        viewer.Measure(new Size(width, height));
        viewer.Arrange(new Rect(0, 0, width, height));
        var results = new List<string>();
        foreach (string view in new[] { "TOP", "ISO", "FRONT", "RIGHT" })
        {
            viewer.SetView(view);
            foreach (bool inches in new[] { false, true })
            {
                viewer.DisplayInches = inches;
                var camera = viewer.CurrentCamera() with
                {
                    Scale = inches ? 3.25 : 1.67,
                    PanX = inches ? 1_000_005.2 : 31.25, PanY = inches ? -999_991.6 : -23.4
                };
                byte[] actual = Raster(dc => viewer.DrawGrid(dc, camera));
                var lines = viewer.GetDisplayedGridLines();
                byte[] expected = Raster(dc =>
                {
                    foreach (var line in lines)
                    {
                        byte alpha = line.IsAxis ? byte.MaxValue : (byte)(255 * line.OpacityLevel / 16);
                        var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, 191, 210, 224)), 1);
                        var start = line.Start;
                        var end = line.End;
                        if (Math.Abs(start.X - end.X) < 1e-8) start.X = end.X = Math.Floor(start.X) + .5;
                        if (Math.Abs(start.Y - end.Y) < 1e-8) start.Y = end.Y = Math.Floor(start.Y) + .5;
                        dc.DrawLine(pen, start, end);
                    }
                });
                long actualInk = 0, expectedInk = 0, missed = 0, extra = 0;
                for (int y = 1; y < height - 1; y++)
                for (int x = 1; x < width - 1; x++)
                {
                    int index = (y * width + x) * 4 + 3;
                    actualInk += actual[index];
                    expectedInk += expected[index];
                    if (expected[index] > 24 && NearbyPeak(actual, index) < expected[index] * .4) missed += expected[index];
                    if (actual[index] > 24 && NearbyPeak(expected, index) < actual[index] * .4) extra += actual[index];
                }
                double ratio = (double)actualInk / expectedInk;
                if (expectedInk == 0 || ratio is < .8 or > 1.2 || missed > expectedInk * .01 || extra > actualInk * .01)
                    throw new InvalidOperationException($"Grid pixel coverage failed for {view}, inches={inches}: intensity {ratio:F3}, missing {missed}/{expectedInk}, extra {extra}/{actualInk}.");
                results.Add($"Grid pixels cover the projected {view} lines at {(inches ? "inch spacing after a large pan" : "metric spacing")} (integrated opacity {ratio:F3} of reference).");
            }
        }
        return results;

        static byte NearbyPeak(byte[] pixels, int index)
        {
            byte peak = 0;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                peak = Math.Max(peak, pixels[index + (dy * width + dx) * 4]);
            return peak;
        }

        static byte[] Raster(Action<DrawingContext> draw)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) draw(dc);
            var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            image.Render(visual);
            var pixels = new byte[width * height * 4];
            image.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }
    }
}
