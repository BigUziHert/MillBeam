using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public partial class MainWindow
{
    /// <summary>Opt-in large-file tests and measured timings. Never opens a serial port.</summary>
    internal async Task RunPerformanceSmokeTestAsync(string folder, string[] files)
    {
        Directory.CreateDirectory(folder);
        var checks = new List<string>();
        var measurements = new List<object>();
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
            checks.Add("PASS " + description);
            File.WriteAllLines(Path.Combine(folder, "performance-smoke-results.txt"), checks);
        }
        Check(_controller is null, "performance tests begin without a connected controller");
        foreach (var check in ToolpathRenderWorker.ValidateRendering()) Check(true, check);

        // Cancel while a read is still pending: its later completion must not publish a file.
        var read = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingImport = LoadJobAsync(() => read.Task);
        Check(_importing && ImportJobButton.IsEnabled && Equals(ImportJobButton.Content, "Cancel import"),
            "large imports expose cancellation in the existing import button");
        ImportJob_Click(ImportJobButton, new RoutedEventArgs());
        read.SetResult((ExampleProgram(), "canceled.nc"));
        await pendingImport;
        Check(_program is null && !_importing && !StartJobButton.IsEnabled && !PreviewSlider.IsEnabled,
            "canceling an import prevents a late read from restoring a runnable file");

        // Exercise the actual UI event bridge with a disconnected simulator object only.
        var producer = new GrblController(new SimulatedGrblTransport());
        _controller = producer;
        ConsoleExpander.IsExpanded = false;
        long consoleBefore = UiConsoleBatchCount;
        long rendersBefore = UiStateRenderCount;
        _uiTimer.Stop();
        try
        {
            await Task.Run(() =>
            {
                for (int i = 0; i < 100_000; i++)
                {
                    QueueControllerLog(producer, "> G1 X" + i);
                    QueueControllerStateRefresh(producer);
                }
                QueueControllerLog(producer, "ERROR: final burst diagnostic");
            });
        }
        finally { _uiTimer.Start(); }
        Check(PendingControllerLogCount <= 2048, "a 100,000-line producer burst keeps the UI log queue bounded");
        RenderState();
        Check(UiConsoleBatchCount == consoleBefore, "a collapsed console performs no TextBox batch updates");
        Check(UiStateRenderCount - rendersBefore < 100,
            "100,000 controller notifications coalesce into fewer than 100 UI renders");
        Check(ControllerLogDroppedCount > 0 && _log.ToString().Contains("omitted", StringComparison.OrdinalIgnoreCase),
            "log overflow is explicitly summarized instead of retaining an unbounded backlog");
        ConsoleExpander.IsExpanded = true;
        Check(UiConsoleBatchCount == consoleBefore + 1 && ConsoleOutput.Text.Contains("ERROR: final burst diagnostic", StringComparison.Ordinal),
            "expanding the console publishes one batch including the latest error");
        ConsoleExpander.IsExpanded = false;
        _controller = null;
        QueueControllerLog(producer, "stale-controller-message");
        FlushPendingControllerLogs();
        Check(!_log.ToString().Contains("stale-controller-message", StringComparison.Ordinal),
            "an old controller cannot append late log messages");
        await producer.DisposeAsync();
        RenderState();

        // Use the same window/viewport dimensions as the v5 baseline probe.
        var viewer = new ToolpathViewer();
        var host = new Window { Title = "MillBeam performance validation", Content = viewer,
            Width = 1000, Height = 700, ShowInTaskbar = false, Owner = this };
        host.Show();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        try
        {
            foreach (var file in files)
                await Measure(Path.GetFileName(file), () => File.ReadAllTextAsync(file), null);
            const int moves = 2_000_000;
            await Measure("synthetic-12-hour-raster.nc", () => Task.Run(() => RasterSource(moves)), moves);
        }
        finally { host.Close(); }
        Check(_controller is null, "all import and render performance tests finish without connecting hardware");

        async Task Measure(string name, Func<Task<string>> readSource, int? expectedMoves)
        {
            viewer.SetProgram(null);
            await viewer.WaitForRenderAsync();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var beforeAllocation = GC.GetTotalAllocatedBytes(true);
            var heartbeat = Stopwatch.StartNew();
            double maximumUiGap = 0;
            int beats = 0;
            var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => { maximumUiGap = Math.Max(maximumUiGap, heartbeat.Elapsed.TotalMilliseconds); heartbeat.Restart(); beats++; };
            timer.Start();
            var watch = Stopwatch.StartNew();
            var source = await readSource();
            var program = await Task.Run(() => GCodeParser.Parse(source, name));
            double parseMs = watch.Elapsed.TotalMilliseconds;
            var allocatedBytes = GC.GetTotalAllocatedBytes(true) - beforeAllocation;
            if (expectedMoves is int count)
            {
                Check(program.Lines.Count == count + 2 && program.Segments.Count == count,
                    "two-million-move import retains every executable command and preview interval");
                Check(program.SourceText == source && source.Length > 8 * 1024 * 1024
                    && program.EstimatedDuration.TotalHours > 11,
                    "synthetic long carve exceeds the old limits and represents more than 11 hours");
                Check(program.Lines[^1].SourceLine == count + 2
                    && program.GetPreviewPosition(program.EstimatedDuration) == program.Segments[^1].End,
                    "large-file source line mapping and final timeline position remain exact");
            }
            watch.Restart();
            viewer.SetProgram(program);
            Capture();
            await viewer.WaitForRenderAsync();
            Capture();
            double initialMs = watch.Elapsed.TotalMilliseconds;
            long pathVersion = viewer.RequestedRenderVersion;
            var playback = new List<double>();
            for (int i = 0; i < 12; i++)
            {
                watch.Restart(); viewer.SetProgress((i + 1) / 15d); Capture(); playback.Add(watch.Elapsed.TotalMilliseconds);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }
            var face = viewer.GetViewCubeTargets().First(target => target.Kind == "Face");
            viewer.UpdateViewCubeHover(face.Center); Capture();
            viewer.UpdateViewCubeHover(new Point(-1, -1)); Capture();
            Check(viewer.RequestedRenderVersion == pathVersion,
                name + ": marker playback and cube hover reuse the cached path image");
            // Keep feeding the same interactive path as mouse dragging. A cancel-on-every-
            // input renderer can look fast in single-view tests yet never publish mid-drag.
            viewer.OrbitInteractive(.012, .003); Capture();
            long canceledDrag = viewer.RequestedRenderVersion;
            viewer.EndInteractiveRender();
            viewer.OrbitInteractive(.012, .003); Capture();
            Check(viewer.RequestedRenderVersion > canceledDrag,
                name + ": an immediate second drag replaces canceled interactive work without waiting for idle");
            long beforeDrag = viewer.PublishedRenderVersion;
            var dragFrames = new HashSet<long>();
            for (int i = 0; i < 120; i++)
            {
                viewer.OrbitInteractive(.012, .003);
                await Task.Delay(16);
                if (viewer.PublishedRenderVersion > beforeDrag)
                    dragFrames.Add(viewer.PublishedRenderVersion);
            }
            Check(dragFrames.Count >= 2,
                name + ": continuous 60 Hz orbit input publishes multiple frames before the drag ends");
            viewer.EndInteractiveRender(); Capture();
            await viewer.WaitForRenderAsync(); Capture();
            Check(viewer.PublishedViewVersion == viewer.DesiredViewVersion
                && viewer.PublishedRenderVersion == viewer.RequestedRenderVersion && !viewer.RenderPending,
                name + ": ending an orbit publishes the detailed view for the final camera position");
            var camera = new List<double>();
            var cameraUi = new List<double>();
            foreach (var view in new[] { "TOP", "FRONT", "ISO", "RIGHT", "TOP", "ISO" })
            {
                watch.Restart(); viewer.SetView(view); Capture(); cameraUi.Add(watch.Elapsed.TotalMilliseconds);
                await viewer.WaitForRenderAsync(); Capture(); camera.Add(watch.Elapsed.TotalMilliseconds);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }
            viewer.SetView("FRONT"); Capture();
            viewer.SetView("TOP"); Capture();
            await viewer.WaitForRenderAsync();
            Check(viewer.PublishedRenderVersion == viewer.RequestedRenderVersion && !viewer.RenderPending,
                name + ": rapid camera changes publish only the latest completed view");
            Check(beats > 0, name + ": the UI dispatcher continues servicing input-priority ticks during large-file work");
            timer.Stop();
            var bitmap = Capture();
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(folder, Path.GetFileNameWithoutExtension(name) + "-top.png"))) png.Save(stream);
            measurements.Add(new { name, characters = source.Length, commands = program.Lines.Count,
                durationHours = program.EstimatedDuration.TotalHours, parseMs, allocatedBytes,
                initialMs, playbackMs = playback, cameraMs = camera, cameraUiMs = cameraUi,
                framesPublishedDuringContinuousOrbit = dragFrames.Count,
                maximumUiGapMs = maximumUiGap, inputTicks = beats, viewer.RenderedSegmentCount,
                viewer.RenderMilliseconds, retainedManagedBytes = GC.GetTotalMemory(false) });
            File.WriteAllText(Path.Combine(folder, "performance-measurements.json"),
                JsonSerializer.Serialize(measurements, new JsonSerializerOptions { WriteIndented = true }));
            viewer.SetView("FRONT"); Capture();
            viewer.SetProgram(null); Capture();
            await viewer.WaitForRenderAsync();
            Check(!viewer.RenderPending && viewer.RenderedSegmentCount == 0,
                name + ": clearing the file cancels rendering and discards the old path image");
        }

        RenderTargetBitmap Capture()
        {
            viewer.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)viewer.ActualWidth, (int)viewer.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(viewer);
            bitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), new byte[4], 4, 0);
            return bitmap;
        }
    }

    private static string RasterSource(int count)
    {
        var source = new StringBuilder("G21G90G17G94G54\nG1F277.8\n", count * 28);
        for (int move = 0; move < count; move++)
        {
            int row = move / 1000, column = move % 1000;
            double x = (row % 2 == 0 ? column : 999 - column) * .1;
            double y = row * .02, z = -2 - Math.Sin(x * .1) * .1;
            source.Append(CultureInfo.InvariantCulture, $"X{x:0.0}Y{y:0.00}Z{z:0.000}\n");
        }
        return source.ToString();
    }
}
