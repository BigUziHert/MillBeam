using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    internal static Task<IReadOnlyList<string>> ValidateParallelRapidPreparationAsync() => RapidLayer.ValidateParallelAsync();

    internal sealed partial class RapidLayer
    {
        internal static async Task<IReadOnlyList<string>> ValidateParallelAsync()
        {
            var checks = new List<string>();
            void Check(bool condition, string description)
            {
                if (!condition) throw new InvalidOperationException("Parallel rapid check: " + description);
                checks.Add(description);
            }
            var segments = CreateRapidSamples(20_000, false);
            var camera = new ToolpathCamera(default, new Vector3D(1, 0, 0), new Vector3D(0, 1, 0), 1, 0, 0, 211, 151);
            foreach (var (width, height, pixelScale) in new[] { (211, 151, 1d), (422, 302, 2d), (317, 227, 1.5) })
            {
                var reference = new RapidLayer(width, height, pixelScale, false);
                var parallel = new RapidLayer(width, height, pixelScale);
                foreach (var view in new[] { camera, camera with { PanX = 37.3, PanY = -28.2, Scale = 3.7 },
                    camera with { Right = new Vector3D(.8, .6, 0), Up = new Vector3D(-.3, .4, Math.Sqrt(.75)), Scale = .15 } })
                {
                    await Task.Run(() =>
                    {
                        reference.Prepare(segments, view, CancellationToken.None);
                        parallel.Prepare(segments, view, CancellationToken.None);
                    });
                    Check(reference._pixels.AsSpan().SequenceEqual(parallel._pixels)
                        && reference._raster.SegmentCount == parallel._raster.SegmentCount,
                        $"{width}x{height} parallel dashes exactly match serial coverage and reducer output at scale {view.Scale}");
                    Check(parallel.LastPreparationWorkerCount == MaximumRapidWorkers(width, height),
                        "rapid preparation reserves two logical processors and respects its requested worker ceiling");
                }
                var retained = parallel._parallelRasters.ToArray();
                await Task.Run(() => parallel.Prepare(segments, camera, CancellationToken.None));
                Check(retained.SequenceEqual(parallel._parallelRasters), "camera changes reuse the existing parallel coverage buffers");
                var continuous = segments.Select((segment, index) => segment with { StartsStroke = index == 0 }).ToArray();
                await Task.Run(() =>
                {
                    reference.Prepare(continuous, camera, CancellationToken.None);
                    parallel.Prepare(continuous, camera, CancellationToken.None);
                });
                Check(parallel.LastPreparationWorkerCount == 1 && reference._pixels.AsSpan().SequenceEqual(parallel._pixels),
                    "one long connected rapid stroke remains serial with unchanged dash/reducer continuity");
                var shortRun = segments.Take(200).ToArray();
                await Task.Run(() =>
                {
                    reference.Prepare(shortRun, camera, CancellationToken.None);
                    parallel.Prepare(shortRun, camera, CancellationToken.None);
                });
                Check(parallel.LastPreparationWorkerCount == 1 && reference._pixels.AsSpan().SequenceEqual(parallel._pixels),
                    "short rapid runs remain serial and clear prior parallel-frame coverage");
            }
            Check(MaximumRapidWorkers(16_384, 16_384) == 1 && MaximumRapidWorkers(4096, 4096) <= 3,
                "extra rapid coverage has a 64 MiB ceiling with a serial fallback for very large canvases");

            var limits = new RapidLayer(211, 151, 1);
            foreach (int count in new[] { 16_383, 16_384, 65_535, 65_536 })
            {
                var distinctStrokes = Enumerable.Repeat(new ToolpathGpuRapid(default, default, true), count).ToArray();
                int actual = PartitionRapidStrokes(distinctStrokes, limits.PreparationWorkerLimit(count), CancellationToken.None).Length - 1;
                int requested = count < 16_384 ? 1 : count < 65_536 ? 4 : 8;
                Check(actual == MaximumRapidWorkers(211, 151, requested),
                    $"{count} rapid segments select the measured adaptive worker limit ({requested} before resource caps)");
            }
            Check(MaximumRapidWorkers(211, 151, 64) <= Math.Max(1, Environment.ProcessorCount - 2),
                "even an explicit high worker ceiling reserves two logical processors for the UI and other work");

            var cancelLayer = new RapidLayer(211, 151, 1);
            var heavy = CreateRapidSamples(100_000, true);
            // Warm partition/cache allocation first. A barrier then proves cancellation
            // occurs with worker bodies active, not before a queued preparation starts.
            await Task.Run(() => cancelLayer.Prepare(heavy, camera, CancellationToken.None));
            var heavyReference = new RapidLayer(211, 151, 1, false);
            await Task.Run(() => heavyReference.Prepare(heavy, camera, CancellationToken.None));
            Check(cancelLayer.LastPreparationWorkerCount == MaximumRapidWorkers(211, 151, 8)
                && heavyReference._pixels.AsSpan().SequenceEqual(cancelLayer._pixels),
                "the adaptive eight-worker path preserves every reference pixel before cancellation");
            var publicationBeforeCancel = cancelLayer._pixels.ToArray();
            bool canceled = false;
            using (var cancellation = new CancellationTokenSource())
            using (var entered = new CountdownEvent(Math.Min(2, cancelLayer.LastPreparationWorkerCount)))
            using (var release = new ManualResetEventSlim())
            {
                int started = 0, finished = 0;
                int expectedEntrants = entered.InitialCount;
                cancelLayer._workerObserver = (_, starting) =>
                {
                    if (starting)
                    {
                        if (Interlocked.Increment(ref started) <= expectedEntrants) entered.Signal();
                        release.Wait();
                    }
                    else Interlocked.Increment(ref finished);
                };
                var preparation = Task.Run(() => cancelLayer.Prepare(heavy, camera, cancellation.Token));
                bool observedEntry = await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10)));
                cancellation.Cancel();
                release.Set();
                try
                {
                    await preparation;
                }
                catch (OperationCanceledException) { canceled = true; }
                finally { release.Set(); cancelLayer._workerObserver = null; }
                Check(observedEntry && started >= expectedEntrants && finished == started,
                    "cancellation starts with active rapid workers and returns only after every entered worker exits");
            }
            Check(canceled && publicationBeforeCancel.AsSpan().SequenceEqual(cancelLayer._pixels),
                "canceled parallel workers leave the retained publication pixels unchanged");
            var expected = new RapidLayer(211, 151, 1, false);
            await Task.Run(() =>
            {
                expected.Prepare(segments, camera, CancellationToken.None);
                cancelLayer.Prepare(segments, camera, CancellationToken.None);
            });
            Check(expected._pixels.AsSpan().SequenceEqual(cancelLayer._pixels),
                "a canceled parallel preparation leaves reusable buffers that reproduce the next exact frame");
            using var alreadyCanceled = new CancellationTokenSource();
            alreadyCanceled.Cancel();
            var oldPixels = cancelLayer._pixels.ToArray();
            canceled = false;
            try { cancelLayer.Prepare(segments, camera, alreadyCanceled.Token); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled && oldPixels.AsSpan().SequenceEqual(cancelLayer._pixels),
                "pre-canceled preparation cannot mutate the retained publication pixels");
            return checks;
        }

        private static ToolpathGpuRapid[] CreateRapidSamples(int count, bool isolated)
        {
            var random = new Random(27182);
            var result = new ToolpathGpuRapid[count];
            var previous = new Vector3D();
            int remaining = 0, stroke = 0;
            for (int index = 0; index < count; index++)
            {
                bool starts = isolated || remaining == 0;
                if (starts)
                {
                    remaining = stroke++ % 11 == 0 ? 600 : 1 + stroke % 19;
                    previous = new Vector3D(random.NextDouble() * 800 - 400, random.NextDouble() * 500 - 250, random.NextDouble() * 30);
                }
                var end = isolated
                    ? new Vector3D(random.NextDouble() * 800 - 400, random.NextDouble() * 500 - 250, random.NextDouble() * 30)
                    : previous + new Vector3D(Math.Sin(index * .19) * 7, Math.Cos(index * .13) * 5, Math.Sin(index * .11));
                if (index % 257 == 0) end = new Vector3D(index % 2 == 0 ? -100_000 : 100_000, 13.75, 0);
                if (index % 193 == 0) end = previous;
                result[index] = new(previous, end, starts);
                previous = end; remaining--;
            }
            return result;
        }
    }
}
