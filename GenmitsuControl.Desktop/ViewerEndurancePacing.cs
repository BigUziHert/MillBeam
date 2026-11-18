using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GenmitsuControl.Desktop;

/// <summary>One awaited high-resolution timer at a time; never blocks or spins on the UI thread.</summary>
internal sealed class ViewerEndurancePacing : IDisposable
{
    private readonly nint _timer;
    private readonly long _periodTicks;
    private long _deadline;
    internal long SkippedPeriods { get; private set; }

    internal ViewerEndurancePacing(int inputHz)
    {
        if (inputHz is < 30 or > 240) throw new ArgumentOutOfRangeException(nameof(inputHz));
        // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION is process-local; no system timer setting is changed.
        _timer = CreateWaitableTimerEx(0, null, 2, 0x1F0003);
        if (_timer == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the high-resolution endurance input timer.");
        _periodTicks = Math.Max(1, (long)Math.Round(Stopwatch.Frequency / (double)inputHz));
        _deadline = Stopwatch.GetTimestamp();
    }

    internal Task WaitNextAsync()
    {
        _deadline += _periodTicks;
        long now = Stopwatch.GetTimestamp();
        if (_deadline <= now)
        {
            // Backpressure drops missed slots instead of building an input backlog or catch-up burst.
            long skipped = (now - _deadline) / _periodTicks + 1;
            SkippedPeriods += skipped;
            _deadline += skipped * _periodTicks;
        }
        long deadline = _deadline;
        return Task.Run(() =>
        {
            long remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            long due = -Math.Max(1, (long)(remaining * 10_000_000d / Stopwatch.Frequency));
            if (!SetWaitableTimerEx(_timer, ref due, 0, 0, 0, 0, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not schedule the endurance input timer.");
            uint result = WaitForSingleObject(_timer, 5000);
            if (result == 258) throw new TimeoutException("High-resolution input pacing timer did not signal within five seconds.");
            if (result != 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Endurance input pacing timer failed.");
        });
    }

    // Callers always await WaitNextAsync before leaving the using scope.
    public void Dispose() => CloseHandle(_timer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWaitableTimerEx(nint attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimerEx(nint timer, ref long due, int period, nint completion,
        nint argument, nint wakeContext, uint tolerableDelay);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
