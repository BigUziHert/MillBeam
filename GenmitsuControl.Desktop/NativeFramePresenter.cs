using System.Diagnostics;
using GenmitsuControl.Core;
using Microsoft.Win32.SafeHandles;

namespace GenmitsuControl.Desktop;

/// <summary>Owns the native device and frame-latency wait on one thread. Only the latest requested view is queued.</summary>
internal sealed class NativeFramePresenter
{
    internal sealed record Frame(ToolpathCamera Camera, int Width, int Height, bool Rapids, bool Inches, bool ColorByZ, long View, long Request,
        ToolpathViewer.CubeState Cube = default);
    internal sealed record Publication(Frame Frame, int Cuts, int Rapids, double DrawAndPresentMilliseconds, bool NativeCube = false);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly AutoResetEvent _changed = new(false);
    private Frame? _latest;
    private Publication? _publication;
    private Frame? _presentedCubeFrame;
    internal Frame? PresentedCubeFrame => Volatile.Read(ref _presentedCubeFrame);
    private bool _finished;
    internal Task Completion { get; }
    internal ToolpathRenderWorker.FocusIndex? FocusIndex { get; private set; }

    internal NativeFramePresenter(string driver, nint hwnd, GCodeProgram program, Task previous, Action<NativeFramePresenter> published,
        Action<NativeFramePresenter, Exception> failed)
    {
        Completion = Task.Factory.StartNew(() =>
        {
            NativeViewerApi? api = null;
            nint context = 0;
            try
            {
                previous.GetAwaiter().GetResult(); // A flip chain cannot coexist with its predecessor on the same HWND.
                CancellationToken token = _stop.Token;
                token.ThrowIfCancellationRequested();
                api = new NativeViewerApi(driver);
                api.Check(api.Create(hwnd, out context));
                var artwork = api.SetCubeAtlas is not null ? ToolpathViewer.CubeAtlas.Load() : null;
                int rapids = Upload(api, context, program, token);
                ToolpathViewer.NativeCubeMesh? cube = null;
                if (artwork is not null)
                {
                    var atlas = artwork.WaitAsync(token).GetAwaiter().GetResult();
                    api.Check(api.SetCubeAtlas!(context, atlas.Pixels, ToolpathViewer.CubeAtlas.Width, ToolpathViewer.CubeAtlas.Height));
                    cube = new ToolpathViewer.NativeCubeMesh();
                }
                nint latency = api.FrameLatency(context);
                // DXGI exposes its frame-latency wait. WGL paces rendering inside SwapBuffers.
                using var ready = latency != 0 ? new EventWaitHandle(false, EventResetMode.AutoReset) : null;
                if (ready is not null) ready.SafeWaitHandle = new SafeWaitHandle(latency, ownsHandle: false);
                WaitHandle[] requested = [token.WaitHandle, _changed];
                WaitHandle[]? available = ready is null ? null : [token.WaitHandle, ready];
                using var pacing = new NativeFramePacing(hwnd, api.RefreshRate, token);
                int width = 0, height = 0;
                var projection = new double[20];
                projection[18] = program.Min.Z;
                projection[19] = program.Max.Z;
                while (WaitHandle.WaitAny(requested) == 1)
                {
                    lock (_gate) { if (_latest is null) continue; }
                    // Select the latest view after both the driver and the display cadence allow a frame.
                    if (available is not null && WaitHandle.WaitAny(available) == 0) break;
                    if (!pacing.WaitForFrame()) break;
                    Frame? frame;
                    lock (_gate) { frame = _latest; _latest = null; }
                    if (frame is null) continue;
                    if (frame.Width != width || frame.Height != height)
                    {
                        api.Check(api.Resize(context, frame.Width, frame.Height));
                        width = frame.Width;
                        height = frame.Height;
                    }
                    var c = frame.Camera;
                    projection[0] = c.Center.X; projection[1] = c.Center.Y; projection[2] = c.Center.Z;
                    projection[3] = c.Right.X; projection[4] = c.Right.Y; projection[5] = c.Right.Z;
                    projection[6] = c.Up.X; projection[7] = c.Up.Y; projection[8] = c.Up.Z;
                    projection[9] = c.Scale; projection[10] = c.PanX; projection[11] = c.PanY;
                    projection[12] = c.Width; projection[13] = c.Height;
                    projection[14] = frame.Rapids ? 1 : 0; projection[15] = 1;
                    projection[16] = frame.Inches ? 1 : 0; projection[17] = frame.ColorByZ ? 1 : 0;
                    long begin = Stopwatch.GetTimestamp();
                    if (cube?.Update(c, frame.Cube, frame.Width, frame.Height) == true) api.Check(api.SetCube!(context, cube.Vertices, cube.Count));
                    api.Check(api.Draw(context, projection, -1));
                    int result = api.Present(context);
                    api.Check(result);
                    while (result == 0x087A0001) // DXGI_STATUS_OCCLUDED (provider-specific)
                    {
                        if (token.WaitHandle.WaitOne(100)) return;
                        // Retry this completed image without rerunning the geometry draw.
                        result = api.Present(context);
                        api.Check(result);
                    }
                    if (result != 0) throw new InvalidOperationException($"{driver} could not present the frame (0x{result:X8}).");
                    if (cube is not null) Volatile.Write(ref _presentedCubeFrame, frame);
                    var rendered = new Publication(frame, api.SelectedCuts(context), frame.Rapids ? rapids : 0,
                        Stopwatch.GetElapsedTime(begin).TotalMilliseconds, cube is not null);
                    bool notify;
                    lock (_gate)
                    {
                        notify = _publication is null;
                        _publication = rendered;
                    }
                    // Present advances independently of the WPF dispatcher. Keep a single
                    // callback for the newest displayed camera while the UI processes input.
                    if (notify) published(this);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception error) { if (!_stop.IsCancellationRequested) failed(this, error); }
            finally
            {
                if (context != 0) api!.Destroy(context);
                api?.Dispose();
                lock (_gate) { _finished = true; _changed.Dispose(); _stop.Dispose(); }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal void Request(Frame frame)
    {
        lock (_gate)
        {
            if (_finished || _stop.IsCancellationRequested) return;
            _latest = frame;
            _changed.Set();
        }
    }

    internal void Stop()
    {
        lock (_gate) { if (!_finished) _stop.Cancel(); }
    }

    internal Publication? TakePublication()
    {
        lock (_gate)
        {
            var latest = _publication;
            _publication = null;
            return latest;
        }
    }

    private int Upload(NativeViewerApi api, nint context, GCodeProgram program, CancellationToken token)
    {
        int count = program.Segments.Count, rapidCount = 0;
        var packed = new double[checked(count * 7)];
        var focus = new ToolpathRenderWorker.FocusIndexBuilder(program, token);
        for (int i = 0; i < count; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var s = program.Segments[i];
            focus.AddSegment(s);
            int j = i * 7;
            packed[j] = s.Start.X; packed[j + 1] = s.Start.Y; packed[j + 2] = s.Start.Z;
            packed[j + 3] = s.End.X; packed[j + 4] = s.End.Y; packed[j + 5] = s.End.Z;
            packed[j + 6] = s.Rapid ? 1 : 0;
            if (s.Rapid) rapidCount++;
        }
        token.ThrowIfCancellationRequested();
        api.Check(api.Upload(context, packed, count));
        FocusIndex = focus.Complete();
        foreach (var (tolerance, endpoints) in ToolpathGpuRenderer.PrepareSimplifiedCutLevels(program, count - rapidCount, token))
        {
            var xyz = new double[checked(3 * endpoints.Length)];
            for (int i = 0; i < endpoints.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                xyz[3 * i] = endpoints[i].X;
                xyz[3 * i + 1] = endpoints[i].Y;
                xyz[3 * i + 2] = endpoints[i].Z;
            }
            api.Check(api.AddCutLevel(context, xyz, endpoints.Length / 2, tolerance));
        }
        return rapidCount;
    }

}
