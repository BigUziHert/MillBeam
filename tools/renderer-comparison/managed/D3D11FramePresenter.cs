using System.Diagnostics;
using System.Runtime.InteropServices;
using GenmitsuControl.Core;
using Microsoft.Win32.SafeHandles;

namespace GenmitsuControl.Desktop;

/// <summary>Owns the native device and frame-latency wait on one thread. Only the latest requested view is queued.</summary>
internal sealed class D3D11FramePresenter
{
    internal sealed record Frame(ToolpathCamera Camera, int Width, int Height, bool Rapids, int Stamp, long View, long Request);
    internal sealed record Publication(Frame Frame, int Cuts, int Rapids, double DrawAndPresentMilliseconds);
    private const string Dll = "MillBeam.ViewerD3D11.dll";
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly AutoResetEvent _changed = new(false);
    private Frame? _latest;
    private bool _finished;
    internal Task Completion { get; }
    internal ToolpathRenderWorker.FocusIndex? FocusIndex { get; private set; }

    internal D3D11FramePresenter(nint hwnd, GCodeProgram program, Task previous, Action<D3D11FramePresenter, Publication> published,
        Action<D3D11FramePresenter, Exception> failed)
    {
        Completion = Task.Factory.StartNew(() =>
        {
            nint context = 0;
            try
            {
                previous.GetAwaiter().GetResult(); // A flip chain cannot coexist with its predecessor on the same HWND.
                CancellationToken token = _stop.Token;
                token.ThrowIfCancellationRequested();
                Check(Mb11_Create(hwnd, out context));
                int rapids = Upload(context, program, token);
                nint latency = Mb11_FrameLatency(context);
                if (latency == 0) throw new InvalidOperationException("The D3D11 swap chain did not supply a frame-latency handle.");
                using var ready = new EventWaitHandle(false, EventResetMode.AutoReset);
                ready.SafeWaitHandle = new SafeWaitHandle(latency, ownsHandle: false);
                WaitHandle[] requested = [token.WaitHandle, _changed], available = [token.WaitHandle, ready];
                int width = 0, height = 0;
                var projection = new double[16];
                while (WaitHandle.WaitAny(requested) == 1)
                {
                    lock (_gate) { if (_latest is null) continue; }
                    // Pick the latest view *after* the compositor allows a new frame.
                    if (WaitHandle.WaitAny(available) == 0) break;
                    Frame? frame;
                    lock (_gate) { frame = _latest; _latest = null; }
                    if (frame is null) continue;
                    if (frame.Width != width || frame.Height != height)
                    {
                        Check(Mb11_Resize(context, frame.Width, frame.Height));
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
                    long begin = Stopwatch.GetTimestamp();
                    Check(Mb11_Draw(context, projection, frame.Stamp));
                    int result = Mb11_Present(context);
                    Check(result);
                    if (result != 0) throw new InvalidOperationException($"DXGI did not present the requested frame (0x{result:X8}).");
                    published(this, new(frame, Mb11_SelectedCuts(context), frame.Rapids ? rapids : 0,
                        Stopwatch.GetElapsedTime(begin).TotalMilliseconds));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception error) { if (!_stop.IsCancellationRequested) failed(this, error); }
            finally
            {
                if (context != 0) Mb11_Destroy(context);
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

    private int Upload(nint context, GCodeProgram program, CancellationToken token)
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
        Check(Mb11_Upload(context, packed, count));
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
            Check(Mb11_AddCutLevel(context, xyz, endpoints.Length / 2, tolerance));
        }
        return rapidCount;
    }

    private static void Check(int result)
    {
        if (result >= 0) return;
        throw new COMException(Marshal.PtrToStringUTF8(Mb11_LastError()) ?? $"D3D11 failed (0x{result:X8}).", result);
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Mb11_Create(nint window, out nint context);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Mb11_Upload(nint context, double[] segments, int count);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Mb11_AddCutLevel(nint context, double[] endpoints, int count, double tolerance);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern nint Mb11_FrameLatency(nint context);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Mb11_Resize(nint context, int width, int height);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Mb11_Draw(nint context, double[] projection, int stamp);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Mb11_Present(nint context);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Mb11_SelectedCuts(nint context);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern nint Mb11_LastError();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Mb11_Destroy(nint context);
}
