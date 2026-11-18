using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    /// <summary>Retains rapid coverage buffers while GPU cuts use the same camera.</summary>
    internal sealed partial class RapidLayer
    {
        private readonly PathRaster _raster;
        private readonly byte[] _pixels;
        private readonly int _width, _height;
        private readonly double _pixelScale;
        private readonly bool _parallelPreparation;
        private readonly bool _adaptiveParallelism;
        private readonly bool _tightenRows;
        private readonly int _maximumWorkers;
        private readonly PathRaster?[] _parallelRasters;
        private ToolpathGpuRapid[]? _partitionedSegments;
        private int[] _partitions = [0, 0];
        private bool _publicationLocked;
        // Only the deterministic cancellation check installs this observer.
        private Action<int, bool>? _workerObserver;
        internal int LastPreparationWorkerCount { get; private set; } = 1;
        internal WriteableBitmap Image { get; }
        internal RapidLayer(int width, int height, double pixelScale, bool parallelPreparation = true,
            int requestedMaximumWorkers = 0, bool tightenRows = true)
        {
            _width = width; _height = height;
            _pixelScale = pixelScale;
            _parallelPreparation = parallelPreparation;
            _adaptiveParallelism = requestedMaximumWorkers == 0;
            _tightenRows = tightenRows;
            _maximumWorkers = MaximumRapidWorkers(width, height, _adaptiveParallelism ? 8 : requestedMaximumWorkers);
            _parallelRasters = new PathRaster?[_maximumWorkers - 1];
            _raster = new PathRaster(width, height, pixelScale, CancellationToken.None, tightenRows, rapidOnly: true);
            _pixels = new byte[checked(width * height * 4)];
            Image = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
        }

        internal void Render(ToolpathGpuRapid[] segments, ToolpathCamera camera)
        {
            Prepare(segments, camera, CancellationToken.None);
            Publish();
        }

        // The retained coverage/pixel buffers belong to one preparation at a time. The
        // UI image remains unchanged until Publish, so cuts, rapids and grid can advance
        // together after expensive dash rasterization has finished on a worker thread.
        internal void Prepare(ToolpathGpuRapid[] segments, ToolpathCamera camera, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_partitionedSegments, segments))
            {
                _partitions = PartitionRapidStrokes(segments, PreparationWorkerLimit(segments.Length), cancellation);
                _partitionedSegments = segments;
            }
            int workers = _partitions.Length - 1;
            LastPreparationWorkerCount = workers;
            // Additional viewport buffers are created lazily in this background preparation,
            // then reused. Every chunk starts at a source stroke, preserving dash/reducer state.
            for (int worker = 1; worker < workers; worker++)
            {
                cancellation.ThrowIfCancellationRequested();
                _parallelRasters[worker - 1] ??= new PathRaster(_width, _height, _pixelScale, cancellation, _tightenRows, rapidOnly: true);
            }
            if (workers == 1) DrawPartition(0);
            else
            {
                Parallel.For(0, workers, new ParallelOptions
                {
                    CancellationToken = cancellation, MaxDegreeOfParallelism = workers
                }, DrawPartition);
                // Plot combines overlapping coverage with byte maximum. The same associative
                // operation merges the independent rasters without altering a single pixel.
                for (int worker = 1; worker < workers; worker++)
                    _raster.MergeRapidCoverage(_parallelRasters[worker - 1]!, cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            _raster.CopyRapidPixels(_pixels);
            cancellation.ThrowIfCancellationRequested();

            void DrawPartition(int worker)
            {
                try
                {
                    _workerObserver?.Invoke(worker, true);
                    DrawRange(worker == 0 ? _raster : _parallelRasters[worker - 1]!,
                        _partitions[worker], _partitions[worker + 1]);
                }
                finally { _workerObserver?.Invoke(worker, false); }
            }

            void DrawRange(PathRaster raster, int first, int last)
            {
                raster.SetCancellation(cancellation);
                raster.ClearRapids();
                double sx = _width / camera.Width, sy = _height / camera.Height;
                double phase = 0;
                bool hasPrevious = false;
                Vector3D previous = default;
                void Draw(Vector3D point)
                {
                    if (hasPrevious) raster.DrawLine(previous.X, previous.Y, point.X, point.Y, true, ref phase);
                    previous = point; hasPrevious = true;
                }
                Vector3D Project(Vector3D point)
                {
                    var relative = point - camera.Center;
                    return new Vector3D((camera.Width / 2 + camera.PanX + Vector3D.DotProduct(relative, camera.Right) * camera.Scale) * sx,
                        (camera.Height / 2 + camera.PanY - Vector3D.DotProduct(relative, camera.Up) * camera.Scale) * sy, 0);
                }
                // Use settled detail during motion too. Dash distance continues through every
                // connected source run, including offscreen portions, and resets only at a break.
                var reducer = new PolylineReducer(0.65 * Math.Min(sx, sy), cancellation, Draw);
                int visited = 0;
                for (int index = first; index < last; index++)
                {
                    if ((visited++ & 63) == 0) cancellation.ThrowIfCancellationRequested();
                    var segment = segments[index];
                    if (segment.StartsStroke)
                    {
                        reducer.Finish(); phase = 0; hasPrevious = false;
                        reducer.Start(Project(segment.Start));
                    }
                    reducer.Add(Project(segment.End));
                }
                reducer.Finish();
                cancellation.ThrowIfCancellationRequested();
            }
        }

        private int PreparationWorkerLimit(int segmentCount) => !_parallelPreparation ? 1
            : _adaptiveParallelism && segmentCount < 65_536 ? Math.Min(4, _maximumWorkers) : _maximumWorkers;

        private static int MaximumRapidWorkers(int width, int height, int requestedMaximumWorkers = 4)
        {
            if (requestedMaximumWorkers is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(requestedMaximumWorkers));
            // Keep the measured worker cap's original two-byte-per-pixel allowance.
            // Rapid-only coverage now uses half that memory; the saving must not add
            // more workers or contention on a weaker machine.
            long bytesPerWorker = (long)width * height * 2;
            int memoryWorkers = 1 + (int)Math.Min(requestedMaximumWorkers - 1, 64L * 1024 * 1024 / Math.Max(1, bytesPerWorker));
            int availableWorkers = Math.Max(1, Environment.ProcessorCount - 2);
            return Math.Min(Math.Min(requestedMaximumWorkers, availableWorkers), memoryWorkers);
        }

        private static int[] PartitionRapidStrokes(ToolpathGpuRapid[] segments, int maximumWorkers, CancellationToken cancellation)
        {
            if (segments.Length < 16_384 || maximumWorkers < 2) return [0, segments.Length];
            var boundaries = new List<int>(maximumWorkers + 1) { 0 };
            int firstStroke = 0;
            for (int index = 1; index < segments.Length && boundaries.Count < maximumWorkers; index++)
            {
                if ((index & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                if (!segments[index].StartsStroke) continue;
                if (firstStroke == 0) firstStroke = index;
                if (index >= (long)segments.Length * boundaries.Count / maximumWorkers) boundaries.Add(index);
            }
            // If a single long stroke occupies the final portion, an earlier distinct
            // stroke is still a legal split. A genuinely continuous run remains serial.
            if (boundaries.Count == 1 && firstStroke > 0) boundaries.Add(firstStroke);
            boundaries.Add(segments.Length);
            return boundaries.ToArray();
        }

        internal void Publish()
        {
            Image.WritePixels(new Int32Rect(0, 0, _width, _height), _pixels, _width * 4, 0);
        }

        internal bool TryBeginPublication()
        {
            if (_publicationLocked) throw new InvalidOperationException("Rapid publication is already locked.");
            // Unlike D3DImage, a failed WriteableBitmap.TryLock does not acquire a
            // nested lock. Only a successful attempt must be paired with Unlock.
            return _publicationLocked = Image.TryLock(new Duration(TimeSpan.Zero));
        }

        internal void PublishLocked()
        {
            if (!_publicationLocked) throw new InvalidOperationException("Rapid publication requires its bitmap lock.");
            // WritePixels takes a nested lock, which cannot wait for composition once
            // the outer zero-timeout lock has succeeded. Keep the retained pixel array.
            Publish();
        }

        internal void EndPublication()
        {
            if (!_publicationLocked) throw new InvalidOperationException("Rapid publication is not locked.");
            try { Image.Unlock(); }
            finally { _publicationLocked = false; }
        }
    }
}
