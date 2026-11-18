using System.Windows.Media.Media3D;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    private FocusIndex? _preparedFocusIndex;
    private FocusIndex? _focusIndex;

    // The UI publishes an already complete immutable index; the worker snapshots it
    // before a query and verifies source identity before using any of its bounds.
    internal void SetPreparedFocusIndex(FocusIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        lock (_gate)
        {
            if (!_disposed) Volatile.Write(ref _preparedFocusIndex, index);
        }
    }

    internal readonly record struct FocusBounds(int First, int Count, Vector3D Min, Vector3D Max);

    // Fifteen binary-tree nodes cover eight 64-source-segment leaves within one
    // legacy 512-segment block. No source geometry or sorted segment list is copied.
    internal sealed class FocusIndexBuilder
    {
        private const int BlockSize = 512, LeafSize = 64, NodesPerBlock = 15;
        private readonly IReadOnlyList<ToolpathSegment> _segments;
        private readonly CancellationToken _token;
        private readonly FocusBounds[] _legacy, _nodes;
        private Vector3D _blockMin, _blockMax, _leafMin, _leafMax;
        private int _next, _leafFirst;
        private bool _leafHasCuts, _completed;

        internal FocusIndexBuilder(GCodeProgram program, CancellationToken token)
            : this(program.Segments, token) { }

        internal FocusIndexBuilder(IReadOnlyList<ToolpathSegment> segments, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(segments);
            token.ThrowIfCancellationRequested();
            _segments = segments;
            _token = token;
            int blocks = checked((segments.Count + BlockSize - 1) / BlockSize);
            _legacy = new FocusBounds[blocks];
            _nodes = new FocusBounds[checked(blocks * NodesPerBlock)];
        }

        // Feed the existing CPU geometry-conversion pass in original source order.
        internal void AddSegment(ToolpathSegment segment)
        {
            if (_completed || _next >= _segments.Count)
                throw new InvalidOperationException("Focus index received too many source segments.");
            if ((_next & (LeafSize - 1)) == 0)
            {
                _token.ThrowIfCancellationRequested();
                _leafFirst = _next;
                _leafHasCuts = false;
            }
            if ((_next & (BlockSize - 1)) == 0)
                _blockMin = _blockMax = Position(segment.Start);
            Include(ref _blockMin, ref _blockMax, segment.Start);
            Include(ref _blockMin, ref _blockMax, segment.End);
            if (!segment.Rapid)
            {
                if (!_leafHasCuts) _leafMin = _leafMax = Position(segment.Start);
                _leafHasCuts = true;
                Include(ref _leafMin, ref _leafMax, segment.Start);
                Include(ref _leafMin, ref _leafMax, segment.End);
            }
            int block = _next / BlockSize;
            _next++;
            if ((_next & (LeafSize - 1)) == 0 || _next == _segments.Count)
            {
                int leaf = (_leafFirst % BlockSize) / LeafSize;
                _nodes[block * NodesPerBlock + 7 + leaf] = _leafHasCuts
                    ? new FocusBounds(_leafFirst, _next - _leafFirst, _leafMin, _leafMax) : default;
            }
            if ((_next & (BlockSize - 1)) == 0 || _next == _segments.Count)
            {
                int first = block * BlockSize;
                _legacy[block] = new FocusBounds(first, _next - first, _blockMin, _blockMax);
                int nodeBase = block * NodesPerBlock;
                for (int node = 6; node >= 0; node--)
                    _nodes[nodeBase + node] = Union(_nodes[nodeBase + node * 2 + 1], _nodes[nodeBase + node * 2 + 2]);
            }
        }

        internal FocusIndex Complete()
        {
            _token.ThrowIfCancellationRequested();
            if (_completed || _next != _segments.Count)
                throw new InvalidOperationException("Focus index must receive each source segment exactly once.");
            _completed = true;
            return new FocusIndex(_segments, _legacy, _nodes);
        }

        private static void Include(ref Vector3D minimum, ref Vector3D maximum, AxisPosition point)
        {
            minimum.X = Math.Min(minimum.X, point.X); minimum.Y = Math.Min(minimum.Y, point.Y); minimum.Z = Math.Min(minimum.Z, point.Z);
            maximum.X = Math.Max(maximum.X, point.X); maximum.Y = Math.Max(maximum.Y, point.Y); maximum.Z = Math.Max(maximum.Z, point.Z);
        }

        private static FocusBounds Union(FocusBounds left, FocusBounds right)
        {
            if (left.Count == 0) return right;
            if (right.Count == 0) return left;
            return new FocusBounds(left.First, right.First + right.Count - left.First,
                new Vector3D(Math.Min(left.Min.X, right.Min.X), Math.Min(left.Min.Y, right.Min.Y), Math.Min(left.Min.Z, right.Min.Z)),
                new Vector3D(Math.Max(left.Max.X, right.Max.X), Math.Max(left.Max.Y, right.Max.Y), Math.Max(left.Max.Z, right.Max.Z)));
        }
    }

    internal sealed class FocusIndex
    {
        private readonly IReadOnlyList<ToolpathSegment> _segments;
        private readonly FocusBounds[] _legacy, _nodes;

        internal FocusIndex(IReadOnlyList<ToolpathSegment> segments, FocusBounds[] legacy, FocusBounds[] nodes)
        {
            _segments = segments; _legacy = legacy; _nodes = nodes;
        }

        internal bool Matches(GCodeProgram program) => ReferenceEquals(_segments, program.Segments);

        internal bool HasVisibleCut(Request request)
        {
            for (int tree = 0; tree < _nodes.Length; tree += 15)
            {
                request.Cancellation.ThrowIfCancellationRequested();
                request.ProgramCancellation.ThrowIfCancellationRequested();
                if (!Overlaps(_nodes[tree])) continue;
                for (int leaf = tree + 7; leaf < tree + 15; leaf++)
                {
                    var bounds = _nodes[leaf];
                    if (Overlaps(bounds) && ToolpathRenderWorker.HasVisibleCut(request, bounds.First, bounds.Count)) return true;
                }
            }
            return false;

            bool Overlaps(FocusBounds bounds) => bounds.Count > 0 && IntersectsViewport(AsSourceBlock(bounds),
                request, 2 + ProjectionRoundoffGuard(bounds, request));
        }
        internal long BoundsBytes => (long)(_legacy.Length + _nodes.Length) * 56;

        internal Focus Query(Request request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            request.ProgramCancellation.ThrowIfCancellationRequested();
            const double radius = 24, distanceTieSquared = 1e-10;
            double centerX = request.Width / 2, centerY = request.Height / 2;
            double closestSquared = radius * radius, frontmostDepth = double.NegativeInfinity;
            var direction = Vector3D.CrossProduct(request.Right, request.Up);
            Vector3D? focus = null;
            int inspectedSegments = 0, directBlocksRemaining = 0;
            for (int block = 0; block < _legacy.Length; block++)
            {
                token.ThrowIfCancellationRequested();
                request.ProgramCancellation.ThrowIfCancellationRequested();
                var legacy = AsSourceBlock(_legacy[block]);
                // Preserve the old block-admission calculation, including its rounding,
                // before conservatively refining only the blocks the old query visits.
                if (!IntersectsRectangle(legacy, request, centerX - radius, centerY - radius, centerX + radius, centerY + radius)) continue;
                if (directBlocksRemaining > 0)
                {
                    directBlocksRemaining--;
                    Inspect(legacy.First, legacy.Count);
                }
                else
                {
                    inspectedSegments = 0;
                    Visit(block * 15, 0);
                    // Overlapping geometry can make every fine bound intersect.
                    // If refinement saved less than a quarter of the source scan,
                    // skip its overhead for the next sixteen admitted blocks, then
                    // sample again. This only changes how many candidates we inspect;
                    // all inspected candidates remain in their original source order.
                    if (inspectedSegments * 4 >= legacy.Count * 3) directBlocksRemaining = 16;
                }
            }
            return new Focus(focus, focus.HasValue ? Math.Sqrt(closestSquared) : double.PositiveInfinity);

            void Visit(int nodeBase, int node)
            {
                token.ThrowIfCancellationRequested();
                request.ProgramCancellation.ThrowIfCancellationRequested();
                var bounds = _nodes[nodeBase + node];
                if (bounds.Count == 0) return;
                double guard = ProjectionRoundoffGuard(bounds, request);
                if (double.IsFinite(guard) && guard <= 1 && double.IsFinite(closestSquared))
                {
                    // A frontmost tie may increase the winning squared distance by
                    // 1e-10. Keep that entire allowance; never reorder candidates.
                    double searchRadius = focus.HasValue ? Math.Sqrt(Math.Min(radius * radius, closestSquared + distanceTieSquared)) : radius;
                    double margin = searchRadius + guard;
                    if (!IntersectsRectangle(AsSourceBlock(bounds), request,
                        centerX - margin, centerY - margin, centerX + margin, centerY + margin)) return;
                }
                // Large/nonfinite arithmetic guards retain the exact source scan.
                if (node < 7)
                {
                    Visit(nodeBase, node * 2 + 1);
                    Visit(nodeBase, node * 2 + 2);
                    return;
                }
                Inspect(bounds.First, bounds.Count);
            }

            void Inspect(int first, int count)
            {
                inspectedSegments += count;
                for (int index = first; index < first + count; index++)
                {
                    if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                    var segment = _segments[index];
                    if (segment.Rapid) continue;
                    var start = Position(segment.Start);
                    var span = Position(segment.End) - start;
                    var projected = ProjectToRaster(start, request, 1, 1);
                    double x = projected.X - centerX, y = projected.Y - centerY;
                    double dx = Vector3D.DotProduct(span, request.Right) * request.Scale;
                    double dy = -Vector3D.DotProduct(span, request.Up) * request.Scale;
                    double lengthSquared = dx * dx + dy * dy;
                    double fraction = lengthSquared > 1e-20 ? Math.Clamp(-(x * dx + y * dy) / lengthSquared, 0, 1)
                        : Vector3D.DotProduct(span, direction) > 0 ? 1 : 0;
                    double nearestX = x + dx * fraction, nearestY = y + dy * fraction;
                    double squaredDistance = nearestX * nearestX + nearestY * nearestY;
                    if (squaredDistance > radius * radius) continue;
                    var point = start + span * fraction;
                    double depth = Vector3D.DotProduct(point - request.Center, direction);
                    if (focus.HasValue && squaredDistance >= closestSquared - distanceTieSquared
                        && (Math.Abs(squaredDistance - closestSquared) > distanceTieSquared || depth <= frontmostDepth)) continue;
                    focus = point;
                    closestSquared = squaredDistance;
                    frontmostDepth = depth;
                }
            }
        }

        private static SourceBlock AsSourceBlock(FocusBounds bounds) => new(bounds.First, bounds.Count, bounds.Min, bounds.Max);

        private static double ProjectionRoundoffGuard(FocusBounds bounds, Request request)
        {
            // Bounding endpoints and interpolating projected spans use different
            // floating-point operation sequences. Inflate by a deliberately loose
            // absolute operation-error bound, including center/pan cancellation.
            // The 128-epsilon budget exceeds all subtract/dot/scale/add operations
            // in both paths; interpolation stays within [0,1]. If arithmetic is
            // too large for a useful bound, skip refinement rather than risk a miss.
            const double roundoff = 128 * 2.2204460492503131e-16;
            double x = Math.Max(Math.Abs(bounds.Min.X), Math.Abs(bounds.Max.X)) + Math.Abs(request.Center.X);
            double y = Math.Max(Math.Abs(bounds.Min.Y), Math.Abs(bounds.Max.Y)) + Math.Abs(request.Center.Y);
            double z = Math.Max(Math.Abs(bounds.Min.Z), Math.Abs(bounds.Max.Z)) + Math.Abs(request.Center.Z);
            // Parser coordinates are bounded to 1e6 mm. Retain the source scan
            // for unsupported huge operands too: span subtraction may overflow
            // before multiplication by a tiny scale makes the projection finite.
            if (Math.Max(x, Math.Max(y, z)) > 1e150) return double.PositiveInfinity;
            double right = x * Math.Abs(request.Right.X) + y * Math.Abs(request.Right.Y) + z * Math.Abs(request.Right.Z);
            double up = x * Math.Abs(request.Up.X) + y * Math.Abs(request.Up.Y) + z * Math.Abs(request.Up.Z);
            double magnitude = Math.Max(right, up) * Math.Abs(request.Scale)
                + Math.Abs(request.Width) + Math.Abs(request.Height) + Math.Abs(request.PanX) + Math.Abs(request.PanY) + 1;
            return Math.Max(1e-9, magnitude * roundoff);
        }
    }
}
