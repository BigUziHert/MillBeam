using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    private static async Task ValidateGpuRapidResolutionCancellationAsync(ToolpathViewer viewer, Action<bool, string> check)
    {
        var renderer = viewer._gpuRenderer!;
        viewer.PanInteractive(5, -3);
        viewer.EndInteractiveRender();
        viewer.UpdateScale();
        var camera = viewer.CurrentCamera();
        var dpi = VisualTreeHelper.GetDpi(viewer);
        int width = Math.Max(1, (int)Math.Round(camera.Width * dpi.DpiScaleX / 2));
        int height = Math.Max(1, (int)Math.Round(camera.Height * dpi.DpiScaleY / 2));
        double scale = Math.Min(width / camera.Width, height / camera.Height);
        var layer = new ToolpathRenderWorker.RapidLayer(width, height, scale);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(viewer._programRenderCancellation.Token);
        var work = new GpuRapidWork(renderer, layer, camera, dpi.DpiScaleX, dpi.DpiScaleY,
            (width, height, scale), ++viewer.RequestedRenderVersion, viewer.DesiredViewVersion, cancellation);
        viewer._gpuRapidWork = work;
        viewer.ScheduleGpuFrame();
        var oldWaiter = viewer._renderTask;
        viewer.RequestPathRender();
        var joinWaiter = viewer._renderTask;
        check(cancellation.IsCancellationRequested && oldWaiter.IsCompleted && !joinWaiter.IsCompleted
            && ReferenceEquals(viewer._gpuRapidWork, work),
            "switching from reduced to full resolution cancels once and retains a waiter for the worker join");
        bool stable = true;
        for (int request = 0; request < 32; request++)
        {
            viewer.RequestPathRender();
            stable &= ReferenceEquals(viewer._renderTask, joinWaiter) && !joinWaiter.IsCompleted;
        }
        check(stable && ReferenceEquals(viewer._gpuRapidWork, work),
            "repeated requests for a new rapid resolution preserve the same join waiter instead of waking a cancellation loop");
        // Use the real async cancellation/completion path. Its Background dispatcher
        // continuation must get time to clear ownership and schedule final detail.
        var joined = viewer.PrepareGpuRapidsAsync(work);
        await Task.WhenAll(joined, viewer.WaitForRenderAsync()).WaitAsync(TimeSpan.FromSeconds(10));
        check(viewer.UsesGpuRendering && viewer._gpuRapidWork is null && !viewer.RenderPending
            && viewer.PublishedViewVersion == viewer.DesiredViewVersion && viewer.GpuRapidRasterFullResolution
            && viewer.GpuRapidRasterWidth == (int)Math.Round(camera.Width * dpi.DpiScaleX)
            && viewer.GpuRapidRasterHeight == (int)Math.Round(camera.Height * dpi.DpiScaleY),
            "canceled reduced preparation joins and publishes full-resolution final detail without starving its completion callback");
    }

    private static void ValidateJoinedGpuRapidCacheRecovery(ToolpathViewer viewer, Action<bool, string> check)
    {
        var fullCache = viewer._gpuFullRapidCache ?? throw new InvalidOperationException("The full rapid cache was not initialized.");
        var oldWork = viewer._gpuRapidWork;
        var renderer = viewer._gpuRenderer!;
        var camera = viewer.CurrentCamera();
        var dpi = VisualTreeHelper.GetDpi(viewer);
        using var cancellation = new CancellationTokenSource();
        var work = new GpuRapidWork(renderer, fullCache.Layer, camera, dpi.DpiScaleX, dpi.DpiScaleY,
            fullCache.Size, viewer.RequestedRenderVersion, viewer.DesiredViewVersion, cancellation);
        try
        {
            viewer._gpuRapidWork = work;
            viewer.InvalidateGpuRapidFrame();
            viewer.RestoreJoinedGpuRapidCache(work);
            check(viewer._gpuFullRapidCache is null && ReferenceEquals(viewer._gpuRapidWork, work),
                "canceled rapid buffers cannot re-enter the cache before their preparation has joined");
            work.Ready = true;
            viewer.RestoreJoinedGpuRapidCache(work);
            check(ReferenceEquals(viewer._gpuFullRapidCache?.Layer, fullCache.Layer),
                "joined canceled rapid preparation restores its retained buffers into an empty resolution slot");
            var replacement = new GpuRapidLayerCache(fullCache.Layer,
                (fullCache.Size.Width + 1, fullCache.Size.Height, fullCache.Size.Scale));
            viewer._gpuFullRapidCache = replacement;
            viewer.RestoreJoinedGpuRapidCache(work);
            check(ReferenceEquals(viewer._gpuFullRapidCache, replacement),
                "joined canceled work never replaces a newer cached viewport size");
            viewer._gpuFullRapidCache = null;
            viewer._gpuRapidWork = null;
            viewer.RestoreJoinedGpuRapidCache(work);
            check(viewer._gpuFullRapidCache is null,
                "an obsolete completed rapid request cannot repopulate a replacement program's cache");
            viewer._gpuRapidWork = work;
            viewer._gpuRenderer = null;
            viewer.RestoreJoinedGpuRapidCache(work);
            check(viewer._gpuFullRapidCache is null,
                "a reset or disposed renderer prevents completed rapid buffers returning to the cache");
            viewer._gpuRenderer = renderer;
            viewer._gpuRapidWork = work with { Renderer = null! };
            viewer.RestoreJoinedGpuRapidCache(viewer._gpuRapidWork);
            check(viewer._gpuFullRapidCache is null,
                "completed rapid work belonging to another renderer cannot enter the current renderer's cache");
        }
        finally
        {
            viewer._gpuRenderer = renderer;
            viewer._gpuRapidWork = oldWork;
            viewer._gpuFullRapidCache = fullCache;
        }
    }

    private static async Task ValidateGpuRapidPublicationAsync(ToolpathViewer viewer, Action<bool, string> check)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var backBufferField = typeof(WriteableBitmap).GetField("_pBackBuffer", fields);
        var completedField = typeof(WriteableBitmap).GetField("_copyCompletedEvent", fields);
        var lockCountField = typeof(WriteableBitmap).GetField("_lockCount", fields);
        var canWriteField = typeof(D3DImage).GetField("_canWriteEvent", fields);
        var renderer = viewer._gpuRenderer!;
        var dpi = VisualTreeHelper.GetDpi(viewer);
        var nextCamera = viewer.CurrentCamera() with { PanX = viewer.CurrentCamera().PanX + 17, PanY = viewer.CurrentCamera().PanY - 9 };
        int width = (int)Math.Round(nextCamera.Width * dpi.DpiScaleX), height = (int)Math.Round(nextCamera.Height * dpi.DpiScaleY);
        double scale = Math.Min(width / nextCamera.Width, height / nextCamera.Height);
        var layer = new ToolpathRenderWorker.RapidLayer(width, height, scale);
        await Task.Run(() => layer.Prepare(renderer.Rapids, nextCamera, CancellationToken.None));
        layer.Image.Lock(); layer.Image.Unlock();
        if (backBufferField?.GetValue(layer.Image) is not { } backBuffer
            || completedField?.GetValue(layer.Image) is not ManualResetEvent completed
            || lockCountField is null || canWriteField?.GetValue(renderer.Image) is not ManualResetEvent canWrite)
        {
            check(true, "SKIP deterministic rapid publication contention: this WPF version exposes no compatible bitmap/compositor fields");
            return;
        }
        renderer.Image.Lock(); renderer.Image.Unlock();
        var cutPixels = renderer.CopyPixelsForChecks();
        var oldCamera = viewer.GetPublishedPathCamera();
        long publishedVersion = viewer.PublishedRenderVersion;
        long rapidMisses = viewer.RapidPublicationLockMissCount, gpuMisses = viewer.GpuSurfaceLockMissCount;
        viewer.PanInteractive(17, -9);
        viewer.UpdateScale();
        check(SameProjection(viewer.CurrentCamera(), nextCamera), "the deterministic publication fixture prepares the requested camera");
        var work = new GpuRapidWork(renderer, layer, nextCamera, dpi.DpiScaleX, dpi.DpiScaleY,
            (width, height, scale), ++viewer.RequestedRenderVersion, viewer.DesiredViewVersion,
            CancellationTokenSource.CreateLinkedTokenSource(viewer._programRenderCancellation.Token)) { Ready = true };
        viewer._gpuRapidWork = work;
        viewer._insideGpuFrame = true;
        try
        {
            // Emulate a pending WPF front-buffer copy using the real bitmap event.
            // Do not pump the dispatcher until the saved handle/event are restored.
            try
            {
                completed.Reset();
                backBufferField.SetValue(layer.Image, null);
                var watch = Stopwatch.StartNew();
                bool first = viewer.TryRequestGpuRender(), second = viewer.TryRequestGpuRender();
                check(first && second && watch.Elapsed < TimeSpan.FromMilliseconds(100)
                    && viewer.RapidPublicationLockMissCount == rapidMisses + 2
                    && Convert.ToUInt32(lockCountField.GetValue(layer.Image)) == 0,
                    "consecutive busy rapid bitmaps return immediately without leaking a nested lock");
                check(viewer.PublishedRenderVersion == publishedVersion && viewer.GetPublishedPathCamera() == oldCamera
                    && ReferenceEquals(viewer._gpuRapidWork, work) && !work.Cancellation.IsCancellationRequested
                    && cutPixels.SequenceEqual(renderer.CopyPixelsForChecks()),
                    "busy rapid publication retains prepared work and leaves GPU pixels and the published camera unchanged");
            }
            finally { backBufferField.SetValue(layer.Image, backBuffer); completed.Set(); }
            try
            {
                canWrite.Reset();
                bool handled = viewer.TryRequestGpuRender();
                check(handled && viewer.GpuSurfaceLockMissCount == gpuMisses + 1
                    && Convert.ToUInt32(lockCountField.GetValue(layer.Image)) == 0
                    && viewer.PublishedRenderVersion == publishedVersion && ReferenceEquals(viewer._gpuRapidWork, work),
                    "a busy GPU surface releases the already-acquired rapid lock without publishing or discarding prepared work");
            }
            finally { canWrite.Set(); }
            check(viewer.TryRequestGpuRender() && viewer.PublishedRenderVersion == work.Version
                && viewer._gpuRapidWork is null && viewer.GetPublishedPathCamera() == nextCamera
                && viewer._gpuRapidCamera == nextCamera && Convert.ToUInt32(lockCountField.GetValue(layer.Image)) == 0,
                "publication recovers after both compositor stalls with matching rapid and cut cameras and balanced locks");
            check(double.IsFinite(viewer.LastRapidPublicationLockMilliseconds)
                && viewer.MaximumRapidPublicationLockMilliseconds >= viewer.LastRapidPublicationLockMilliseconds
                && double.IsFinite(viewer.LastRapidPublicationCopyMilliseconds)
                && viewer.MaximumRapidPublicationCopyMilliseconds >= viewer.LastRapidPublicationCopyMilliseconds,
                "publication diagnostics retain bounded finite lock and copy timing scalars");
        }
        finally { viewer._insideGpuFrame = false; }
        await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
