using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    internal sealed record Focus(Vector3D? Position, double Distance);

    internal Task<Focus> FocusAsync(Request request)
    {
        var completion = new TaskCompletionSource<Focus>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new Work(request, FocusCompletion: completion));
        return completion.Task;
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
