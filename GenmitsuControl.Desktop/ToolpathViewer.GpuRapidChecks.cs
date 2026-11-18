using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    internal static async Task<IReadOnlyList<string>> ValidateGpuRapidRenderingAsync()
    {
        var checks = new List<string>();
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("GPU rapid check failed: " + description);
            checks.Add(description);
        }
        static byte[] Pixels(BitmapSource image)
        {
            var result = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(result, image.PixelWidth * 4, 0);
            return result;
        }
        var samples = Enumerable.Range(0, 200).Select(i => new ToolpathGpuRapid(
            new Vector3D(i * 2 - 200, Math.Sin(i * .05) * 25, 0),
            new Vector3D(i * 2 - 198, Math.Sin((i + 1) * .05) * 25, 0), i % 13 == 0)).ToArray();
        var firstCamera = new ToolpathCamera(default, new Vector3D(1, 0, 0), new Vector3D(0, 1, 0), 1, 0, 0, 320, 200);
        var nextCamera = firstCamera with { PanX = 17, PanY = -9, Scale = 1.25 };
        var layer = new ToolpathRenderWorker.RapidLayer(320, 200, 1);
        var expected = new ToolpathRenderWorker.RapidLayer(320, 200, 1);
        layer.Render(samples, firstCamera);
        var oldPixels = Pixels(layer.Image);
        expected.Render(samples, nextCamera);
        await Task.Run(() => layer.Prepare(samples, nextCamera, CancellationToken.None));
        Check(oldPixels.SequenceEqual(Pixels(layer.Image)),
            "background rapid preparation preserves the displayed previous camera until publication");
        layer.Publish();
        Check(Pixels(expected.Image).SequenceEqual(Pixels(layer.Image)),
            "prepared rapid pixels preserve exact dash phase, stroke breaks and coverage at publication");

        var viewer = new ToolpathViewer { ForceCpuRapids = true };
        var window = new Window { Title = "MillBeam rapid worker checks (offline)", Content = viewer,
            Width = 1000, Height = 700, ShowInTaskbar = false, ShowActivated = false };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Loaded += (_, _) => loaded.TrySetResult();
        window.Show();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var program = await Task.Run(() =>
            {
                var text = new StringBuilder("G21 G90\n");
                for (int index = 0; index < 50_000; index++)
                {
                    string y = ((index % 2000) * .04 - 40).ToString("0.000", CultureInfo.InvariantCulture);
                    text.Append("G0 X-150 Y").Append(y).Append(" Z5\nG1 X150 F1000\n");
                }
                return GCodeParser.Parse(text.ToString(), "GPU rapid worker regression");
            });
            viewer.SetProgram(program); viewer.SetView("ISO");
            await Ready();
            Check(viewer.UsesGpuRendering && viewer._gpuRenderer!.Rapids.Length == 50_000,
                "the rapid-heavy fixture uses a GPU cut surface with every rapid retained");
            await ValidateGpuRapidPublicationAsync(viewer, Check);
            ValidateJoinedGpuRapidCacheRecovery(viewer, Check);
            await ValidateGpuRapidResolutionCancellationAsync(viewer, Check);

            viewer.PanInteractive(3, 1); viewer.RequestPathRender();
            var work = viewer._gpuRapidWork ?? throw new InvalidOperationException("No rapid work was queued.");
            for (int input = 0; input < 50; input++)
            {
                viewer.PanInteractive(.5, -.25); viewer.RequestPathRender();
            }
            Check(ReferenceEquals(work, viewer._gpuRapidWork) && !work.Cancellation.IsCancellationRequested
                && viewer.DesiredViewVersion > work.ViewVersion,
                "rapid input retains one running preparation and only the latest desired camera without cancellation starvation");
            var inputWatch = Stopwatch.StartNew();
            await viewer.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input);
            Check(inputWatch.Elapsed < TimeSpan.FromMilliseconds(150),
                "input remains serviceable while a rapid-heavy camera is rasterizing off the UI thread");
            await Ready();
            Check(viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.GetPublishedPathCamera() == viewer.CurrentCamera(),
                "the rapid worker eventually publishes the latest input camera");
            var publishedCamera = viewer.GetPublishedPathCamera()!.Value;
            var rapidImage = viewer._gpuRapids!.Image;
            var reference = new ToolpathRenderWorker.RapidLayer(rapidImage.PixelWidth, rapidImage.PixelHeight,
                Math.Min(rapidImage.PixelWidth / publishedCamera.Width, rapidImage.PixelHeight / publishedCamera.Height));
            await Task.Run(() => reference.Prepare(viewer._gpuRenderer!.Rapids, publishedCamera, CancellationToken.None));
            reference.Publish();
            Check(Pixels(reference.Image).SequenceEqual(Pixels(rapidImage)),
                "the published rapid bitmap matches the exact camera submitted for GPU cuts");
            using (var drawing = new DrawingVisual().RenderOpen()) viewer.OnRender(drawing);
            Check(viewer._displayedCamera == publishedCamera && viewer._gridCacheKey?.Camera == publishedCamera,
                "rapid, cut and grid publication use one completed camera");

            viewer.ShowRapids = false;
            var hiddenPixels = Pixels(rapidImage);
            var hiddenRapidCamera = viewer._gpuRapidCamera;
            viewer.PanInteractive(17, -11);
            viewer.ZoomInteractive(1.2, new Point(600, 250));
            viewer.RequestPathRender();
            Check(viewer._gpuRapidWork is null,
                "hidden rapids queue no preparation during GPU pan and cursor zoom");
            await Ready();
            Check(viewer.UsesGpuRendering && viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.GetPublishedPathCamera() == viewer.CurrentCamera()
                && viewer._gpuRapidCamera == hiddenRapidCamera && !viewer.HasCurrentGpuRapidLayer
                && hiddenPixels.SequenceEqual(Pixels(rapidImage)),
                "hidden navigation advances GPU cuts without rasterizing or uploading the retained rapid bitmap");
            viewer.ShowRapids = true;
            var restoringScene = new DrawingVisual();
            using (var drawing = restoringScene.RenderOpen()) viewer.OnRender(drawing);
            Check(viewer.RenderPending && !ContainsImage(restoringScene.Drawing, rapidImage),
                "showing rapids after hidden navigation requests the current view and suppresses the stale rapid layer");
            await Ready();
            Check(viewer.HasCurrentGpuRapidLayer && viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.GetPublishedPathCamera() == viewer.CurrentCamera(),
                "showing rapids publishes matching cut and rapid cameras before restoring the layer");
            var restoredCamera = viewer.GetPublishedPathCamera()!.Value;
            await Task.Run(() => reference.Prepare(viewer._gpuRenderer!.Rapids, restoredCamera, CancellationToken.None));
            reference.Publish();
            Check(Pixels(reference.Image).SequenceEqual(Pixels(viewer._gpuRapids!.Image)),
                "rapids restored after hidden pan and zoom retain exact source dash phase and coverage");

            viewer.PanInteractive(6, -2); viewer.RequestPathRender();
            var hiddenWork = viewer._gpuRapidWork ?? throw new InvalidOperationException("No rapid work was queued before hiding.");
            var hiddenCancellation = hiddenWork.Cancellation.Token;
            var hiddenWaiter = viewer._renderTask;
            viewer.ShowRapids = false;
            Check(hiddenCancellation.IsCancellationRequested,
                "hiding an in-flight rapid layer cancels its preparation");
            await hiddenWaiter.WaitAsync(TimeSpan.FromSeconds(10));
            await Ready();
            var cancellationWatch = Stopwatch.StartNew();
            while (viewer._gpuRapidWork is not null)
            {
                if (cancellationWatch.Elapsed > TimeSpan.FromSeconds(10))
                    throw new TimeoutException("Hidden rapid preparation did not release its buffers.");
                await Task.Delay(1);
            }
            Check(viewer.UsesGpuRendering && viewer.PublishedRenderVersion > hiddenWork.Version
                && viewer.PublishedViewVersion == viewer.DesiredViewVersion && !viewer.RenderPending,
                "hidden GPU cuts progress independently while cancelled rapid work releases its buffers and frame waiter");
            viewer.ShowRapids = true;
            await Ready();
            Check(viewer.HasCurrentGpuRapidLayer,
                "rapid visibility recovers after cancelling an in-flight preparation");

            viewer.PanInteractive(-4, 3); viewer.RequestPathRender();
            var toggledWork = viewer._gpuRapidWork ?? throw new InvalidOperationException("No rapid work was queued before toggling.");
            var toggledCancellation = toggledWork.Cancellation.Token;
            viewer.ShowRapids = false;
            viewer.ShowRapids = true;
            viewer.RequestPathRender();
            Check(toggledCancellation.IsCancellationRequested && ReferenceEquals(toggledWork, viewer._gpuRapidWork),
                "an immediate hide-show retains cancelled worker ownership until its completion instead of reusing active buffers");
            await Ready();
            Check(viewer.HasCurrentGpuRapidLayer && viewer.PublishedRenderVersion > toggledWork.Version
                && viewer.PublishedViewVersion == viewer.DesiredViewVersion && !viewer.RenderPending,
                "an immediate hide-show recovers the latest synchronized camera after cancelled work exits");
            var toggledCamera = viewer.GetPublishedPathCamera()!.Value;
            await Task.Run(() => reference.Prepare(viewer._gpuRenderer!.Rapids, toggledCamera, CancellationToken.None));
            reference.Publish();
            Check(Pixels(reference.Image).SequenceEqual(Pixels(viewer._gpuRapids!.Image)),
                "an immediate hide-show preserves exact rapid pixels without concurrent buffer writes");

            viewer.PanInteractive(9, -4); viewer.RequestPathRender();
            var directionBeforeOrbit = viewer.CameraDirection;
            viewer.OrbitPointer(12, 5);
            Check(viewer.CameraDirection != directionBeforeOrbit,
                "orbit moves the camera immediately while software travel is in flight");
            await Ready();
            Check(viewer.PublishedViewVersion == viewer.DesiredViewVersion && viewer.HasCurrentGpuRapidLayer,
                "software travel catches up to the rotated camera without mixing projections");
            viewer.EndPointerOrbit();

            viewer.PanInteractive(1, 0); viewer.RequestPathRender();
            var waiting = viewer._renderTask;
            viewer.SetProgram(null);
            await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            await Ready();
            await Task.Delay(25);
            Check(viewer._gpuRapidWork is null && viewer._gpuRenderer is null && !viewer.RenderPending,
                "clearing during rapid preparation releases frame waiters and prevents stale publication");

            viewer.ShowRapids = false;
            viewer.SetProgram(program);
            await Ready();
            Check(viewer.UsesGpuRendering && viewer._gpuRapidWork is null && viewer._gpuRapids is null,
                "loading with rapids hidden allocates no rapid layer or raster work");
            viewer.ShowRapids = true;
            await Ready();
            Check(viewer.HasCurrentGpuRapidLayer && viewer.PublishedViewVersion == viewer.DesiredViewVersion,
                "first showing rapids after a hidden load builds and publishes the current synchronized layer");
        }
        finally { viewer.SetProgram(null); window.Close(); }
        return checks;

        async Task Ready()
        {
            window.UpdateLayout();
            await viewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        static bool ContainsImage(Drawing drawing, ImageSource image) => drawing switch
        {
            ImageDrawing item => ReferenceEquals(item.ImageSource, image),
            DrawingGroup group => group.Children.Any(child => ContainsImage(child, image)),
            _ => false
        };
    }
}
