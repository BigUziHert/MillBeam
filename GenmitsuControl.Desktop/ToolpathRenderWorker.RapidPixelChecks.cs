namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    private static void ValidateRapidPixelConversion(Action<bool, string> check)
    {
        var coverage = Enumerable.Range(0, 256).Select(alpha => (byte)alpha).ToArray();
        var actual = new byte[coverage.Length * 4];
        var expected = new byte[actual.Length];
        for (int alpha = 0; alpha < coverage.Length; alpha++)
        {
            int at = alpha * 4;
            expected[at] = (byte)((199 * alpha + 127) / 255);
            expected[at + 1] = (byte)((184 * alpha + 127) / 255);
            expected[at + 2] = (byte)((165 * alpha + 127) / 255);
            expected[at + 3] = (byte)alpha;
        }
        CopyRapidCoverage(coverage, actual);
        check(actual.AsSpan().SequenceEqual(expected),
            "all 256 rapid coverage values retain byte-exact premultiplied BGRA colors");

        var partialCoverage = new byte[256 * 2 + 17];
        partialCoverage[255] = 180;
        partialCoverage[^1] = 255;
        var reusedPixels = Enumerable.Repeat((byte)255, partialCoverage.Length * 4).ToArray();
        var partialExpected = new byte[reusedPixels.Length];
        for (int index = 0; index < partialCoverage.Length; index++)
        {
            int alpha = partialCoverage[index], at = index * 4;
            partialExpected[at] = (byte)((199 * alpha + 127) / 255);
            partialExpected[at + 1] = (byte)((184 * alpha + 127) / 255);
            partialExpected[at + 2] = (byte)((165 * alpha + 127) / 255);
            partialExpected[at + 3] = (byte)alpha;
        }
        CopyRapidCoverage(partialCoverage, reusedPixels);
        check(reusedPixels.AsSpan().SequenceEqual(partialExpected),
            "rapid zero-block conversion preserves a nonzero final byte in full and partial blocks and clears empty blocks");
        Array.Clear(partialCoverage);
        CopyRapidCoverage(partialCoverage, reusedPixels);
        check(reusedPixels.AsSpan().IndexOfAnyExcept((byte)0) < 0,
            "an empty rapid frame clears every reused destination byte including the partial final block");

        const int width = 241, height = 153;
        var raster = new PathRaster(width, height, 1, CancellationToken.None);
        var retainedPixels = new byte[width * height * 4];
        var referencePixels = new byte[retainedPixels.Length];
        double phase = 0;
        raster.DrawLine(-100_000, 42.4, 100_000, 42.4, true, ref phase);
        raster.DrawLine(12.35, 8.75, 209.7, 144.25, true, ref phase);
        raster.DrawLine(209.7, 144.25, -7.2, 12.9, true, ref phase);
        raster.DrawLine(51, 81, 51, 81, true, ref phase);
        raster.CopyRapidPixels(retainedPixels);
        raster.Bitmap(true).CopyPixels(referencePixels, width * 4, 0);
        check(retainedPixels.AsSpan().SequenceEqual(referencePixels),
            "packed rapid conversion matches the full reference bitmap for clipped, diagonal and point-sized dashed strokes");

        raster.ClearRapids();
        phase = 0;
        raster.DrawLine(200, -80, 90, 210, true, ref phase);
        raster.CopyRapidPixels(retainedPixels);
        raster.Bitmap(true).CopyPixels(referencePixels, width * 4, 0);
        check(retainedPixels.AsSpan().SequenceEqual(referencePixels),
            "reused rapid pixels clear previous coverage and retain the exact next-camera bitmap");
    }
}
