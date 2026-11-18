using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    internal static async Task<IReadOnlyList<string>> ValidateAdaptiveGpuRapidRasterAsync()
    {
        var checks = new List<string>();
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Adaptive GPU rapid check: " + description);
            checks.Add(description);
        }
        foreach (var (width, height, dpiX, dpiY) in new[]
        {
            (2184d, 1061d, 1d, 1d), (1061d, 2184d, 1.5, 1.5),
            (1280d, 720d, 2d, 1.25), (639.2, 319.6, 1d, 1d)
        })
        {
            var full = GetGpuRapidRasterSize(width, height, dpiX, dpiY, false, 65_536, 2);
            Check(full.Width == (int)Math.Round(width * dpiX) && full.Height == (int)Math.Round(height * dpiY),
                $"{width}x{height} settled rapids retain full physical DPI dimensions");
            foreach (int processors in new[] { 1, 2, 3, 4, 8 })
            {
                var size = GetGpuRapidRasterSize(width, height, dpiX, dpiY, true, 65_536, processors);
                int maximum = processors <= 2 ? 640 : processors <= 4 ? 960 : int.MaxValue;
                Check(size.Width > 0 && size.Height > 0 && Math.Max(size.Width, size.Height) <= maximum
                    && size.Width <= full.Width && size.Height <= full.Height
                    && size.Scale == Math.Min(size.Width / width, size.Height / height)
                    && (processors <= 4 || size == full),
                    $"{processors} logical CPUs select the bounded interactive rapid raster without changing the logical camera");
            }
            Check(GetGpuRapidRasterSize(width, height, dpiX, dpiY, true, 65_535, 2) == full,
                "rapid layers below the measured heavy-workload threshold keep full resolution during interaction");
        }

        var camera = new ToolpathCamera(default, new Vector3D(1, 0, 0), new Vector3D(0, 1, 0), 1, 0, 0, 1280, 720);
        var fullSize = GetGpuRapidRasterSize(camera.Width, camera.Height, 1.5, 1.5, false, 65_536, 2);
        var reducedSize = GetGpuRapidRasterSize(camera.Width, camera.Height, 1.5, 1.5, true, 65_536, 2);
        var viewer = new ToolpathViewer { ForceCpuRapids = true };
        var fullLayer = viewer.GetGpuRapidLayer(fullSize, true);
        var reducedLayer = viewer.GetGpuRapidLayer(reducedSize, false);
        Check(!ReferenceEquals(fullLayer, reducedLayer)
            && ReferenceEquals(fullLayer, viewer.GetGpuRapidLayer(fullSize, true))
            && ReferenceEquals(reducedLayer, viewer.GetGpuRapidLayer(reducedSize, false)),
            "repeated drag and release reuse separate full and reduced bitmap/coverage buffers");

        ToolpathGpuRapid[] horizontal = [new(new Vector3D(-500, 0, 0), new Vector3D(500, 0, 0), true)];
        await Task.Run(() => reducedLayer.Prepare(horizontal, camera, CancellationToken.None));
        reducedLayer.Publish();
        byte[] reducedPixels = Pixels(reducedLayer.Image);
        int AlphaAtLogical(double x, double y)
        {
            int px = (int)Math.Round(x * reducedSize.Width / camera.Width);
            int py = (int)Math.Round(y * reducedSize.Height / camera.Height);
            return reducedPixels[(py * reducedSize.Width + px) * 4 + 3];
        }
        Check(Enumerable.Range(0, 60).All(index => AlphaAtLogical(140 + index * 7 + 2, 360) > 0
                && AlphaAtLogical(140 + index * 7 + 5, 360) == 0),
            "reduced raster dashes retain their four-on/three-off spacing in logical viewport coordinates");
        Check(AlphaAtLogical(138, 360) == 0 && AlphaAtLogical(1142, 360) == 0,
            "reduced raster coverage stays bounded by the original projected endpoints");

        var segments = Enumerable.Range(0, 300).Select(index => new ToolpathGpuRapid(
            new Vector3D(Math.Sin(index * .19) * 700, Math.Cos(index * .17) * 400, index % 13),
            new Vector3D(Math.Cos(index * .23) * 700, Math.Sin(index * .31) * 400, index % 7), true)).ToArray();
        var reference = new ToolpathRenderWorker.RapidLayer(fullSize.Width, fullSize.Height, fullSize.Scale);
        var finalCamera = camera with { PanX = 57, PanY = -19, Scale = 1.7 };
        await Task.Run(() =>
        {
            fullLayer.Prepare(segments, camera, CancellationToken.None);
            reducedLayer.Prepare(segments, finalCamera, CancellationToken.None);
            fullLayer.Prepare(segments, finalCamera, CancellationToken.None);
            reference.Prepare(segments, finalCamera, CancellationToken.None);
        });
        fullLayer.Publish(); reference.Publish();
        Check(Pixels(fullLayer.Image).AsSpan().SequenceEqual(Pixels(reference.Image)),
            "the retained full-resolution layer restores every reference pixel after reduced interaction and camera changes");

        viewer.MarkInteractiveRender();
        long beforeRelease = viewer.DesiredViewVersion;
        viewer.EndInteractiveRender();
        Check(!viewer._interactiveRender && viewer._geometryDirty && viewer.DesiredViewVersion > beforeRelease
            && GetGpuRapidRasterSize(camera.Width, camera.Height, 1.5, 1.5, viewer._interactiveRender, 65_536, 2) == fullSize,
            "the existing detail-timer release path invalidates even an unchanged camera and requests full rapid resolution");

        // Exercise the ownership state without a native device. The existing parallel
        // cancellation checks separately prove every preparation worker is joined.
        var cancellation = new CancellationTokenSource();
        var work = new GpuRapidWork(null!, reducedLayer, finalCamera, 1.5, 1.5, reducedSize, 1, 1, cancellation);
        viewer._gpuRapidWork = work;
        viewer.InvalidateGpuRapidFrame();
        Check(cancellation.IsCancellationRequested && ReferenceEquals(viewer._gpuRapidWork, work)
            && viewer._gpuReducedRapidCache is null && ReferenceEquals(viewer._gpuFullRapidCache?.Layer, fullLayer),
            "canceling a nonready reduced preparation evicts its buffers while retaining ownership until completion");
        var replacement = viewer.GetGpuRapidLayer(reducedSize, false);
        Check(!ReferenceEquals(replacement, reducedLayer),
            "an evicted canceled layer cannot be returned by the reusable resolution cache");
        viewer._gpuRapidWork = null; cancellation.Dispose();
        var readyCancellation = new CancellationTokenSource();
        viewer._gpuRapidWork = new GpuRapidWork(null!, replacement, finalCamera, 1.5, 1.5, reducedSize, 2, 2, readyCancellation) { Ready = true };
        viewer.InvalidateGpuRapidFrame();
        Check(viewer._gpuRapidWork is null && ReferenceEquals(viewer._gpuReducedRapidCache?.Layer, replacement),
            "canceling an already-joined ready frame retains its reusable resolution buffers");
        viewer.ResetGpuRenderer();
        Check(viewer._gpuFullRapidCache is null && viewer._gpuReducedRapidCache is null,
            "program/device reset releases both cached rapid resolutions");
        return checks;

        static byte[] Pixels(BitmapSource image)
        {
            var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            return pixels;
        }
    }
}
