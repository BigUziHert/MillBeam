using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    internal sealed record Focus(Vector3D? Position, double Distance, bool NoVisibleCuts = false);

    internal Task<Focus> FocusAsync(Request request)
    {
        var completion = new TaskCompletionSource<Focus>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new Work(request, FocusCompletion: completion));
        return completion.Task;
    }

    private Focus ResolveOrbitFocus(Request request)
    {
        var focus = ResolveFocus(request);
        if (focus.Position.HasValue) return focus;
        // Only a gesture needs to distinguish a gap in visible geometry from
        // a completely empty view. Ordinary software frames do no extra scan.
        var index = _focusIndex;
        bool visible = index is not null && index.Matches(request.Program)
            ? index.HasVisibleCut(request)
            : HasVisibleCut(request, 0, request.Program.Segments.Count);
        return focus with { NoVisibleCuts = !visible };
    }

    private static bool HasVisibleCut(Request request, int first, int count)
    {
        for (int i = first; i < first + count; i++)
        {
            if ((i & 63) == 0)
            {
                request.Cancellation.ThrowIfCancellationRequested();
                request.ProgramCancellation.ThrowIfCancellationRequested();
            }
            var segment = request.Program.Segments[i];
            if (segment.Rapid) continue;
            var a = ProjectToRaster(Position(segment.Start), request, 1, 1);
            var b = ProjectToRaster(Position(segment.End), request, 1, 1);
            double begin = 0, end = 1;
            // Include the stroke fringe and retain segments crossing the view
            // even when neither endpoint is inside it.
            if (PathRaster.Clip(a.X - b.X, a.X + 2, ref begin, ref end)
                && PathRaster.Clip(b.X - a.X, request.Width + 2 - a.X, ref begin, ref end)
                && PathRaster.Clip(a.Y - b.Y, a.Y + 2, ref begin, ref end)
                && PathRaster.Clip(b.Y - a.Y, request.Height + 2 - a.Y, ref begin, ref end)) return true;
        }
        return false;
    }

    private Focus ResolveFocus(Request request)
    {
        request.ProgramCancellation.ThrowIfCancellationRequested();
        request.Cancellation.ThrowIfCancellationRequested();
        if (request.Program.Segments.Count < 30_000)
        {
            // Small programs historically scan without block admission. Even a
            // prepared index must not change its boundary-rounding semantics.
            var blocks = ReferenceEquals(_cachedProgram, request.Program) ? _sourceBlocks : null;
            var direct = FindCenterFocus(request.Program.Segments, blocks, request, request.Cancellation);
            request.ProgramCancellation.ThrowIfCancellationRequested();
            return new Focus(direct.Position, direct.Distance);
        }
        // GPU geometry preparation can provide this immutable index before the first
        // gesture. Fallback callers build it once on this worker, without display caches.
        var prepared = Volatile.Read(ref _preparedFocusIndex);
        if (prepared is not null && prepared.Matches(request.Program)) _focusIndex = prepared;
        if (_focusIndex is not null && _focusIndex.Matches(request.Program))
        {
            var indexed = _focusIndex.Query(request, request.Cancellation);
            request.ProgramCancellation.ThrowIfCancellationRequested();
            return indexed;
        }
        var builder = new FocusIndexBuilder(request.Program, request.ProgramCancellation);
        foreach (var segment in request.Program.Segments) builder.AddSegment(segment);
        _focusIndex = builder.Complete();
        var focus = _focusIndex.Query(request, request.Cancellation);
        request.ProgramCancellation.ThrowIfCancellationRequested();
        return focus;
    }
}
