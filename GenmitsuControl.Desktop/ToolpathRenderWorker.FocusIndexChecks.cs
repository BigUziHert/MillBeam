using System.Text;
using System.Windows.Media.Media3D;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    internal bool UsesFocusIndexForChecks(FocusIndex index) => ReferenceEquals(_focusIndex, index);

    internal static async Task<IReadOnlyList<string>> ValidateFocusIndexAsync()
    {
        var checks = new List<string>();
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Focus index check failed: " + message);
            checks.Add(message);
        }
        static bool SameDouble(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);
        static bool Same(Focus a, Focus b) => a.Position.HasValue == b.Position.HasValue
            && SameDouble(a.Distance, b.Distance) && (!a.Position.HasValue
                || SameDouble(a.Position.Value.X, b.Position!.Value.X)
                && SameDouble(a.Position.Value.Y, b.Position.Value.Y)
                && SameDouble(a.Position.Value.Z, b.Position.Value.Z));
        static ToolpathSegment Segment(double x0, double y0, double z0, double x1, double y1, double z1, bool rapid = false) =>
            new(new AxisPosition(x0, y0, z0), new AxisPosition(x1, y1, z1), rapid, 1);
        static FocusIndex Index(IReadOnlyList<ToolpathSegment> segments)
        {
            var builder = new FocusIndexBuilder(segments, CancellationToken.None);
            foreach (var segment in segments) builder.AddSegment(segment);
            return builder.Complete();
        }
        var placeholder = GCodeParser.Parse("G21G90\nG1X1F100", "focus-index-check.nc");
        var request = new Request(placeholder, default, new Vector3D(1, 0, 0), new Vector3D(0, 1, 0),
            1, 0, 0, 1000, 700, true, CancellationToken.None, CancellationToken.None);
        void Compare(IReadOnlyList<ToolpathSegment> segments, IEnumerable<Request> views, string label)
        {
            var index = Index(segments);
            var blocks = BuildSourceBlocks(segments, CancellationToken.None);
            int count = 0;
            foreach (var view in views)
            {
                var old = FindCenterFocus(segments, blocks, view, CancellationToken.None);
                var actual = index.Query(view, CancellationToken.None);
                if (!Same(actual, new Focus(old.Position, old.Distance)))
                    throw new InvalidOperationException($"Focus index differs bit-for-bit: {label}, view {count}; old={old}, new={actual}");
                count++;
            }
            Check(true, $"{label}: {count} views preserve exact source position and pixel distance");
        }
        Compare([], [request], "empty source");
        Compare(Enumerable.Range(0, 1031).Select(i => Segment(-100, 0, i, 100, 0, i, true)).ToArray(),
            [request, request with { PanX = 200 }], "rapid-only leaves and partial final blocks");
        Compare([Segment(-100, 0, -10, 100, 0, -10), Segment(-100, 0, 20, 100, 0, 20),
            Segment(-100, 0, 1000, 100, 0, 1000, true)], [request], "overlapping frontmost cuts exclude rapids");
        Compare([Segment(0, 0, -10, 0, 0, 50), Segment(0, 0, 100, 0, 0, -50)],
            [request, request with { Up = new Vector3D(0, -1, 0) }], "zero-length projections choose their facing endpoint");

        // Adjacent epsilon ties may increase the winner's distance, making source
        // order significant across leaves and coarse-block boundaries.
        var ties = Enumerable.Range(0, 1541).Select(i => Segment(300, 300, 0, 301, 300, 0)).ToArray();
        foreach (int i in new[] { 0, 63, 64, 127, 255, 511, 512, 1023, 1024, 1540 })
        {
            double distance = Math.Sqrt(1 + i * 1e-13);
            ties[i] = Segment(distance, -2, i, distance, 2, i);
        }
        Compare(ties, [request, request with { PanX = -1 }, request with { Scale = 25 }],
            "nontransitive epsilon tie chains retain source order across 64/512 boundaries");
        Compare([Segment(-10, 1, 2, 10, 1, 2), Segment(-10, -1, 2, 10, -1, 2),
            Segment(-10, 1 + 1e-12, 3, 10, 1 + 1e-12, 3)], [request], "same-depth and slightly farther frontmost ties");

        foreach (double boundary in new[] { Math.BitDecrement(24d), 24d, Math.BitIncrement(24d), 24.00000000000005 })
        {
            Compare([Segment(-30, boundary, 0, 30, boundary, 0)], [request], $"24-pixel threshold {boundary:R}");
            Compare([Segment(0, -1024, 0, 0, -boundary, 0)], [request], $"legacy outer-block rounding {boundary:R}");
        }
        Compare([Segment(-1e16, 0, 2, 1e16, 0, 2), Segment(0, -1e16, 3, 0, 1e16, 3)],
            [request, request with { Scale = 1e-10, PanX = .25 }], "extreme offscreen crossing segments");
        Compare([Segment(-1e308, 0, 2, 1e308, 0, 2), Segment(0, -1e308, 3, 0, 1e308, 3)],
            [request with { Scale = 1e-308 }], "unsupported overflowing spans conservatively retain legacy arithmetic");

        var random = new Random(27182);
        var scenes = new List<ToolpathSegment[]>();
        for (int scene = 0; scene < 3; scene++)
        {
            var segments = new ToolpathSegment[3073];
            for (int i = 0; i < segments.Length; i++)
            {
                double x = random.NextDouble() * 400 - 200, y = random.NextDouble() * 400 - 200, z = random.NextDouble() * 80 - 40;
                double span = scene == 0 ? .05 : scene == 1 ? 15 : 400;
                segments[i] = Segment(x, y, z, x + (random.NextDouble() - .5) * span,
                    y + (random.NextDouble() - .5) * span, z + (random.NextDouble() - .5) * span, i % 7 == 0);
            }
            scenes.Add(segments);
        }
        var right = new Vector3D(1, 1, 0); right.Normalize();
        var up = new Vector3D(-1, 1, 2); up.Normalize();
        var views = new List<Request>();
        foreach (double zoom in new[] { .12, 1, 25 })
        foreach (var basis in new[] { (request.Right, request.Up), (right, up), (new Vector3D(1, 0, 0), new Vector3D(0, 0, 1)) })
        foreach (double pan in new[] { 0, .125, 40, 4000 })
            views.Add(request with { Right = basis.Item1, Up = basis.Item2, Scale = zoom, PanX = pan, PanY = -.7 * pan });
        for (int i = 0; i < scenes.Count; i++) Compare(scenes[i], views, $"seeded scene {i} with short, medium or overlapping spans");
        foreach (double origin in new[] { 1e6, 1e12, 1e16 })
        {
            var shifted = scenes[1].Select(s => Segment(s.Start.X + origin, s.Start.Y - origin, s.Start.Z + origin,
                s.End.X + origin, s.End.Y - origin, s.End.Z + origin, s.Rapid)).ToArray();
            Compare(shifted, views.Select(v => v with { Center = new Vector3D(origin, -origin, origin) }),
                $"large common-coordinate cancellation {origin:R}");
        }

        var limited = new[] { Segment(-10, 0, 0, 10, 0, 0), Segment(-10, 0, 1, 10, 0, 1) };
        var incomplete = new FocusIndexBuilder(limited, CancellationToken.None);
        incomplete.AddSegment(limited[0]);
        bool rejected = false;
        try { incomplete.Complete(); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "an incomplete builder cannot publish a partially populated index");
        incomplete.AddSegment(limited[1]);
        var immutable = incomplete.Complete();
        var before = immutable.Query(request, CancellationToken.None);
        rejected = false;
        try { incomplete.AddSegment(limited[0]); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected && Same(before, immutable.Query(request, CancellationToken.None)), "completed builders reject writes without mutating their published index");
        rejected = false;
        try { incomplete.Complete(); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "a builder publishes its immutable arrays only once");
        using (var canceled = new CancellationTokenSource())
        {
            var partial = new FocusIndexBuilder(scenes[0], canceled.Token);
            for (int i = 0; i < 64; i++) partial.AddSegment(scenes[0][i]);
            canceled.Cancel();
            bool stopped = false;
            try { partial.AddSegment(scenes[0][64]); } catch (OperationCanceledException) { stopped = true; }
            Check(stopped, "a partially fed builder observes cancellation before the next leaf");
            stopped = false;
            try { partial.Complete(); } catch (OperationCanceledException) { stopped = true; }
            Check(stopped, "a canceled partial builder cannot publish an index");
            stopped = false;
            try { _ = new FocusIndexBuilder(limited, canceled.Token); } catch (OperationCanceledException) { stopped = true; }
            Check(stopped, "a canceled program cannot allocate a new focus index");
            stopped = false;
            try { immutable.Query(request, canceled.Token); } catch (OperationCanceledException) { stopped = true; }
            Check(stopped, "a prepared query observes view cancellation");
            stopped = false;
            try { immutable.Query(request with { ProgramCancellation = canceled.Token }, CancellationToken.None); }
            catch (OperationCanceledException) { stopped = true; }
            Check(stopped, "a prepared query independently observes program cancellation");
        }

        // Exercise the serialized worker and source identity, not just the tree.
        string LargeSource(double offset)
        {
            var text = new StringBuilder("G21G90\nF100\n");
            for (int i = 0; i < 30_003; i++) text.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"G1X{offset + (i % 2 == 0 ? -10 : 10)}Z{i % 11}\n");
            return text.ToString();
        }
        var program = GCodeParser.Parse(LargeSource(0), "indexed-source.nc");
        var replacement = GCodeParser.Parse(LargeSource(1000), "replacement-indexed-source.nc");
        var prepared = Index(program.Segments);
        Check(prepared.Matches(program) && !prepared.Matches(replacement), "prepared indices recognize their immutable source identity");
        using var worker = new ToolpathRenderWorker();
        worker.SetPreparedFocusIndex(prepared);
        var largeRequest = request with { Program = program };
        var first = await worker.FocusAsync(largeRequest);
        var legacy = FindCenterFocus(program.Segments, BuildSourceBlocks(program.Segments, CancellationToken.None), largeRequest, CancellationToken.None);
        Check(Same(first, new Focus(legacy.Position, legacy.Distance)) && ReferenceEquals(worker._focusIndex, prepared) && worker._cachedProgram is null,
            "the worker reuses a prepared large-program index without constructing display caches");
        var nextRequest = request with { Program = replacement, Center = new Vector3D(1000, 0, 0) };
        var next = await worker.FocusAsync(nextRequest);
        var nextLegacy = FindCenterFocus(replacement.Segments, BuildSourceBlocks(replacement.Segments, CancellationToken.None), nextRequest, CancellationToken.None);
        Check(Same(next, new Focus(nextLegacy.Position, nextLegacy.Distance)) && worker._focusIndex!.Matches(replacement),
            "a replacement program rejects a stale published index and builds its own exact index");
        Check(Same(first, await worker.FocusAsync(largeRequest)), "an immutable prepared index remains reusable after another program query");

        var small = GCodeParser.Parse("G21G90\nG1Y-24.00000000000005F100", "small-rounding-boundary.nc", new AxisPosition(0, -1024, 0));
        var smallRequest = request with { Program = small };
        worker.SetPreparedFocusIndex(Index(small.Segments));
        var smallActual = await worker.FocusAsync(smallRequest);
        var smallLegacy = FindCenterFocus(small.Segments, null, smallRequest, CancellationToken.None);
        Check(Same(smallActual, new Focus(smallLegacy.Position, smallLegacy.Distance)) && smallActual.Position.HasValue,
            "small programs retain their original unblocked numeric boundary even if an index was supplied");
        using var fresh = new ToolpathRenderWorker();
        await fresh.FocusAsync(smallRequest);
        Check(fresh._focusIndex is null, "small-program focus queries do not construct a hierarchy");
        return checks;
    }
}
