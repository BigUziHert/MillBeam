using System.Globalization;
using System.Text;
using System.Windows.Media.Media3D;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    private static void ValidatePartialPaths(Action<bool, string> check)
    {
        const double tolerance = 0.04;
        static AxisPosition PositionAt(int index) => new(index * 0.02,
            Math.Sin(index * 0.012) * 0.6, Math.Cos(index * 0.01) * 0.3);
        var segments = Enumerable.Range(0, 2048).Select(index =>
            new ToolpathSegment(PositionAt(index), PositionAt(index + 1), false, index + 1)).ToList();
        var blocks = BuildSourceBlocks(segments, CancellationToken.None, blockSize: 64);
        var partial = BuildPartialPath(segments, blocks, tolerance, 20, CancellationToken.None);
        check(partial.VertexCount <= 20 && partial.VertexCount == partial.Chunks.Sum(chunk => chunk?.Length ?? 0)
            && partial.Chunks.Any(chunk => chunk is not null) && partial.Chunks.Any(chunk => chunk is null),
            "over-budget curved model paths retain useful chunks within the vertex budget and fall back for the remainder");
        double largestError = 0;
        for (int blockIndex = 0; blockIndex < blocks.Length; blockIndex++)
        {
            if (partial.Chunks[blockIndex] is not { } chunk) continue;
            var block = blocks[blockIndex];
            check(chunk[0].Position == Position(segments[block.First].Start)
                && chunk[^1].Position == Position(segments[block.First + block.Count - 1].End),
                "each retained model chunk preserves its exact source boundary endpoints");
            for (int index = block.First; index < block.First + block.Count; index++)
            {
                var point = Position(segments[index].End);
                double closest = double.PositiveInfinity;
                for (int vertex = 1; vertex < chunk.Length; vertex++)
                {
                    var span = chunk[vertex].Position - chunk[vertex - 1].Position;
                    var relative = point - chunk[vertex - 1].Position;
                    double fraction = span.LengthSquared > 0
                        ? Math.Clamp(Vector3D.DotProduct(relative, span) / span.LengthSquared, 0, 1) : 0;
                    closest = Math.Min(closest, (relative - span * fraction).Length);
                }
                largestError = Math.Max(largestError, closest);
            }
        }
        check(largestError <= tolerance + 1e-9, "retained curved chunks satisfy their advertised model-space deviation bound");

        var bestSegments = Enumerable.Range(0, 256).Select(index =>
        {
            AxisPosition Point(int at) => new(at, at < 128 ? Math.Sin(at * 0.1) : 0, 0);
            return new ToolpathSegment(Point(index), Point(index + 1), false, index + 1);
        }).ToArray();
        var bestBlocks = BuildSourceBlocks(bestSegments, CancellationToken.None, blockSize: 64);
        var best = BuildPartialPath(bestSegments, bestBlocks, 0.1, 12, CancellationToken.None);
        check(best.Chunks[2] is not null && best.Chunks[3] is not null && best.VertexCount <= 12,
            "later highly reducible chunks remain eligible after earlier curved geometry consumes the budget");

        var rapidStart = segments[^1].End;
        for (int index = 0; index < 130; index++)
        {
            var rapidEnd = new AxisPosition(rapidStart.X + 0.2, rapidStart.Y + Math.Sin(index * 0.09) * 0.3,
                rapidStart.Z + Math.Cos(index * 0.05) * 0.1);
            segments.Add(new ToolpathSegment(rapidStart, rapidEnd, true, segments.Count + 1));
            rapidStart = rapidEnd;
        }
        for (int index = 0; index < 260; index++)
            segments.Add(new ToolpathSegment(new AxisPosition(100 + index * 0.02, 20, 0),
                new AxisPosition(100 + (index + 1) * 0.02, 20, 0), false, segments.Count + 1));
        blocks = BuildSourceBlocks(segments, CancellationToken.None, blockSize: 64);
        partial = BuildPartialPath(segments, blocks, tolerance, 10_000, CancellationToken.None);
        check(partial.Chunks.Any(chunk => chunk is not null && chunk.Any(vertex => vertex.Rapid))
            && partial.Chunks.Any(chunk => chunk is null),
            "mixed-path coverage includes rapid vertices in cached chunks and raw-source chunks");
        var source = Collect(null);
        var hybrid = Collect(partial.Chunks);
        check(source.Count == hybrid.Count && source.Zip(hybrid).All(pair =>
                pair.First.Rapid == pair.Second.Rapid && pair.First.Points[0] == pair.Second.Points[0]
                && pair.First.Points[^1] == pair.Second.Points[^1]),
            "hybrid traversal preserves stroke counts, rapid/cut transitions, disconnected runs and exact endpoints");
        check(source.Where(stroke => stroke.Rapid).SelectMany(stroke => stroke.Points)
                .SequenceEqual(hybrid.Where(stroke => stroke.Rapid).SelectMany(stroke => stroke.Points)),
            "rapid source points and their ordering remain exact across cached/source chunk boundaries");
        check(RapidPixels(source).SequenceEqual(RapidPixels(hybrid)),
            "rapid raster pixels and dash phase are identical through mixed cached/source chunks");

        foreach (bool interactive in new[] { true, false })
        {
            double limit = interactive ? InteractiveCachePixelError : DetailedCachePixelError;
            double scale = limit / tolerance;
            double screenTolerance = interactive ? 1.5 : 0.65;
            double modelError = tolerance * scale;
            check(CacheFitsProjection(tolerance, scale, interactive)
                && !CacheFitsProjection(tolerance, scale * 1.001, interactive)
                && Math.Abs((screenTolerance - modelError) + modelError - screenTolerance) < 1e-12,
                $"{(interactive ? "interactive" : "settled")} partial-cache projection rejects excess zoom and preserves the source fallback's total error bound");
        }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        bool canceled = false;
        try { BuildPartialPath(segments, blocks, tolerance, 20, cancellation.Token); }
        catch (OperationCanceledException) { canceled = true; }
        check(canceled, "partial cache construction observes program cancellation before publishing geometry");

        // Exercise cache lifecycle at a small test budget, with the same large-program guard and
        // real curved geometry. Close-up failure must not penalize returning to an earlier zoom.
        var text = new StringBuilder("G21G90\nG1F400\n");
        for (int index = 1; index <= 30_000; index++)
            text.Append(CultureInfo.InvariantCulture, $"G1X{index * 0.02:F4}Y{Math.Sin(index * 0.01):F6}\n");
        var program = GCodeParser.Parse(text.ToString(), "cache-lifecycle-check.nc");
        using var worker = new ToolpathRenderWorker();
        worker._cachedProgram = program;
        worker._sourceBlocks = BuildSourceBlocks(program.Segments, CancellationToken.None);
        var complete = BuildInteractionPath(program, 0.1, 2500, CancellationToken.None);
        worker._fineInteractionPath = complete;
        worker._fineInteractionError = 0.1;
        var request = new Request(program, default, new Vector3D(1, 0, 0), new Vector3D(0, 1, 0),
            1000, 0, 0, 1000, 700, true, CancellationToken.None, CancellationToken.None);
        worker.EnsureFineInteractionPath(request, 2500);
        check(ReferenceEquals(worker._fineInteractionPath, complete) && worker._partialInteractionPath is null,
            "a failed close-up attempt preserves the successful full cache and source fallback without preparing another cache");
        worker.EnsureFineInteractionPath(request with { Scale = 1 }, 2500);
        check(ReferenceEquals(worker._fineInteractionPath, complete),
            "returning from close zoom reuses the existing successful full cache");
        worker._fineInteractionPath = null;
        worker._fineInteractionError = 0;
        worker._failedFineTolerance = 0;
        worker.EnsureFineInteractionPath(request, 2500);
        check(worker._fineInteractionPath is null && worker._partialInteractionPath is not null
            && worker._partialInteractionPath.VertexCount <= 2500,
            "a job without a successful complete cache gains bounded partial geometry after an over-budget attempt");
        var closeUpPartial = worker._partialInteractionPath;
        double closeUpError = worker._partialInteractionError;
        worker.EnsureFineInteractionPath(request with { Scale = 900 }, 2500);
        check(ReferenceEquals(worker._partialInteractionPath, closeUpPartial)
            && worker._partialInteractionError == closeUpError && worker._failedFineTolerance > closeUpError
            && worker._fineInteractionPath is null,
            "a coarser failed complete-cache attempt reuses compatible partial geometry without rebuilding or changing its error bound");
        worker.EnsureFineInteractionPath(request with { Scale = 1 }, 2500);
        check(worker._fineInteractionPath is not null && worker._partialInteractionPath is null,
            "a usable partial cache still permits a coarser zoom to build the more efficient complete cache");

        List<(bool Rapid, List<Vector3D> Points)> Collect(PreviewVertex[]?[]? chunks)
        {
            var result = new List<(bool Rapid, List<Vector3D> Points)>();
            WalkVisibleBlocks(segments, blocks, _ => true, CancellationToken.None,
                (point, rapid) => result.Add((rapid, new List<Vector3D> { point })),
                point => result[^1].Points.Add(point), chunks);
            return result;
        }

        static byte[] RapidPixels(List<(bool Rapid, List<Vector3D> Points)> strokes)
        {
            var raster = new PathRaster(200, 200, 1, CancellationToken.None);
            foreach (var stroke in strokes.Where(stroke => stroke.Rapid))
            {
                bool hasPrevious = false;
                Vector3D previous = default;
                double phase = 0;
                var reducer = new PolylineReducer(1.5, CancellationToken.None, point =>
                {
                    if (hasPrevious) raster.DrawLine(previous.X, previous.Y, point.X, point.Y, true, ref phase);
                    previous = point;
                    hasPrevious = true;
                });
                Vector3D Project(Vector3D point) => new(point.X * 2 + 10, point.Y * 2 + 80, 0);
                reducer.Start(Project(stroke.Points[0]));
                foreach (var point in stroke.Points.Skip(1)) reducer.Add(Project(point));
                reducer.Finish();
            }
            var pixels = new byte[200 * 200 * 4];
            raster.Bitmap(true).CopyPixels(pixels, 200 * 4, 0);
            return pixels;
        }
    }
}
