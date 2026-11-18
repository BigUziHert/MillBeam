using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    internal static async Task<IReadOnlyList<string>> ValidateRapidBufferAllocationAsync()
    {
        var checks = new List<string>();
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Rapid buffer check: " + description);
            checks.Add(description);
        }
        const int width = 211, height = 151;
        var full = new PathRaster(width, height, 1, CancellationToken.None);
        var rapid = new PathRaster(width, height, 1, CancellationToken.None, rapidOnly: true);
        Check(full.CutCoverageBytes == width * height && rapid.CutCoverageBytes == 0,
            "rapid-only rasters omit unused cut coverage while the software raster retains it");
        for (int index = 0; index < 700; index++)
        {
            double firstPhase = index % 7 * .35, secondPhase = firstPhase;
            double x0 = Math.Sin(index * .7) * 270, y0 = Math.Cos(index * .31) * 170;
            double x1 = Math.Cos(index * .23) * 310, y1 = Math.Sin(index * .41) * 220;
            full.DrawLine(x0, y0, x1, y1, true, ref firstPhase);
            rapid.DrawLine(x0, y0, x1, y1, true, ref secondPhase);
            if (firstPhase != secondPhase) throw new InvalidOperationException("Rapid-only dash phase changed.");
        }
        var fullPixels = new byte[width * height * 4];
        var rapidPixels = new byte[fullPixels.Length];
        full.CopyRapidPixels(fullPixels); rapid.CopyRapidPixels(rapidPixels);
        Check(fullPixels.AsSpan().SequenceEqual(rapidPixels) && full.SegmentCount == rapid.SegmentCount,
            "rapid-only allocation preserves clipped antialias coverage, dash phase and segment counts");
        checks.AddRange(await RapidLayer.ValidateRapidOnlyBuffersAsync());
        return checks;
    }

    internal sealed partial class RapidLayer
    {
        internal static async Task<IReadOnlyList<string>> ValidateRapidOnlyBuffersAsync()
        {
            var layer = new RapidLayer(211, 151, 1);
            var camera = new ToolpathCamera(default, new Vector3D(1, 0, 0), new Vector3D(0, 1, 0), 1, 0, 0, 211, 151);
            var segments = Enumerable.Range(0, 65_536).Select(index => new ToolpathGpuRapid(
                new Vector3D(index % 173 - 86, index % 107 - 53, 0),
                new Vector3D(index % 173 - 85, index % 107 - 52, 0), true)).ToArray();
            await Task.Run(() => layer.Prepare(segments, camera, CancellationToken.None));
            if (layer._raster.CutCoverageBytes != 0 || layer._parallelRasters.Any(raster => raster is { CutCoverageBytes: > 0 }))
                throw new InvalidOperationException("Rapid-only allocation left unused cut coverage in a retained worker.");
            return new[] { "the primary and every allocated parallel rapid worker omit the unused cut buffer" };
        }
    }
}
