using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GenmitsuControl.Desktop;

/// <summary>Limits submission to the active display mode even when Present returns immediately.</summary>
internal sealed class NativeFramePacing : IDisposable
{
    private readonly CancellationToken _stop;
    private readonly Func<double> _readRate;
    private readonly TimerHandle _timer = new();
    private readonly WaitHandle[] _waits;
    private Task<double>? _refresh;
    private long _period, _nextQuery, _deadline, _lastStart;

    internal NativeFramePacing(nint window, NativeViewerApi.ReadRefreshRate readRate, CancellationToken stop)
    {
        _stop = stop;
        _readRate = () => readRate(window);
        _waits = [stop.WaitHandle, _timer];
        SetPeriod(_readRate());
        _nextQuery = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
    }

    internal bool WaitForFrame()
    {
        long now = Stopwatch.GetTimestamp();
        if (_refresh is { IsCompleted: true })
        {
            SetPeriod(_refresh.GetAwaiter().GetResult());
            _refresh = null;
        }
        if (now >= _nextQuery && _refresh is null)
        {
            // Display topology can change as the window moves. Keep the query off the
            // render thread and issue it only while there is a new frame to draw.
            _nextQuery = now + Stopwatch.Frequency;
            _refresh = Task.Run(_readRate);
        }
        while (now < _deadline)
        {
            long remaining = _deadline - now;
            long due = -Math.Max(1, (long)Math.Ceiling(remaining * 10_000_000d / Stopwatch.Frequency));
            if (!_timer.SafeWaitHandle.IsInvalid && SetWaitableTimerEx(_timer.SafeWaitHandle, ref due, 0, 0, 0, 0, 0))
            {
                if (WaitHandle.WaitAny(_waits) == 0) return false;
            }
            else if (_stop.WaitHandle.WaitOne((int)Math.Ceiling(remaining * 1000d / Stopwatch.Frequency))) return false;
            now = Stopwatch.GetTimestamp();
        }
        if (_stop.IsCancellationRequested) return false;
        // Absorb small wake-up jitter on a steady cadence. After a gap, start a new
        // interval immediately without submitting a burst to catch up on missed frames.
        long jitter = Math.Min(_period / 4, Stopwatch.Frequency / 1000);
        _deadline = (now - _deadline > jitter ? now : _deadline) + _period;
        _lastStart = now;
        return true;
    }

    private void SetPeriod(double hz)
    {
        long period = Math.Max(1, (long)Math.Round(Stopwatch.Frequency / (hz is >= 1 and <= 2000 ? hz : 60)));
        if (period == _period) return;
        _period = period;
        if (_lastStart != 0) _deadline = _lastStart + period;
    }

    public void Dispose()
    {
        // All calls to the DLL must return before NativeViewerApi unloads it.
        try { _refresh?.GetAwaiter().GetResult(); }
        finally { _timer.Dispose(); }
    }

    private sealed class TimerHandle : WaitHandle
    {
        internal TimerHandle()
        {
            const uint access = 0x100002; // SYNCHRONIZE | TIMER_MODIFY_STATE
            nint handle = CreateWaitableTimerExW(0, null, 2, access);
            if (handle == 0) handle = CreateWaitableTimerExW(0, null, 0, access);
            SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimerEx(SafeWaitHandle timer, ref long due, int period, nint completion,
        nint argument, nint wakeContext, uint tolerableDelay);
}
