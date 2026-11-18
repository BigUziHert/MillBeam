using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    /// <summary>Checks retained text against direct WPF text drawing, including rotated labels.</summary>
    internal static IReadOnlyList<string> ValidateTextDrawingCache()
    {
        var checks = new List<string>();
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Text drawing check failed: " + message);
            checks.Add(message);
        }
        var viewer = new ToolpathViewer();
        var culture = CultureInfo.GetCultureInfo("en-US");
        var baseKey = new TextDrawingKey("TOP", 13, InkBrush, FontWeights.SemiBold, 1, culture, true);
        var first = viewer.GetTextDrawing(baseKey);
        Check(ReferenceEquals(first, viewer.GetTextDrawing(baseKey)) && first.Drawing.IsFrozen,
            "unchanged overlay text reuses its frozen glyph drawing");
        foreach (var key in new[]
        {
            baseKey with { Text = "BOTTOM" }, baseKey with { Size = 12 },
            baseKey with { Brush = MutedBrush }, baseKey with { Weight = FontWeights.Normal },
            baseKey with { PixelsPerDip = 1.5 }, baseKey with { Culture = CultureInfo.GetCultureInfo("ar-SA") },
            baseKey with { Centered = false }
        })
            Check(!ReferenceEquals(first, viewer.GetTextDrawing(key)), "changed text formatting selects a distinct retained drawing: " + key);

        byte[] Render(TextDrawingKey key, Matrix transform, bool retained)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(BackgroundBrush, null, new Rect(0, 0, 360, 200));
                dc.PushTransform(new MatrixTransform(transform));
                var position = new Point(16.25, 13.75);
                if (retained)
                {
                    var text = viewer.GetTextDrawing(key);
                    if (key.Centered) dc.DrawDrawing(text.Drawing);
                    else DrawText(dc, text, position);
                }
                else
                {
                    var text = new FormattedText(key.Text, key.Culture, FlowDirection.LeftToRight,
                        TextTypeface, key.Size, key.Brush, null, TextFormattingMode.Display, key.PixelsPerDip);
                    if (key.Weight != FontWeights.Normal) text.SetFontWeight(key.Weight);
                    dc.DrawText(text, key.Centered ? new Point(-text.Width / 2, -text.Height / 2) : position);
                }
                dc.Pop();
            }
            var bitmap = new RenderTargetBitmap((int)(360 * key.PixelsPerDip), (int)(200 * key.PixelsPerDip),
                96 * key.PixelsPerDip, 96 * key.PixelsPerDip, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
            return pixels;
        }

        foreach (double dpi in new[] { 1d, 1.5 })
        {
            var cubeKey = baseKey with { PixelsPerDip = dpi };
            foreach (var transform in new[]
            {
                new Matrix(1, 0, 0, 1, 180, 100),
                new Matrix(0.7071067811865475, -0.408248290463863, 0, 0.816496580927726, 180, 100),
                new Matrix(0.6324555320336759, 0.7071067811865475, -0.2581988897471611, 0.5773502691896258, 180, 100)
            })
                Check(Render(cubeKey, transform, false).SequenceEqual(Render(cubeKey, transform, true)),
                    $"retained semibold cube label has identical pixels at {dpi}x DPI under transform {transform}");
            foreach (var key in new[]
            {
                new TextDrawingKey("PREVIEW", 10, PreviewBrush, FontWeights.Normal, dpi, culture, false),
                new TextDrawingKey("LIVE TOOL", 10, LiveBrush, FontWeights.Normal, dpi, culture, false),
                new TextDrawingKey("Work coordinates · mm", 12, MutedBrush, FontWeights.Normal, dpi, culture, false),
                new TextDrawingKey("Updating preview…", 11, MutedBrush, FontWeights.Normal, dpi, culture, false),
                new TextDrawingKey("Your project, in 3D", 21, InkBrush, FontWeights.Normal, dpi, culture, false)
            })
                Check(Render(key, Matrix.Identity, false).SequenceEqual(Render(key, Matrix.Identity, true)),
                    $"retained {key.Text} has identical pixels at {dpi}x DPI");
        }

        for (int i = 0; i < TextDrawingCacheLimit * 4; i++)
            viewer.GetTextDrawing(baseKey with { Text = "Preview rendering failed: " + i });
        Check(viewer._textDrawingCache.Count <= TextDrawingCacheLimit,
            "changing status messages retain at most the bounded text cache limit");
        Check(!ReferenceEquals(first, viewer.GetTextDrawing(baseKey))
            && Render(baseKey, new Matrix(1, 0, 0, 1, 180, 100), false)
                .SequenceEqual(Render(baseKey, new Matrix(1, 0, 0, 1, 180, 100), true)),
            "evicted text is recreated with identical pixels");
        return checks;
    }
}
