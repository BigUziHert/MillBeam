using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>
/// Owns the expensive preview work. Source paths are immutable; only the display is
/// simplified. Raster buffers are bounded by the viewport, not by the job length.
/// </summary>
internal sealed partial class ToolpathRenderWorker : IDisposable
{
    internal sealed record Request(GCodeProgram Program, Vector3D Center, Vector3D Right, Vector3D Up,
        double Scale, double PanX, double PanY, double Width, double Height, bool Interactive,
        CancellationToken ProgramCancellation, CancellationToken Cancellation, double DeviceScaleX = 1, double DeviceScaleY = 1,
        bool ColorByZ = false);

    internal sealed record Frame(BitmapSource Cuts, BitmapSource Rapids, int Segments, double PixelError,
        double Milliseconds, bool Interactive, Vector3D? CenterFocus, double CenterFocusDistance);

    private sealed record Work(Request Request, TaskCompletionSource<Frame>? RenderCompletion = null,
        TaskCompletionSource<Focus>? FocusCompletion = null)
    {
        internal void Cancel() { RenderCompletion?.TrySetCanceled(); FocusCompletion?.TrySetCanceled(); }
        internal void Fail(Exception error) { RenderCompletion?.TrySetException(error); FocusCompletion?.TrySetException(error); }
    }
    private readonly object _gate = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private Work? _pending;
    private bool _disposed;
    private GCodeProgram? _cachedProgram;
    private PreviewVertex[]? _interactionPath;
    private double _interactionError;
    private PreviewVertex[]? _fineInteractionPath;
    private double _fineInteractionError;
    private PartialPath? _partialInteractionPath;
    private double _partialInteractionError;
    private double _failedFineTolerance;
    private SourceBlock[]? _sourceBlocks;
    private const double InteractiveCachePixelError = 0.5;
    private const double DetailedCachePixelError = 0.2;

    private readonly record struct PreviewVertex(Vector3D Position, bool Rapid, bool StartsStroke);
    private readonly record struct SourceBlock(int First, int Count, Vector3D Min, Vector3D Max);
    private sealed record PartialPath(PreviewVertex[]?[] Chunks, int VertexCount);
    private sealed class CacheBudgetException : Exception { }

    internal ToolpathRenderWorker()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "MillBeam toolpath preview" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    internal Task<Frame> RenderAsync(Request request)
    {
        var completion = new TaskCompletionSource<Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new Work(request, RenderCompletion: completion));
        return completion.Task;
    }

    private void Enqueue(Work work)
    {
        lock (_gate)
        {
            if (_disposed) { work.Cancel(); return; }
            _pending?.Cancel();
            _pending = work;
            _signal.Set();
        }
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                _signal.WaitOne();
                Work? work;
                lock (_gate)
                {
                    if (_disposed) return;
                    work = _pending;
                    _pending = null;
                }
                if (work is null) continue;
                try
                {
                    if (work.FocusCompletion is { } focusCompletion)
                    {
                        focusCompletion.TrySetResult(ResolveOrbitFocus(work.Request));
                        continue;
                    }
                    // Finish a reusable model-space cache across camera changes;
                    // changing the actual program or unloading cancels it.
                    work.Request.ProgramCancellation.ThrowIfCancellationRequested();
                    EnsureInteractionPath(work.Request.Program, work.Request.ProgramCancellation);
                    work.Request.Cancellation.ThrowIfCancellationRequested();
                    if (!work.Request.ColorByZ) EnsureFineInteractionPath(work.Request);
                    work.Request.Cancellation.ThrowIfCancellationRequested();
                    work.RenderCompletion!.TrySetResult(Render(work.Request));
                }
                catch (OperationCanceledException) { work.Cancel(); }
                catch (Exception error) { work.Fail(error); }
            }
        }
        finally { _signal.Dispose(); }
    }

    private void EnsureInteractionPath(GCodeProgram program, CancellationToken token)
    {
        if (ReferenceEquals(_cachedProgram, program)) return;
        _cachedProgram = null;
        _depthRangeProgram = null;
        _interactionPath = null;
        _interactionError = 0;
        _fineInteractionPath = null;
        _fineInteractionError = 0;
        _partialInteractionPath = null;
        _partialInteractionError = 0;
        _failedFineTolerance = 0;
        _sourceBlocks = null;
        if (program.Segments.Count >= 30_000)
        {
            _sourceBlocks = BuildSourceBlocks(program.Segments, token);
            var extent = Position(program.Max) - Position(program.Min);
            var tolerance = Math.Max(0.000001, extent.Length / 5_000);
            for (int pass = 0; pass < 5; pass++, tolerance *= 2)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    _interactionPath = BuildInteractionPath(program, tolerance, 80_000, token);
                    _interactionError = tolerance;
                    break;
                }
                catch (CacheBudgetException) { /* Increase display tolerance, never skip source strokes. */ }
            }
        }
        _cachedProgram = program;
    }

    private void EnsureFineInteractionPath(Request request, int maximumVertices = 320_000)
    {
        if (!request.Interactive || request.Program.Segments.Count < 30_000
            || _interactionPath is not null && CacheFitsProjection(_interactionError, request.Scale, true)
            || _fineInteractionPath is not null && CacheFitsProjection(_fineInteractionError, request.Scale, true)) return;
        // Build on this worker once, then reuse in every orientation. Half the current budget leaves
        // room for further zooming without rebuilding on every wheel tick. Geometry is never relaxed
        // to fit the memory budget: an over-budget cache retains useful bounded chunks, with the
        // original source for every uncached chunk.
        double tolerance = InteractiveCachePixelError / request.Scale / 2;
        if (!double.IsFinite(tolerance) || tolerance <= 0 || tolerance <= _failedFineTolerance) return;
        try
        {
            _fineInteractionPath = BuildInteractionPath(request.Program, tolerance, maximumVertices, request.ProgramCancellation);
            _fineInteractionError = tolerance;
            _partialInteractionPath = null;
            _partialInteractionError = 0;
        }
        catch (CacheBudgetException)
        {
            // A denser complete cache cannot remedy an exceeded vertex budget. Do not repeat this
            // expensive attempt during every drag frame; a coarser request may still be worth trying.
            _failedFineTolerance = Math.Max(_failedFineTolerance, tolerance);
            // A coarser wheel tick can still overflow the full cache. Keep usable partial geometry
            // instead of rescanning the entire program to replace it with another bounded subset.
            if (_partialInteractionPath is not null
                && CacheFitsProjection(_partialInteractionError, request.Scale, true)) return;
            // Jobs with a successful complete cache keep their established source fallback at
            // closer zooms. Preparing another cache there delays input without a proven benefit.
            if (_fineInteractionPath is not null) return;
            _partialInteractionPath = null;
            var partialPath = BuildPartialPath(request.Program.Segments, _sourceBlocks!, tolerance,
                maximumVertices, request.ProgramCancellation);
            _partialInteractionPath = partialPath.VertexCount == 0 ? null : partialPath;
            _partialInteractionError = _partialInteractionPath is null ? 0 : tolerance;
        }
    }

    private static PreviewVertex[] BuildInteractionPath(GCodeProgram program, double tolerance, int maximumVertices, CancellationToken token)
    {
        var points = new List<PreviewVertex>(Math.Min(maximumVertices, program.Segments.Count));
        bool rapid = false, startsStroke = true;
        var reducer = new PolylineReducer(tolerance, token, position =>
        {
            if (points.Count == maximumVertices) throw new CacheBudgetException();
            points.Add(new PreviewVertex(position, rapid, startsStroke));
            startsStroke = false;
        });
        WalkSource(program, token, (start, isRapid) =>
        {
            reducer.Finish();
            rapid = isRapid;
            startsStroke = true;
            reducer.Start(start);
        }, reducer.Add);
        reducer.Finish();
        return points.ToArray();
    }

    internal static Vector3D[]? TrySimplifyGpuCuts(GCodeProgram program, double tolerance,
        int segmentBudget, CancellationToken token)
    {
        var vertices = new List<Vector3D>();
        Vector3D? previous = null;
        bool cutting = false;
        int strokeStart = 0;
        var reducer = new PolylineReducer(tolerance, token, point =>
        {
            if (previous is { } start)
            {
                if (vertices.Count / 2 >= segmentBudget) throw new CacheBudgetException();
                vertices.Add(start);
                vertices.Add(point);
            }
            previous = point;
        });
        void FinishStroke()
        {
            if (!cutting) return;
            reducer.Finish();
            if (vertices.Count == strokeStart && previous is { } point)
            {
                if (vertices.Count / 2 >= segmentBudget) throw new CacheBudgetException();
                vertices.Add(point);
                vertices.Add(point);
            }
        }
        try
        {
            WalkSource(program, token, (start, rapid) =>
            {
                FinishStroke();
                strokeStart = vertices.Count;
                cutting = !rapid;
                previous = null;
                if (cutting) reducer.Start(start);
            }, point => { if (cutting) reducer.Add(point); });
            FinishStroke();
            return vertices.ToArray();
        }
        catch (CacheBudgetException) { return null; }
    }

    private static PartialPath BuildPartialPath(IReadOnlyList<ToolpathSegment> segments, IReadOnlyList<SourceBlock> blocks,
        double tolerance, int maximumVertices, CancellationToken token)
    {
        var chunks = new PreviewVertex[]?[blocks.Count];
        if (maximumVertices < 2) return new PartialPath(chunks, 0);
        var retained = new PriorityQueue<int, double>();
        var replaced = new List<int>();
        int vertices = 0;
        // Only one candidate is prepared at a time. Retained vertex storage never exceeds the
        // original fine-cache budget; a block with little reduction cannot displace a useful one.
        var points = new List<PreviewVertex>(1024);
        bool rapid = false, startsStroke = false;
        void Emit(Vector3D point)
        {
            points.Add(new PreviewVertex(point, rapid, startsStroke));
            startsStroke = false;
        }
        var reducer = new PolylineReducer(tolerance, token, Emit);
        for (int blockIndex = 0; blockIndex < blocks.Count; blockIndex++)
        {
            token.ThrowIfCancellationRequested();
            points.Clear();
            var block = blocks[blockIndex];
            Vector3D previous = default;
            bool hasPrevious = false;
            for (int index = block.First; index < block.First + block.Count; index++)
            {
                var segment = segments[index];
                var first = Position(segment.Start);
                if (!hasPrevious || rapid != segment.Rapid || first != previous)
                {
                    reducer.Finish();
                    rapid = segment.Rapid;
                    startsStroke = true;
                    if (rapid) Emit(first);
                    else reducer.Start(first);
                }
                previous = Position(segment.End);
                // Model reduction would change rapid arc length and therefore the dash phase.
                // Keep rapid vertices exact, including when a rapid crosses chunk boundaries.
                if (rapid) Emit(previous);
                else reducer.Add(previous);
                hasPrevious = true;
            }
            reducer.Finish();
            if (points.Count >= block.Count || points.Count > maximumVertices) continue;
            double benefit = (double)block.Count / points.Count;
            if (vertices + points.Count > maximumVertices
                && retained.TryPeek(out _, out double leastBenefit) && benefit <= leastBenefit) continue;
            // Never evict a more useful block just to fit a larger candidate. Tentatively remove
            // lower-benefit entries; restore them if their combined space is insufficient.
            replaced.Clear();
            while (vertices + points.Count > maximumVertices
                && retained.TryPeek(out int removed, out double removedBenefit) && removedBenefit < benefit)
            {
                retained.Dequeue();
                vertices -= chunks[removed]!.Length;
                replaced.Add(removed);
            }
            if (vertices + points.Count > maximumVertices)
            {
                foreach (int removed in replaced)
                {
                    vertices += chunks[removed]!.Length;
                    retained.Enqueue(removed, (double)blocks[removed].Count / chunks[removed]!.Length);
                }
                continue;
            }
            // Evict before allocating the candidate array, bounding live candidate + retained
            // arrays even for programs whose every block has high geometric complexity.
            foreach (int removed in replaced) chunks[removed] = null;
            chunks[blockIndex] = points.ToArray();
            vertices += points.Count;
            retained.Enqueue(blockIndex, benefit);
        }
        return new PartialPath(chunks, vertices);
    }

    private static bool CacheFitsProjection(double worldError, double scale, bool interactive) =>
        double.IsFinite(worldError) && worldError >= 0 && double.IsFinite(scale) && scale > 0
        && worldError * scale <= (interactive ? InteractiveCachePixelError : DetailedCachePixelError);

    private static Vector3D ProjectToRaster(Vector3D position, Request request, double pixelScaleX, double pixelScaleY)
    {
        var relative = position - request.Center;
        return new Vector3D((request.Width / 2 + request.PanX + Vector3D.DotProduct(relative, request.Right) * request.Scale) * pixelScaleX,
            (request.Height / 2 + request.PanY - Vector3D.DotProduct(relative, request.Up) * request.Scale) * pixelScaleY, 0);
    }

    private Frame Render(Request request)
    {
        var watch = Stopwatch.StartNew();
        var token = request.Cancellation;
        token.ThrowIfCancellationRequested();
        // Fit to physical pixels, including monitor DPI and the host Viewbox. Bound
        // allocation on large desktops and retain a smaller budget for dense live drags.
        double physicalWidth = request.Width * request.DeviceScaleX;
        double physicalHeight = request.Height * request.DeviceScaleY;
        bool denseDrag = request.Interactive && request.Program.Segments.Count >= 30_000;
        int maximumDimension = denseDrag ? 1280 : 8192;
        int pixelBudget = denseDrag ? 1_000_000 : 8_294_400;
        double reduction = Math.Min(1, Math.Min(maximumDimension / Math.Max(physicalWidth, physicalHeight),
            Math.Sqrt(pixelBudget / (physicalWidth * physicalHeight))));
        int width = Math.Max(1, (int)Math.Round(physicalWidth * reduction));
        int height = Math.Max(1, (int)Math.Round(physicalHeight * reduction));
        // Rounded bitmap dimensions must map back to the exact requested logical rectangle. Using
        // the unrounded scale in both axes makes the stretched image drift from grid/tool markers.
        double pixelScaleX = width / request.Width, pixelScaleY = height / request.Height;
        double pixelScale = Math.Min(pixelScaleX, pixelScaleY);
        var raster = new PathRaster(width, height, pixelScale, token, depthColor: request.ColorByZ);
        if (request.ColorByZ)
        {
            RenderDepth(request, raster, pixelScaleX, pixelScaleY);
            var picked = ResolveFocus(request);
            return new Frame(raster.Bitmap(false), raster.Bitmap(true), raster.SegmentCount, 0,
                watch.Elapsed.TotalMilliseconds, request.Interactive, picked.Position, picked.Distance);
        }
        var screenTolerance = request.Interactive ? 1.5 : 0.65;
        PreviewVertex[]? cachedPath = null;
        double cacheError = 0;
        if (_interactionPath is not null && CacheFitsProjection(_interactionError, request.Scale, request.Interactive))
        {
            cachedPath = _interactionPath;
            cacheError = _interactionError * request.Scale;
        }
        else if (_fineInteractionPath is not null && CacheFitsProjection(_fineInteractionError, request.Scale, request.Interactive))
        {
            cachedPath = _fineInteractionPath;
            cacheError = _fineInteractionError * request.Scale;
        }
        PartialPath? partialPath = null;
        if (cachedPath is null && _partialInteractionPath is not null
            && CacheFitsProjection(_partialInteractionError, request.Scale, request.Interactive))
        {
            partialPath = _partialInteractionPath;
            cacheError = _partialInteractionError * request.Scale;
        }
        bool rapid = false, hasPrevious = false;
        Vector3D previous = default;
        double dashDistance = 0;
        void Draw(Vector3D point)
        {
            if (hasPrevious) raster.DrawLine(previous.X, previous.Y, point.X, point.Y, rapid, ref dashDistance);
            previous = point;
            hasPrevious = true;
        }
        // Hybrid paths replace a source fallback whose total bound was screenTolerance. Debit
        // their model error instead of silently adding it. Rapids retain their exact source and
        // previous screen reduction/dash behavior; chunk boundaries never reset either reducer.
        var reducer = new PolylineReducer((screenTolerance - (partialPath is null ? 0 : cacheError)) * pixelScale, token, Draw);
        var rapidReducer = partialPath is null ? reducer : new PolylineReducer(screenTolerance * pixelScale, token, Draw);
        var activeReducer = reducer;
        Vector3D Project(Vector3D position) => ProjectToRaster(position, request, pixelScaleX, pixelScaleY);
        void Start(Vector3D point, bool isRapid)
        {
            activeReducer.Finish();
            rapid = isRapid;
            dashDistance = 0;
            hasPrevious = false;
            activeReducer = rapid ? rapidReducer : reducer;
            activeReducer.Start(Project(point));
        }
        if (cachedPath is not null)
        {
            int count = 0;
            foreach (var vertex in cachedPath)
            {
                if ((count++ & 1023) == 0) token.ThrowIfCancellationRequested();
                if (vertex.StartsStroke) Start(vertex.Position, vertex.Rapid);
                else activeReducer.Add(Project(vertex.Position));
            }
        }
        else if (_sourceBlocks is { } blocks)
        {
            // Cull whole source blocks only when all eight projected bounds corners are outside one
            // viewport side. Include reducer deviation and raster bleed so edge crossings survive.
            double margin = screenTolerance + 2 / pixelScale;
            WalkVisibleBlocks(request.Program.Segments, blocks, block => IntersectsViewport(block, request, margin),
                token, Start, point => activeReducer.Add(Project(point)), partialPath?.Chunks);
        }
        else WalkSource(request.Program, token, Start, point => activeReducer.Add(Project(point)));
        activeReducer.Finish();
        token.ThrowIfCancellationRequested();
        var cuts = raster.Bitmap(false);
        var rapids = raster.Bitmap(true);
        var focus = ResolveFocus(request);
        return new Frame(cuts, rapids, raster.SegmentCount, screenTolerance + (partialPath is null ? cacheError : 0),
            watch.Elapsed.TotalMilliseconds, request.Interactive, focus.Position, focus.Distance);
    }

    private static Vector3D Position(AxisPosition point) => new(point.X, point.Y, point.Z);

    private GCodeProgram? _depthRangeProgram;
    private double _minimumZ, _inverseZRange;

    private void RenderDepth(Request request, PathRaster raster, double scaleX, double scaleY)
    {
        if (!ReferenceEquals(request.Program, _depthRangeProgram))
        {
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            int i = 0;
            foreach (var segment in request.Program.Segments)
            {
                if ((i++ & 4095) == 0) request.Cancellation.ThrowIfCancellationRequested();
                if (segment.Rapid) continue;
                min = Math.Min(min, Math.Min(segment.Start.Z, segment.End.Z));
                max = Math.Max(max, Math.Max(segment.Start.Z, segment.End.Z));
            }
            _minimumZ = min;
            _inverseZRange = max > min ? 1 / (max - min) : 0;
            _depthRangeProgram = request.Program;
        }
        Vector3D direction = Vector3D.CrossProduct(request.Right, request.Up);
        Vector3D previous = default, previousPixel = default;
        bool rapid = false;
        double dashDistance = 0;
        double HeightAt(double z) => _inverseZRange == 0 ? 1 : (z - _minimumZ) * _inverseZRange;
        void Start(Vector3D point, bool isRapid)
        {
            previous = point;
            previousPixel = ProjectToRaster(point, request, scaleX, scaleY);
            rapid = isRapid;
            dashDistance = 0;
        }
        void Draw(Vector3D point)
        {
            var pixel = ProjectToRaster(point, request, scaleX, scaleY);
            if (!rapid)
                raster.SetDepthSegment(Vector3D.DotProduct(previous - request.Center, direction),
                    Vector3D.DotProduct(point - request.Center, direction), HeightAt(previous.Z), HeightAt(point.Z));
            raster.DrawLine(previousPixel.X, previousPixel.Y, pixel.X, pixel.Y, rapid, ref dashDistance);
            previous = point;
            previousPixel = pixel;
        }
        if (_sourceBlocks is { } blocks)
            WalkVisibleBlocks(request.Program.Segments, blocks,
                block => IntersectsViewport(block, request, 3 / Math.Min(scaleX, scaleY)), request.Cancellation, Start, Draw);
        else WalkSource(request.Program, request.Cancellation, Start, Draw);
    }

    private static SourceBlock[] BuildSourceBlocks(IReadOnlyList<ToolpathSegment> segments, CancellationToken token, int blockSize = 512)
    {
        var blocks = new SourceBlock[(segments.Count + blockSize - 1) / blockSize];
        for (int blockIndex = 0; blockIndex < blocks.Length; blockIndex++)
        {
            token.ThrowIfCancellationRequested();
            int first = blockIndex * blockSize, count = Math.Min(blockSize, segments.Count - first);
            var minimum = Position(segments[first].Start);
            var maximum = minimum;
            for (int index = first; index < first + count; index++)
            {
                var segment = segments[index];
                Include(segment.Start); Include(segment.End);
            }
            blocks[blockIndex] = new SourceBlock(first, count, minimum, maximum);
            void Include(AxisPosition point)
            {
                minimum.X = Math.Min(minimum.X, point.X); minimum.Y = Math.Min(minimum.Y, point.Y); minimum.Z = Math.Min(minimum.Z, point.Z);
                maximum.X = Math.Max(maximum.X, point.X); maximum.Y = Math.Max(maximum.Y, point.Y); maximum.Z = Math.Max(maximum.Z, point.Z);
            }
        }
        return blocks;
    }

    private static bool IntersectsViewport(SourceBlock block, Request request, double margin) =>
        IntersectsRectangle(block, request, -margin, -margin, request.Width + margin, request.Height + margin);

    private static bool IntersectsRectangle(SourceBlock block, Request request, double left, double top, double right, double bottom)
    {
        double minX = double.PositiveInfinity, minY = minX, maxX = double.NegativeInfinity, maxY = maxX;
        for (int corner = 0; corner < 8; corner++)
        {
            var point = new Vector3D((corner & 1) == 0 ? block.Min.X : block.Max.X,
                (corner & 2) == 0 ? block.Min.Y : block.Max.Y, (corner & 4) == 0 ? block.Min.Z : block.Max.Z);
            var projected = ProjectToRaster(point, request, 1, 1);
            minX = Math.Min(minX, projected.X); minY = Math.Min(minY, projected.Y);
            maxX = Math.Max(maxX, projected.X); maxY = Math.Max(maxY, projected.Y);
        }
        return minX <= right && maxX >= left && minY <= bottom && maxY >= top;
    }

    private static (Vector3D? Position, double Distance) FindCenterFocus(IReadOnlyList<ToolpathSegment> segments,
        IReadOnlyList<SourceBlock>? blocks, Request request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const double radius = 24, distanceTieSquared = 1e-10;
        double centerX = request.Width / 2, centerY = request.Height / 2;
        double closestSquared = radius * radius, frontmostDepth = double.NegativeInfinity;
        var direction = Vector3D.CrossProduct(request.Right, request.Up);
        Vector3D? focus = null;
        if (blocks is not null)
        {
            foreach (var block in blocks)
            {
                token.ThrowIfCancellationRequested();
                if (IntersectsRectangle(block, request, centerX - radius, centerY - radius, centerX + radius, centerY + radius))
                    Inspect(block.First, block.Count);
            }
        }
        else Inspect(0, segments.Count);
        return (focus, focus.HasValue ? Math.Sqrt(closestSquared) : double.PositiveInfinity);

        void Inspect(int first, int count)
        {
            for (int index = first; index < first + count; index++)
            {
                if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                var segment = segments[index];
                if (segment.Rapid) continue;
                var start = Position(segment.Start);
                var span = Position(segment.End) - start;
                var projected = ProjectToRaster(start, request, 1, 1);
                double x = projected.X - centerX, y = projected.Y - centerY;
                double dx = Vector3D.DotProduct(span, request.Right) * request.Scale;
                double dy = -Vector3D.DotProduct(span, request.Up) * request.Scale;
                double lengthSquared = dx * dx + dy * dy;
                // A segment pointing directly at the camera projects to one point. Its nearest
                // visible endpoint supplies the depth instead of an arbitrary endpoint order.
                double fraction = lengthSquared > 1e-20 ? Math.Clamp(-(x * dx + y * dy) / lengthSquared, 0, 1)
                    : Vector3D.DotProduct(span, direction) > 0 ? 1 : 0;
                double nearestX = x + dx * fraction, nearestY = y + dy * fraction;
                double squaredDistance = nearestX * nearestX + nearestY * nearestY;
                if (squaredDistance > radius * radius) continue;
                var point = start + span * fraction;
                double depth = Vector3D.DotProduct(point - request.Center, direction);
                // Projection proximity wins first. Equal-distance cuts use the frontmost source
                // point, matching the visible feature rather than the program's bounds midpoint.
                if (focus.HasValue && squaredDistance >= closestSquared - distanceTieSquared
                    && (Math.Abs(squaredDistance - closestSquared) > distanceTieSquared || depth <= frontmostDepth)) continue;
                focus = point;
                closestSquared = squaredDistance;
                frontmostDepth = depth;
            }
        }
    }

    private static void WalkVisibleBlocks(IReadOnlyList<ToolpathSegment> segments, IReadOnlyList<SourceBlock> blocks,
        Func<SourceBlock, bool> visible, CancellationToken token, Action<Vector3D, bool> start, Action<Vector3D> add,
        PreviewVertex[]?[]? chunks = null)
    {
        Vector3D previous = default;
        bool hadPrevious = false, wasRapid = false;
        for (int blockIndex = 0; blockIndex < blocks.Count; blockIndex++)
        {
            token.ThrowIfCancellationRequested();
            var block = blocks[blockIndex];
            if (!visible(block))
            {
                // Restart when the source re-enters view. Never join across hidden or disconnected
                // geometry. Rapid dash phase restarts here, but every visible stroke remains intact.
                hadPrevious = false;
                continue;
            }
            if (chunks?[blockIndex] is { } chunk)
            {
                foreach (var vertex in chunk)
                {
                    if (vertex.StartsStroke)
                    {
                        // A cache boundary preserves its endpoint but is not a source stroke
                        // boundary. Continue the screen reducer and dash phase through it.
                        if (!hadPrevious || wasRapid != vertex.Rapid || vertex.Position != previous)
                            start(vertex.Position, vertex.Rapid);
                    }
                    else add(vertex.Position);
                    previous = vertex.Position;
                    hadPrevious = true;
                    wasRapid = vertex.Rapid;
                }
                continue;
            }
            for (int index = block.First; index < block.First + block.Count; index++)
            {
                var segment = segments[index];
                var first = Position(segment.Start);
                if (!hadPrevious || wasRapid != segment.Rapid || first != previous) start(first, segment.Rapid);
                previous = Position(segment.End);
                add(previous);
                hadPrevious = true;
                wasRapid = segment.Rapid;
            }
        }
    }

    private static void WalkSource(GCodeProgram program, CancellationToken token,
        Action<Vector3D, bool> start, Action<Vector3D> add) => WalkSegments(program.Segments, token, start, add);

    private static void WalkSegments(IReadOnlyList<ToolpathSegment> segments, CancellationToken token,
        Action<Vector3D, bool> start, Action<Vector3D> add)
    {
        Vector3D previous = default;
        bool hadPrevious = false, wasRapid = false;
        for (int i = 0; i < segments.Count; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var segment = segments[i];
            var first = Position(segment.Start);
            if (!hadPrevious || wasRapid != segment.Rapid || first != previous) start(first, segment.Rapid);
            previous = Position(segment.End);
            add(previous);
            hadPrevious = true;
            wasRapid = segment.Rapid;
        }
    }

    /// <summary>Regression checks used by the standalone rendering/performance harness.</summary>
    internal static IReadOnlyList<string> ValidateRendering()
    {
        var checks = new List<string>();
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Preview rendering check failed: " + message);
            checks.Add(message);
        }
        const double tolerance = 0.15;
        var original = Enumerable.Range(0, 2001).Select(i => new Vector3D(i * 0.02,
            Math.Sin(i * 0.035), Math.Cos(i * 0.021) * 0.5)).ToArray();
        var reduced = new List<Vector3D>();
        var reducer = new PolylineReducer(tolerance, CancellationToken.None, reduced.Add);
        reducer.Start(original[0]);
        foreach (var point in original.Skip(1)) reducer.Add(point);
        reducer.Finish();
        Check(reduced[0] == original[0] && reduced[^1] == original[^1], "simplification preserves both endpoints exactly");
        Check(reduced.Count < original.Length / 2, "dense curved polylines are substantially simplified");
        double largestError = 0;
        foreach (var point in original)
        {
            double closest = double.MaxValue;
            for (int i = 1; i < reduced.Count; i++)
            {
                var span = reduced[i] - reduced[i - 1];
                var relative = point - reduced[i - 1];
                double fraction = span.LengthSquared > 0
                    ? Math.Clamp(Vector3D.DotProduct(relative, span) / span.LengthSquared, 0, 1) : 0;
                closest = Math.Min(closest, (relative - span * fraction).Length);
            }
            largestError = Math.Max(largestError, closest);
        }
        Check(largestError <= tolerance + 1e-9, "every original point remains within the advertised geometric tolerance");

        Check(CacheFitsProjection(0.1, 5, true) && !CacheFitsProjection(0.1, 5.001, true),
            "interactive model caches are accepted only within their half-pixel projected error budget");
        Check(!CacheFitsProjection(0.1, 5 * 25, true) && CacheFitsProjection(0.004, 5 * 25, true),
            "25x close zoom rejects a coarse cache and accepts only a sufficiently refined model path");
        Check(CacheFitsProjection(0.004, 50, false) && !CacheFitsProjection(0.004, 50.01, false),
            "settled model caches retain the stricter one-fifth-pixel error budget");
        Check(!CacheFitsProjection(double.NaN, 10, true) && !CacheFitsProjection(0.01, double.PositiveInfinity, true),
            "nonfinite cache bounds can never be advertised as a precise projection");

        // Build model points from known camera-space offsets, then map raster coordinates back through
        // the actual bitmap rectangle. Noninteger viewport sizes catch ceil-rounding scale distortions.
        var right = new Vector3D(1, 1, 0); right.Normalize();
        var up = new Vector3D(-1, 1, 2); up.Normalize();
        var depth = Vector3D.CrossProduct(right, up);
        var projectionProgram = GCodeParser.Parse("G21G90\nG0X1", "projection-check.nc");
        const double logicalWidth = 1000.25, logicalHeight = 700.5, nominalPixelScale = 640 / logicalWidth;
        int roundedWidth = (int)Math.Ceiling(logicalWidth * nominalPixelScale);
        int roundedHeight = (int)Math.Ceiling(logicalHeight * nominalPixelScale);
        var projectionRequest = new Request(projectionProgram, new Vector3D(10, -20, 3), right, up,
            37.5, 23.75, -17.25, logicalWidth, logicalHeight, true, CancellationToken.None, CancellationToken.None);
        using (var worker = new ToolpathRenderWorker())
        {
            var scaled = worker.RenderAsync(projectionRequest with { Width = 320, Height = 240, DeviceScaleX = 1.5, DeviceScaleY = 1.5 }).GetAwaiter().GetResult();
            Check(scaled.Cuts.PixelWidth == 480 && scaled.Rapids.PixelHeight == 360,
                "small CPU previews use the full device resolution at 150% scale during a drag");
        }
        double roundTripError = 0;
        foreach (var offset in new[] { (X: 0d, Y: 0d), (X: -499d, Y: 349d), (X: 499d, Y: -349d), (X: 17.25, Y: -88.75) })
        {
            var point = projectionRequest.Center + right * (offset.X / projectionRequest.Scale)
                - up * (offset.Y / projectionRequest.Scale) + depth * 7;
            var pixel = ProjectToRaster(point, projectionRequest, roundedWidth / logicalWidth, roundedHeight / logicalHeight);
            double expectedX = logicalWidth / 2 + projectionRequest.PanX + offset.X;
            double expectedY = logicalHeight / 2 + projectionRequest.PanY + offset.Y;
            roundTripError = Math.Max(roundTripError, Math.Abs(pixel.X * logicalWidth / roundedWidth - expectedX));
            roundTripError = Math.Max(roundTripError, Math.Abs(pixel.Y * logicalHeight / roundedHeight - expectedY));
        }
        Check(roundTripError < 1e-9, "rounded interactive bitmap dimensions preserve the exact logical grid/marker projection at close zoom");

        var strokes = new List<(Vector3D Start, Vector3D End, bool Rapid)>();
        Vector3D strokeStart = default, strokeEnd = default;
        bool strokeRapid = false, hasStroke = false;
        var segments = new[]
        {
            new ToolpathSegment(new AxisPosition(0, 0, 0), new AxisPosition(10, 0, 0), false, 1),
            new ToolpathSegment(new AxisPosition(10, 0, 0), new AxisPosition(20, 0, 0), false, 2),
            new ToolpathSegment(new AxisPosition(20, 0, 0), new AxisPosition(20, 10, 0), true, 3),
            new ToolpathSegment(new AxisPosition(20, 10, 0), new AxisPosition(30, 10, 0), false, 4),
            new ToolpathSegment(new AxisPosition(100, 100, 0), new AxisPosition(110, 100, 0), false, 5)
        };
        WalkSegments(segments, CancellationToken.None, (start, rapid) =>
        {
            if (hasStroke) strokes.Add((strokeStart, strokeEnd, strokeRapid));
            strokeStart = start; strokeRapid = rapid; hasStroke = true;
        }, point => strokeEnd = point);
        strokes.Add((strokeStart, strokeEnd, strokeRapid));
        Check(strokes.Count == 4 && strokes[0].End == new Vector3D(20, 0, 0)
            && strokes[1].Rapid && !strokes[2].Rapid, "rapid/cut transitions remain separate with exact run endpoints");
        Check(strokes[3].Start == new Vector3D(100, 100, 0), "disconnected source paths never acquire a bridging line");

        var cullingRequest = new Request(projectionProgram, default, new Vector3D(1, 0, 0), new Vector3D(0, 1, 0),
            1, 0, 0, 20, 20, true, CancellationToken.None, CancellationToken.None);
        var cullingSegments = new[]
        {
            new ToolpathSegment(new AxisPosition(-100_000, 0, 0), new AxisPosition(100_000, 0, 0), false, 1),
            new ToolpathSegment(new AxisPosition(100_000, 0, 0), new AxisPosition(110_000, 0, 0), false, 2),
            new ToolpathSegment(new AxisPosition(110_000, 10, 0), new AxisPosition(10, 0, 0), true, 3),
            new ToolpathSegment(new AxisPosition(100_000, -10_000, 0), new AxisPosition(110_000, -10_000, 0), false, 4),
            new ToolpathSegment(new AxisPosition(-2, 2, 0), new AxisPosition(2, 2, 0), false, 5),
            new ToolpathSegment(new AxisPosition(2, 2, 0), new AxisPosition(2, 4, 0), true, 6)
        };
        var cullingBlocks = BuildSourceBlocks(cullingSegments, CancellationToken.None, blockSize: 1);
        strokes.Clear(); hasStroke = false;
        WalkVisibleBlocks(cullingSegments, cullingBlocks, block => IntersectsViewport(block, cullingRequest, 0),
            CancellationToken.None, (start, rapid) =>
            {
                if (hasStroke) strokes.Add((strokeStart, strokeEnd, strokeRapid));
                strokeStart = start; strokeRapid = rapid; hasStroke = true;
            }, point => strokeEnd = point);
        if (hasStroke) strokes.Add((strokeStart, strokeEnd, strokeRapid));
        Check(strokes.Count == 4 && strokes[0] == (new Vector3D(-100_000, 0, 0), new Vector3D(100_000, 0, 0), false),
            "source block culling retains viewport crossings even when both endpoints lie far outside");
        Check(strokes[1] == (new Vector3D(110_000, 10, 0), new Vector3D(10, 0, 0), true)
            && strokes[2] == (new Vector3D(-2, 2, 0), new Vector3D(2, 2, 0), false)
            && strokes[3] == (new Vector3D(2, 2, 0), new Vector3D(2, 4, 0), true),
            "skipped source blocks preserve rapid transitions and never bridge disconnected visible strokes");
        var nearEdge = new SourceBlock(0, 1, new Vector3D(-2, 10.8, 0), new Vector3D(2, 10.8, 0));
        Check(!IntersectsViewport(nearEdge, cullingRequest, 0) && IntersectsViewport(nearEdge, cullingRequest, 2),
            "source block culling includes reducer and antialias bleed around every viewport edge");
        var obliqueRight = new Vector3D(1, -1, 0); obliqueRight.Normalize();
        var obliqueRequest = cullingRequest with { Right = obliqueRight, Up = new Vector3D(0, 0, 1) };
        var obliqueBlock = new SourceBlock(0, 1, new Vector3D(20, -10, -1), new Vector3D(40, 10, 1));
        Check(ProjectToRaster(obliqueBlock.Min, obliqueRequest, 1, 1).X > 20
            && ProjectToRaster(obliqueBlock.Max, obliqueRequest, 1, 1).X > 20
            && IntersectsViewport(obliqueBlock, obliqueRequest, 0),
            "oblique source block projection considers all eight corners rather than only its minimum and maximum");

        var depthSegments = new[]
        {
            new ToolpathSegment(new AxisPosition(-10, 0, -10), new AxisPosition(10, 0, -10), false, 1),
            new ToolpathSegment(new AxisPosition(-10, 0, 6), new AxisPosition(10, 0, 6), false, 2),
            new ToolpathSegment(new AxisPosition(-10, 0, 100), new AxisPosition(10, 0, 100), true, 3)
        };
        var depthBlocks = BuildSourceBlocks(depthSegments, CancellationToken.None, blockSize: 1);
        var depthFocus = FindCenterFocus(depthSegments, depthBlocks, cullingRequest with { Center = new Vector3D(0, 0, -4) }, CancellationToken.None);
        Check(depthFocus.Position == new Vector3D(0, 0, 6) && depthFocus.Distance == 0,
            "center focus selects the frontmost raised cut rather than bounds depth or an overlapping rapid");
        var crossingSegments = new[]
        {
            new ToolpathSegment(new AxisPosition(-100_000, 0, -10), new AxisPosition(100_000, 0, 10), false, 1)
        };
        var crossingFocus = FindCenterFocus(crossingSegments, BuildSourceBlocks(crossingSegments, CancellationToken.None),
            cullingRequest, CancellationToken.None);
        Check(crossingFocus.Position == new Vector3D(0, 0, 0) && crossingFocus.Distance == 0,
            "center focus interpolates depth on a crossing segment with both endpoints far outside the viewport");
        var blankSegments = new[]
        {
            new ToolpathSegment(new AxisPosition(0, 25, 5), new AxisPosition(10, 25, 5), false, 1),
            new ToolpathSegment(new AxisPosition(-10, 0, 100), new AxisPosition(10, 0, 100), true, 2)
        };
        var blankFocus = FindCenterFocus(blankSegments, BuildSourceBlocks(blankSegments, CancellationToken.None, blockSize: 1),
            cullingRequest, CancellationToken.None);
        Check(blankFocus.Position is null && double.IsPositiveInfinity(blankFocus.Distance),
            "blank center and nearby rapids provide no cut focus outside the 24-pixel selection radius");
        var facingSegment = new[] { new ToolpathSegment(new AxisPosition(0, 0, 9), new AxisPosition(0, 0, 2), false, 1) };
        var facingFocus = FindCenterFocus(facingSegment, null, cullingRequest, CancellationToken.None);
        Check(facingFocus.Position == new Vector3D(0, 0, 9),
            "a cut aimed directly toward the camera supplies its frontmost endpoint regardless of source direction");
        var nearerSegments = new[]
        {
            new ToolpathSegment(new AxisPosition(-10, 1, -10), new AxisPosition(10, 1, -10), false, 1),
            new ToolpathSegment(new AxisPosition(-10, 2, 6), new AxisPosition(10, 2, 6), false, 2)
        };
        var nearerFocus = FindCenterFocus(nearerSegments, null, cullingRequest, CancellationToken.None);
        Check(nearerFocus.Position == new Vector3D(0, 1, -10) && nearerFocus.Distance == 1,
            "screen proximity takes priority over depth when nearby cuts do not overlap");
        AxisPosition AsPosition(Vector3D vector) => new(vector.X, vector.Y, vector.Z);
        var centerRay = projectionRequest.Center - right * (projectionRequest.PanX / projectionRequest.Scale)
            + up * (projectionRequest.PanY / projectionRequest.Scale);
        var obliqueSegments = new[]
        {
            new ToolpathSegment(AsPosition(centerRay - right * 8 + depth * 3),
                AsPosition(centerRay + right * 12 + depth * 13), false, 1)
        };
        var obliqueFocus = FindCenterFocus(obliqueSegments, BuildSourceBlocks(obliqueSegments, CancellationToken.None),
            projectionRequest, CancellationToken.None);
        Check(obliqueFocus.Position is { } focusPoint && (focusPoint - (centerRay + depth * 7)).Length < 1e-9
            && obliqueFocus.Distance < 1e-9,
            "panned oblique center focus interpolates source geometry on the exact projected center ray");
        using var focusCancellation = new CancellationTokenSource();
        focusCancellation.Cancel();
        bool focusCanceled = false;
        try { FindCenterFocus(depthSegments, depthBlocks, cullingRequest, focusCancellation.Token); }
        catch (OperationCanceledException) { focusCanceled = true; }
        Check(focusCanceled, "source block center-focus selection observes render cancellation");

        var raster = new PathRaster(20, 20, 1, CancellationToken.None);
        double phase = 0;
        raster.DrawLine(2, 2, 15, 2, false, ref phase);
        raster.DrawLine(-100_000, 10, 100_000, 10, false, ref phase);
        var pixels = new byte[20 * 20 * 4];
        raster.Bitmap(false).CopyPixels(pixels, 20 * 4, 0);
        Check(pixels[(2 * 20 + 2) * 4 + 3] > 0 && pixels[(2 * 20 + 15) * 4 + 3] > 0,
            "pixel raster retains visible endpoints");
        Check(pixels[(10 * 20) * 4 + 3] > 0 && pixels[(10 * 20 + 19) * 4 + 3] > 0,
            "very long offscreen segments clip to a bounded viewport without losing their crossing");
        ValidateRapidPixelConversion(Check);
        ValidatePartialPaths(Check);
        return checks;
    }

    /// <summary>
    /// Bounded-memory radial + Douglas-Peucker reduction. Each stage uses half
    /// the tolerance, so their combined deviation is at most the stated bound.
    /// Every stroke start/end and every chunk boundary survives exactly.
    /// </summary>
    private sealed class PolylineReducer(double tolerance, CancellationToken token, Action<Vector3D> emit)
    {
        private const int Capacity = 512;
        private readonly Vector3D[] _points = new Vector3D[Capacity];
        private readonly bool[] _keep = new bool[Capacity];
        private readonly int[] _stack = new int[Capacity * 2];
        private readonly double _toleranceSquared = tolerance * tolerance / 4;
        private int _count;
        private int _operations;
        private Vector3D _last;

        internal void Start(Vector3D point)
        {
            _points[0] = _last = point;
            _count = 1;
            emit(point);
        }

        internal void Add(Vector3D point)
        {
            _last = point;
            if (_count == 0) { Start(point); return; }
            if ((point - _points[_count - 1]).LengthSquared <= _toleranceSquared) return;
            _points[_count++] = point;
            if (_count == Capacity) Flush();
        }

        internal void Finish()
        {
            if (_count == 0) return;
            if (_points[_count - 1] != _last) _points[_count++] = _last;
            Flush();
            _count = 0;
        }

        private void Flush()
        {
            if (_count <= 1) return;
            token.ThrowIfCancellationRequested();
            Array.Clear(_keep, 0, _count);
            _keep[0] = _keep[_count - 1] = true;
            int top = 0;
            _stack[top++] = 0; _stack[top++] = _count - 1;
            while (top != 0)
            {
                int last = _stack[--top], first = _stack[--top], furthest = -1;
                double largest = _toleranceSquared;
                var span = _points[last] - _points[first];
                double squaredLength = span.LengthSquared;
                for (int i = first + 1; i < last; i++)
                {
                    if ((_operations++ & 1023) == 0) token.ThrowIfCancellationRequested();
                    var relative = _points[i] - _points[first];
                    var fraction = squaredLength > 0 ? Math.Clamp(Vector3D.DotProduct(relative, span) / squaredLength, 0, 1) : 0;
                    double distance = (relative - span * fraction).LengthSquared;
                    if (distance > largest) { largest = distance; furthest = i; }
                }
                if (furthest < 0) continue;
                _keep[furthest] = true;
                _stack[top++] = first; _stack[top++] = furthest;
                _stack[top++] = furthest; _stack[top++] = last;
            }
            for (int i = 1; i < _count; i++) if (_keep[i]) emit(_points[i]);
            _points[0] = _points[_count - 1];
            _count = 1;
        }
    }

    // Coverage has only 256 values. Retain the exact premultiplied BGRA color for
    // each one instead of repeating three color conversions for every viewport pixel.
    private static readonly uint[] RapidColors = Enumerable.Range(0, 256).Select(alpha =>
        (uint)((199 * alpha + 127) / 255) | ((uint)((184 * alpha + 127) / 255) << 8)
        | ((uint)((165 * alpha + 127) / 255) << 16) | ((uint)alpha << 24)).ToArray();

    private static void CopyRapidCoverage(ReadOnlySpan<byte> coverage, Span<byte> pixels)
    {
        var destination = MemoryMarshal.Cast<byte, uint>(pixels);
        for (int first = 0; first < coverage.Length; first += 256)
        {
            int count = Math.Min(256, coverage.Length - first);
            var block = coverage.Slice(first, count);
            var target = destination.Slice(first, count);
            // Most rapid layers contain large empty regions. Test whole blocks with
            // the runtime's vectorized search and still overwrite every output pixel.
            if (block.IndexOfAnyExcept((byte)0) < 0) target.Clear();
            else for (int index = 0; index < count; index++) target[index] = RapidColors[block[index]];
        }
    }

    /// <summary>Cancelable antialiased coverage rasterization; native WPF never sees the huge path.</summary>
    private sealed partial class PathRaster(int width, int height, double pixelScale, CancellationToken token,
        bool tightenRows = false, bool rapidOnly = false, bool depthColor = false)
    {
        private readonly byte[] _cuts = rapidOnly ? [] : new byte[width * height];
        private readonly byte[] _rapids = new byte[width * height];
        private readonly double[]? _cameraDepth = depthColor ? new double[width * height] : null;
        private readonly byte[]? _heights = depthColor ? new byte[width * height] : null;
        private double _firstDepth, _lastDepth, _firstHeight, _lastHeight;
        internal void SetDepthSegment(double firstDepth, double lastDepth, double firstHeight, double lastHeight) =>
            (_firstDepth, _lastDepth, _firstHeight, _lastHeight) = (firstDepth, lastDepth, firstHeight, lastHeight);
        private int _operations;
        internal int SegmentCount { get; private set; }
        internal int CutCoverageBytes => _cuts.Length;

        internal void SetCancellation(CancellationToken value) => token = value;

        internal void ClearRapids()
        {
            Array.Clear(_rapids);
            SegmentCount = 0;
            _operations = 0;
        }

        internal void CopyRapidPixels(byte[] pixels) => CopyRapidCoverage(_rapids, pixels);

        internal void DrawLine(double x0, double y0, double x1, double y1, bool rapid, ref double dashDistance)
        {
            SegmentCount++;
            if ((_operations++ & 1023) == 0) token.ThrowIfCancellationRequested();
            double dx = x1 - x0, dy = y1 - y0, originalLength = Math.Sqrt(dx * dx + dy * dy);
            double phase = dashDistance;
            dashDistance += originalLength;
            double first = 0, last = 1;
            // Clip before rasterizing, including a small antialias margin.
            if (!Clip(-dx, x0 + 2, ref first, ref last) || !Clip(dx, width + 1 - x0, ref first, ref last)
                || !Clip(-dy, y0 + 2, ref first, ref last) || !Clip(dy, height + 1 - y0, ref first, ref last)) return;
            x1 = x0 + dx * last; y1 = y0 + dy * last;
            x0 += dx * first; y0 += dy * first;
            phase += originalLength * first;
            dx = x1 - x0; dy = y1 - y0;
            double length = Math.Sqrt(dx * dx + dy * dy);
            bool steep = Math.Abs(dy) > Math.Abs(dx);
            if (steep) { (x0, y0) = (y0, x0); (x1, y1) = (y1, x1); (dx, dy) = (dy, dx); }
            bool reversed = x1 < x0;
            if (reversed) { (x0, x1) = (x1, x0); (y0, y1) = (y1, y0); dx = -dx; dy = -dy; }
            double halfWidth = (rapid ? 0.5 : 0.8) * pixelScale;
            var coverage = rapid ? _rapids : _cuts;
            if (length < 0.000001)
            {
                int px = (int)Math.Round(steep ? y0 : x0), py = (int)Math.Round(steep ? x0 : y0);
                if (depthColor && !rapid) PlotDepth(px, py, 180, _firstDepth >= _lastDepth ? first : last);
                else Plot(px, py, 180, coverage);
                return;
            }
            double slope = Math.Abs(dx) > 0.000001 ? dy / dx : 0;
            double cosine = Math.Abs(dx) / length;
            double support = (halfWidth + 0.5) / Math.Max(0.707, cosine);
            double coordinateBound = Math.Max(width, height) + 4d;
            // The existing support already encloses the infinite line's coverage band.
            // Floor/ceiling add an extra zero-coverage row on either side. Keep a full
            // 1/1024-pixel guard (well beyond double roundoff at these bounded sizes),
            // and retain the original traversal for unusual scales/clipped coordinates.
            const double rowGuard = 1d / 1024;
            bool useTightRows = tightenRows && pixelScale > 0 && pixelScale <= 8
                && width <= 16384 && height <= 16384
                && Math.Abs(x0) <= coordinateBound && Math.Abs(y0) <= coordinateBound
                && Math.Abs(x1) <= coordinateBound && Math.Abs(y1) <= coordinateBound;
            for (int x = (int)Math.Floor(x0 - halfWidth); x <= (int)Math.Ceiling(x1 + halfWidth); x++)
            {
                if ((_operations++ & 4095) == 0) token.ThrowIfCancellationRequested();
                double along = Math.Clamp((x - x0) / Math.Max(dx, 0.000001), 0, 1);
                double travelled = (reversed ? 1 - along : along) * length;
                if (rapid && ((phase + travelled) / pixelScale) % 7 >= 4) continue;
                double y = y0 + (x - x0) * slope;
                int firstRow = (int)(useTightRows ? Math.Ceiling(y - support - rowGuard) : Math.Floor(y - support));
                int lastRow = (int)(useTightRows ? Math.Floor(y + support + rowGuard) : Math.Ceiling(y + support));
                for (int row = firstRow; row <= lastRow; row++)
                {
                    double t = Math.Clamp(((x - x0) * dx + (row - y0) * dy) / (length * length), 0, 1);
                    double px = x0 + t * dx, py = y0 + t * dy;
                    double distance = Math.Sqrt((x - px) * (x - px) + (row - py) * (row - py));
                    double amount = Math.Clamp(halfWidth + 0.5 - distance, 0, 1);
                    if (amount <= 0) continue;
                    int pixelX = steep ? row : x, pixelY = steep ? x : row;
                    byte alpha = (byte)Math.Round(amount * 255);
                    if (depthColor && !rapid) PlotDepth(pixelX, pixelY, alpha, first + (last - first) * (reversed ? 1 - t : t));
                    else Plot(pixelX, pixelY, alpha, coverage);
                }
            }
        }

        private void Plot(int x, int y, byte amount, byte[] coverage)
        {
            if ((uint)x >= width || (uint)y >= height) return;
            int index = y * width + x;
            if (amount > coverage[index]) coverage[index] = amount;
        }

        private void PlotDepth(int x, int y, byte amount, double t)
        {
            if ((uint)x >= width || (uint)y >= height || amount == 0) return;
            int index = y * width + x;
            double depth = _firstDepth + t * (_lastDepth - _firstDepth);
            if (_cuts[index] != 0 && (depth < _cameraDepth![index] ||
                (depth == _cameraDepth[index] && amount <= _cuts[index]))) return;
            _cameraDepth![index] = depth;
            _cuts[index] = amount;
            _heights![index] = (byte)Math.Round(Math.Clamp(_firstHeight + t * (_lastHeight - _firstHeight), 0, 1) * 255);
        }

        internal static bool Clip(double direction, double distance, ref double first, ref double last)
        {
            if (Math.Abs(direction) < 1e-20) return distance >= 0;
            double fraction = distance / direction;
            if (direction < 0) { if (fraction > last) return false; first = Math.Max(first, fraction); }
            else { if (fraction < first) return false; last = Math.Min(last, fraction); }
            return true;
        }

        internal BitmapSource Bitmap(bool rapid)
        {
            var coverage = rapid ? _rapids : _cuts;
            var pixels = new byte[width * height * 4];
            int red = rapid ? 165 : 0, green = rapid ? 184 : 140, blue = rapid ? 199 : 173;
            for (int i = 0; i < coverage.Length; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                int alpha = coverage[i], at = i * 4;
                if (!rapid && _heights is not null)
                {
                    int h = _heights[i];
                    red = 68 - (68 * h + 127) / 255;
                    green = 37 + (114 * h + 127) / 255;
                    blue = 132 - (4 * h + 127) / 255;
                }
                pixels[at] = (byte)((blue * alpha + 127) / 255);
                pixels[at + 1] = (byte)((green * alpha + 127) / 255);
                pixels[at + 2] = (byte)((red * alpha + 127) / 255);
                pixels[at + 3] = (byte)alpha;
            }
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, width * 4);
            bitmap.Freeze();
            return bitmap;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pending?.Cancel();
            _pending = null;
            _signal.Set();
        }
    }
}
