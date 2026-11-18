namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    internal static IReadOnlyList<string> ValidateRowBandRasterization() => PathRaster.ValidateRowBands();

    private sealed partial class PathRaster
    {
        internal static IReadOnlyList<string> ValidateRowBands()
        {
            const int width = 73, height = 59;
            var checks = new List<string>();
            foreach (double scale in new[] { .125, .25, .75, 1d, 1.5, 2d, 4d, 8d, 16d })
            {
                var reference = new PathRaster(width, height, scale, CancellationToken.None);
                var candidate = new PathRaster(width, height, scale, CancellationToken.None, true);
                int count = 0;
                void Line(double x0, double y0, double x1, double y1, bool rapid, double phase = 0, byte seed = 0)
                {
                    // Every line is compared before another stroke can hide an incorrect
                    // fringe pixel. Seeded cases also exercise max-coverage composition.
                    reference.ClearRapids(); candidate.ClearRapids();
                    Array.Fill(reference._cuts, seed); Array.Fill(candidate._cuts, seed);
                    Array.Fill(reference._rapids, seed); Array.Fill(candidate._rapids, seed);
                    double expectedPhase = phase, actualPhase = phase;
                    reference.DrawLine(x0, y0, x1, y1, rapid, ref expectedPhase);
                    candidate.DrawLine(x0, y0, x1, y1, rapid, ref actualPhase);
                    if (expectedPhase != actualPhase || reference.SegmentCount != candidate.SegmentCount
                        || !reference._cuts.AsSpan().SequenceEqual(candidate._cuts)
                        || !reference._rapids.AsSpan().SequenceEqual(candidate._rapids))
                        throw new InvalidOperationException($"Row-band traversal differs at scale {scale}, rapid={rapid}, "
                            + $"({x0:R},{y0:R})->({x1:R},{y1:R}), phase={phase:R}, seed={seed}, case={count}.");
                    count++;
                }

                foreach (bool rapid in new[] { false, true })
                {
                    double radius = (rapid ? .5 : .8) * scale + .5;
                    foreach (int alpha in Enumerable.Range(0, 256))
                    foreach (double offset in new[] { -.50000001, -.49999999, 0d, .49999999, .50000001 })
                    {
                        double distance = radius - (alpha + offset) / 255d;
                        Line(4.25, 29 + distance, 68.75, 29 + distance, rapid);
                        Line(68.75, 29 - distance, 4.25, 29 - distance, rapid, 3.999999999 * scale);
                        Line(36 + distance, 4.25, 36 + distance, 54.75, rapid);
                    }
                    // Band boundaries on, immediately beside, and between integer rows;
                    // near-degenerate segments exercise the existing slope fallback too.
                    foreach (double angle in new[] { 0, 1e-10, Math.PI / 12, Math.PI / 4 - 1e-10,
                        Math.PI / 4, Math.PI / 4 + 1e-10, Math.PI / 2, Math.PI * .73, Math.PI, Math.PI * 1.6 })
                    foreach (double offset in new[] { -1e-9, 0d, 1e-9, .25, .499999999, .5, .500000001, .999999999 })
                    foreach (double length in new[] { 0d, .00000099, .00000101, .00000142, .01, 1d, 23d, 1000d })
                    {
                        double x = 36 + offset, y = 29 + offset;
                        Line(x, y, x + Math.Cos(angle) * length, y + Math.Sin(angle) * length, rapid);
                    }
                    foreach (double magnitude in new[] { 100_000d, 100_000_000d, 1e12, 1e16 })
                    {
                        Line(-magnitude, 23.75, magnitude, 23.75, rapid);
                        Line(23.75, magnitude, 23.75, -magnitude, rapid);
                        Line(-magnitude, -magnitude, magnitude, magnitude, rapid);
                    }
                    foreach (byte seed in new byte[] { 1, 64, 127, 180, 254, 255 })
                    {
                        Line(-12.25, 17.75, 88.75, 48.25, rapid, 6.999999999 * scale, seed);
                        Line(72.5, -4.25, 69.25, 70.75, rapid, 4 * scale, seed);
                    }
                }
                var random = new Random(27182);
                for (int index = 0; index < 600; index++)
                {
                    double x = random.NextDouble() * 120 - 24, y = random.NextDouble() * 100 - 20;
                    double angle = random.NextDouble() * Math.PI * 2;
                    double length = index % 5 == 0 ? 180 : random.NextDouble() * 8;
                    Line(x, y, x + Math.Cos(angle) * length, y + Math.Sin(angle) * length,
                        index % 3 != 0, random.NextDouble() * 70 * scale, index % 4 == 0 ? (byte)127 : (byte)0);
                }
                checks.Add($"narrow row traversal preserves exact coverage, dash phase and segment count in {count} isolated cases at {scale}x");
            }
            return checks;
        }
    }
}
