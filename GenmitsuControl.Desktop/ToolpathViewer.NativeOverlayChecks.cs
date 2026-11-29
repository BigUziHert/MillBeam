using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    // Compare the layers currently held by the native window with a fresh overlay for
    // the displayed camera. Reading the layers directly also works beneath Settings.
    internal bool NativeOverlayMatchesDisplayedCamera()
    {
        if (!_nativeDisplayed || _nativeHost is not { } host) return false;
        byte[] Rasterize(Action<DrawingContext> draw)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) draw(dc);
            int width = (int)Math.Ceiling(ActualWidth), height = (int)Math.Ceiling(ActualHeight);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            byte[] pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }

        var expected = Rasterize(dc =>
        {
            DrawMarker(dc);
            if (_nativePublication?.NativeCube == true) DrawViewportAnnotations(dc);
            else DrawViewportChrome(dc);
        });
        var retained = Rasterize(dc =>
        {
            dc.DrawDrawing(host.Marker.Drawing);
            dc.DrawDrawing(host.Cube.Drawing);
            dc.DrawDrawing(host.Annotations.Drawing);
        });
        return expected.AsSpan().SequenceEqual(retained);
    }
}
