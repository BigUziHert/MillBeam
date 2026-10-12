using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>
/// Owns the expensive preview work. Source paths are immutable; only the display is
/// simplified. Raster buffers are bounded by the viewport, not by the job length.
/// </summary>
internal sealed class ToolpathRenderWorker : IDisposable
{
    internal sealed record Request(GCodeProgram Program, Vector3D Center, Vector3D Right, Vector3D Up,
        double Scale, double PanX, double PanY, double Width, double Height, bool Interactive,
        CancellationToken ProgramCancellation, CancellationToken Cancellation);

    internal sealed record Frame(BitmapSource Cuts, BitmapSource Rapids, int Segments, double PixelError,
        double Milliseconds, bool Interactive, Vector3D? CenterFocus, double CenterFocusDistance);

    private sealed record Work(Request Request, TaskCompletionSource<Frame> Completion);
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
    private double _failedFineTolerance;
    private SourceBlock[]? _sourceBlocks;
    private const double InteractiveCachePixelError = 0.5;
    private const double DetailedCachePixelError = 0.2;

    private readonly record struct PreviewVertex(Vector3D Position, bool Rapid, bool StartsStroke);
    private readonly record struct SourceBlock(int First, int Count, Vector3D Min, Vector3D Max);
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
        lock (_gate)
        {
            if (_disposed) { completion.SetCanceled(); return completion.Task; }
            _pending?.Completion.TrySetCanceled();
            _pending = new Work(request, completion);
            _signal.Set();
        }
        return completion.Task;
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
                    // Finish a reusable model-space cache across camera changes;
                    // changing the actual program or unloading cancels it.
                    work.Request.ProgramCancellation.ThrowIfCancellationRequested();
                    EnsureInteractionPath(work.Request.Program, work.Request.ProgramCancellation);
                    work.Request.Cancellation.ThrowIfCancellationRequested();
                    EnsureFineInteractionPath(work.Request);
                    work.Request.Cancellation.ThrowIfCancellationRequested();
                    work.Completion.TrySetResult(Render(work.Request));
                }
                catch (OperationCanceledException) { work.Completion.TrySetCanceled(); }
                catch (Exception error) { work.Completion.TrySetException(error); }
            }
        }
        finally { _signal.Dispose(); }
    }

    private void EnsureInteractionPath(GCodeProgram program, CancellationToken token)
    {
        if (ReferenceEquals(_cachedProgram, program)) return;
        _cachedProgram = null;
        _interactionPath = null;
        _interactionError = 0;
        _fineInteractionPath = null;
        _fineInteractionError = 0;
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

    private void EnsureFineInteractionPath(Request request)
    {
        if (!request.Interactive || request.Program.Segments.Count < 30_000
            || _interactionPath is not null && CacheFitsProjection(_interactionError, request.Scale, true)
            || _fineInteractionPath is not null && CacheFitsProjection(_fineInteractionError, request.Scale, true)) return;
        // Build on this worker once, then reuse in every orientation. Half the current budget leaves
        // room for further zooming without rebuilding on every wheel tick. Geometry is never relaxed
        // to fit the memory budget: an over-budget cache falls back to the full source path instead.
        double tolerance = InteractiveCachePixelError / request.Scale / 2;
        if (!double.IsFinite(tolerance) || tolerance <= 0 || tolerance <= _failedFineTolerance) return;
        try
        {
            _fineInteractionPath = BuildInteractionPath(request.Program, tolerance, 320_000, request.ProgramCancellation);
            _fineInteractionError = tolerance;
        }
        catch (CacheBudgetException)
        {
            // A denser cache cannot remedy an exceeded vertex budget. Do not repeat this expensive
            // attempt during every drag frame; a coarser future request may still be worth trying.
            _failedFineTolerance = Math.Max(_failedFineTolerance, tolerance);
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
        var maximumDimension = request.Interactive ? 640 : 1920;
        var pixelScale = Math.Min(1, Math.Min(maximumDimension / Math.Max(request.Width, request.Height),
            Math.Sqrt(2_000_000 / (request.Width * request.Height))));
        int width = Math.Max(1, (int)Math.Ceiling(request.Width * pixelScale));
        int height = Math.Max(1, (int)Math.Ceiling(request.Height * pixelScale));
        // Rounded bitmap dimensions must map back to the exact requested logical rectangle. Using
        // the unrounded scale in both axes makes the stretched image drift from grid/tool markers.
        double pixelScaleX = width / request.Width, pixelScaleY = height / request.Height;
        pixelScale = Math.Min(pixelScaleX, pixelScaleY);
        var raster = new PathRaster(width, height, pixelScale, token);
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
        bool rapid = false, hasPrevious = false;
        Vector3D previous = default;
        double dashDistance = 0;
        var reducer = new PolylineReducer(screenTolerance * pixelScale, token, point =>
        {
            if (hasPrevious) raster.DrawLine(previous.X, previous.Y, point.X, point.Y, rapid, ref dashDistance);
            previous = point;
            hasPrevious = true;
        });
        Vector3D Project(Vector3D position) => ProjectToRaster(position, request, pixelScaleX, pixelScaleY);
        void Start(Vector3D point, bool isRapid)
        {
            reducer.Finish();
            rapid = isRapid;
            dashDistance = 0;
            hasPrevious = false;
            reducer.Start(Project(point));
        }
        if (cachedPath is not null)
        {
            int count = 0;
            foreach (var vertex in cachedPath)
            {
                if ((count++ & 1023) == 0) token.ThrowIfCancellationRequested();
                if (vertex.StartsStroke) Start(vertex.Position, vertex.Rapid);
                else reducer.Add(Project(vertex.Position));
            }
        }
        else if (_sourceBlocks is { } blocks)
        {
            // Cull whole source blocks only when all eight projected bounds corners are outside one
            // viewport side. Include reducer deviation and raster bleed so edge crossings survive.
            double margin = screenTolerance + 2 / pixelScale;
            WalkVisibleBlocks(request.Program.Segments, blocks, block => IntersectsViewport(block, request, margin),
                token, Start, point => reducer.Add(Project(point)));
        }
        else WalkSource(request.Program, token, Start, point => reducer.Add(Project(point)));
        reducer.Finish();
        token.ThrowIfCancellationRequested();
        var cuts = raster.Bitmap(false);
        var rapids = raster.Bitmap(true);
        var focus = FindCenterFocus(request.Program.Segments, _sourceBlocks, request, token);
        return new Frame(cuts, rapids, raster.SegmentCount, screenTolerance + cacheError,
            watch.Elapsed.TotalMilliseconds, request.Interactive, focus.Position, focus.Distance);
    }

    private static Vector3D Position(AxisPosition point) => new(point.X, point.Y, point.Z);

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
        Func<SourceBlock, bool> visible, CancellationToken token, Action<Vector3D, bool> start, Action<Vector3D> add)
    {
        Vector3D previous = default;
        bool hadPrevious = false, wasRapid = false;
        foreach (var block in blocks)
        {
            token.ThrowIfCancellationRequested();
            if (!visible(block))
            {
                // Restart when the source re-enters view. Never join across hidden or disconnected
                // geometry. Rapid dash phase restarts here, but every visible stroke remains intact.
                hadPrevious = false;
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

    /// <summary>Cancelable antialiased coverage rasterization; native WPF never sees the huge path.</summary>
    private sealed class PathRaster(int width, int height, double pixelScale, CancellationToken token)
    {
        private readonly byte[] _cuts = new byte[width * height];
        private readonly byte[] _rapids = new byte[width * height];
        private int _operations;
        internal int SegmentCount { get; private set; }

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
                Plot((int)Math.Round(steep ? y0 : x0), (int)Math.Round(steep ? x0 : y0), 180, coverage);
                return;
            }
            double slope = Math.Abs(dx) > 0.000001 ? dy / dx : 0;
            double cosine = Math.Abs(dx) / length;
            double support = (halfWidth + 0.5) / Math.Max(0.707, cosine);
            for (int x = (int)Math.Floor(x0 - halfWidth); x <= (int)Math.Ceiling(x1 + halfWidth); x++)
            {
                if ((_operations++ & 4095) == 0) token.ThrowIfCancellationRequested();
                double along = Math.Clamp((x - x0) / Math.Max(dx, 0.000001), 0, 1);
                double travelled = (reversed ? 1 - along : along) * length;
                if (rapid && ((phase + travelled) / pixelScale) % 7 >= 4) continue;
                double y = y0 + (x - x0) * slope;
                for (int row = (int)Math.Floor(y - support); row <= (int)Math.Ceiling(y + support); row++)
                {
                    double t = Math.Clamp(((x - x0) * dx + (row - y0) * dy) / (length * length), 0, 1);
                    double px = x0 + t * dx, py = y0 + t * dy;
                    double distance = Math.Sqrt((x - px) * (x - px) + (row - py) * (row - py));
                    double amount = Math.Clamp(halfWidth + 0.5 - distance, 0, 1);
                    if (amount > 0) Plot(steep ? row : x, steep ? x : row, (byte)Math.Round(amount * 255), coverage);
                }
            }
        }

        private void Plot(int x, int y, byte amount, byte[] coverage)
        {
            if ((uint)x >= width || (uint)y >= height) return;
            int index = y * width + x;
            if (amount > coverage[index]) coverage[index] = amount;
        }

        private static bool Clip(double direction, double distance, ref double first, ref double last)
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
            _pending?.Completion.TrySetCanceled();
            _pending = null;
            _signal.Set();
        }
    }
}
