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
        double Milliseconds, bool Interactive);

    private sealed record Work(Request Request, TaskCompletionSource<Frame> Completion);
    private readonly object _gate = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private Work? _pending;
    private bool _disposed;
    private GCodeProgram? _cachedProgram;
    private PreviewVertex[]? _interactionPath;
    private double _interactionError;

    private readonly record struct PreviewVertex(Vector3D Position, bool Rapid, bool StartsStroke);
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
        if (program.Segments.Count >= 30_000)
        {
            var extent = Position(program.Max) - Position(program.Min);
            var tolerance = Math.Max(0.000001, extent.Length / 5_000);
            for (int pass = 0; pass < 5; pass++, tolerance *= 2)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var points = new List<PreviewVertex>(Math.Min(80_000, program.Segments.Count));
                    bool rapid = false, startsStroke = true;
                    var reducer = new PolylineReducer(tolerance, token, position =>
                    {
                        if (points.Count == 80_000) throw new CacheBudgetException();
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
                    _interactionPath = points.ToArray();
                    _interactionError = tolerance;
                    break;
                }
                catch (CacheBudgetException) { /* Increase display tolerance, never skip source strokes. */ }
            }
        }
        _cachedProgram = program;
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
        var raster = new PathRaster(width, height, pixelScale, token);
        var screenTolerance = request.Interactive ? 1.5 : 0.65;
        var cacheError = _interactionError * request.Scale;
        bool useCache = _interactionPath is not null && (request.Interactive || cacheError <= 0.2);
        bool rapid = false, hasPrevious = false;
        Vector3D previous = default;
        double dashDistance = 0;
        var reducer = new PolylineReducer(screenTolerance * pixelScale, token, point =>
        {
            if (hasPrevious) raster.DrawLine(previous.X, previous.Y, point.X, point.Y, rapid, ref dashDistance);
            previous = point;
            hasPrevious = true;
        });
        Vector3D Project(Vector3D position)
        {
            var relative = position - request.Center;
            return new Vector3D((request.Width / 2 + request.PanX + Vector3D.DotProduct(relative, request.Right) * request.Scale) * pixelScale,
                (request.Height / 2 + request.PanY - Vector3D.DotProduct(relative, request.Up) * request.Scale) * pixelScale, 0);
        }
        void Start(Vector3D point, bool isRapid)
        {
            reducer.Finish();
            rapid = isRapid;
            dashDistance = 0;
            hasPrevious = false;
            reducer.Start(Project(point));
        }
        if (useCache)
        {
            int count = 0;
            foreach (var vertex in _interactionPath!)
            {
                if ((count++ & 1023) == 0) token.ThrowIfCancellationRequested();
                if (vertex.StartsStroke) Start(vertex.Position, vertex.Rapid);
                else reducer.Add(Project(vertex.Position));
            }
        }
        else WalkSource(request.Program, token, Start, point => reducer.Add(Project(point)));
        reducer.Finish();
        token.ThrowIfCancellationRequested();
        var cuts = raster.Bitmap(false);
        var rapids = raster.Bitmap(true);
        return new Frame(cuts, rapids, raster.SegmentCount, screenTolerance + (useCache ? cacheError : 0),
            watch.Elapsed.TotalMilliseconds, request.Interactive);
    }

    private static Vector3D Position(AxisPosition point) => new(point.X, point.Y, point.Z);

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
