using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace GenmitsuControl.Desktop;

/// <summary>One bounded background consumer; callers pass immutable, WPF-free snapshots.</summary>
internal sealed class ViewerEnduranceTelemetry
{
    private const int Capacity = 4;
    private readonly Channel<Entry> _entries = Channel.CreateBounded<Entry>(new BoundedChannelOptions(Capacity)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });
    private readonly string _samplesFile, _summaryFile, _resultFile;
    private readonly long _maximumPrivateBytes;
    private readonly Task _consumer;
    private ExceptionDispatchInfo? _failure;
    private long _skippedCheckpoints;
    private long _peakPrivate, _peakWorking, _peakManaged, _completedEntries;
    private readonly Duration _sampling = new(), _serialization = new(), _persistence = new(), _queueWait = new();
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    internal ViewerEnduranceTelemetry(string samplesFile, string summaryFile, string resultFile, long maximumPrivateBytes)
    {
        _samplesFile = samplesFile; _summaryFile = summaryFile; _resultFile = resultFile;
        _maximumPrivateBytes = maximumPrivateBytes;
        _consumer = Task.Run(ConsumeAsync);
    }

    // Interactive input never waits for process enumeration, JSON, a disk, or a full queue.
    internal bool TryCheckpoint(object sample, object summary)
    {
        ThrowIfFaulted();
        if (_entries.Writer.TryWrite(new(sample, summary, null, true, false))) return true;
        Interlocked.Increment(ref _skippedCheckpoints);
        return false;
    }

    // Durable barriers are used only outside timed interaction phases, including final status.
    internal async Task WriteAsync(object? sample = null, object? summary = null,
        string[]? resultLines = null, bool sampleProcess = false, bool reportFailure = false)
    {
        if (!reportFailure) ThrowIfFaulted();
        var entry = new Entry(sample, summary, resultLines, sampleProcess, reportFailure)
        {
            Completion = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await _entries.Writer.WriteAsync(entry).ConfigureAwait(false);
        await entry.Completion.Task.ConfigureAwait(false);
        if (!reportFailure) ThrowIfFaulted();
    }

    internal void ThrowIfFaulted() => Volatile.Read(ref _failure)?.Throw();

    internal async Task CompleteAsync()
    {
        _entries.Writer.TryComplete();
        await _consumer.ConfigureAwait(false);
    }

    private async Task ConsumeAsync()
    {
        await foreach (Entry entry in _entries.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if (!entry.ReportFailure) ThrowIfFaulted();
                _queueWait.Add(Stopwatch.GetElapsedTime(entry.Enqueued).TotalMilliseconds);
                ProcessSample? process = null;
                if (entry.SampleProcess)
                {
                    long started = Stopwatch.GetTimestamp();
                    process = SampleProcess();
                    _sampling.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                long serializationStarted = Stopwatch.GetTimestamp();
                JsonObject? sample = entry.Sample is null ? null : JsonSerializer.SerializeToNode(entry.Sample)!.AsObject();
                if (sample is not null && process is not null) AddProcessSample(sample, process);
                JsonObject? summary = entry.Summary is null ? null : JsonSerializer.SerializeToNode(entry.Summary)!.AsObject();
                if (summary is not null)
                {
                    summary["peakPrivateBytes"] = _peakPrivate;
                    summary["peakWorkingBytes"] = _peakWorking;
                    summary["peakManagedBytes"] = _peakManaged;
                    summary["telemetry"] = JsonSerializer.SerializeToNode(new
                    {
                        completedEntries = _completedEntries, queueCapacity = Capacity,
                        skippedInteractiveCheckpoints = Interlocked.Read(ref _skippedCheckpoints),
                        processSamplingMilliseconds = _sampling.Snapshot(),
                        serializationMilliseconds = _serialization.Snapshot(),
                        persistenceMilliseconds = _persistence.Snapshot(), queueWaitMilliseconds = _queueWait.Snapshot(),
                        notes = "One background consumer. Interactive checkpoints never wait and may be skipped when the bounded queue is full. Phase, workload and terminal records are durably awaited outside timed phases. Durations describe completed background operations; serialization and persistence totals exclude the summary currently being written. Process memory is sampled after the UI snapshot, so the two timestamps can differ."
                    });
                }
                string? sampleJson = sample?.ToJsonString();
                string? summaryJson = summary?.ToJsonString(Indented);
                _serialization.Add(Stopwatch.GetElapsedTime(serializationStarted).TotalMilliseconds);
                long persistenceStarted = Stopwatch.GetTimestamp();
                if (sampleJson is not null) File.AppendAllText(_samplesFile, sampleJson + Environment.NewLine);
                if (summaryJson is not null)
                {
                    string temporary = _summaryFile + ".tmp";
                    File.WriteAllText(temporary, summaryJson);
                    File.Move(temporary, _summaryFile, true);
                }
                if (entry.ResultLines is not null) File.WriteAllLines(_resultFile, entry.ResultLines);
                _persistence.Add(Stopwatch.GetElapsedTime(persistenceStarted).TotalMilliseconds);
                _completedEntries++;
                if (process?.PrivateMemorySize64 > _maximumPrivateBytes)
                    throw new InvalidOperationException("Private-memory safety ceiling was exceeded.");
                entry.Completion?.TrySetResult();
            }
            catch (Exception error)
            {
                Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(error), null);
                entry.Completion?.TrySetException(error);
            }
        }
    }

    private ProcessSample SampleProcess()
    {
        // Even the first memory property can enumerate OS process/thread data. All of it stays here.
        using var process = Process.GetCurrentProcess();
        long managed = GC.GetTotalMemory(false);
        var result = new ProcessSample(DateTimeOffset.UtcNow, process.PrivateMemorySize64, process.WorkingSet64,
            managed, GC.GetTotalAllocatedBytes(false), process.HandleCount, process.Threads.Count,
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        _peakPrivate = Math.Max(_peakPrivate, result.PrivateMemorySize64);
        _peakWorking = Math.Max(_peakWorking, result.WorkingSet64);
        _peakManaged = Math.Max(_peakManaged, managed);
        return result;
    }

    private static void AddProcessSample(JsonObject target, ProcessSample sample)
    {
        target["processSampleUtc"] = JsonValue.Create(sample.Utc);
        target["PrivateMemorySize64"] = sample.PrivateMemorySize64;
        target["WorkingSet64"] = sample.WorkingSet64;
        target["managedBytes"] = sample.ManagedBytes;
        target["allocatedBytes"] = sample.AllocatedBytes;
        target["HandleCount"] = sample.HandleCount;
        target["threadCount"] = sample.ThreadCount;
        target["gen0Collections"] = sample.Gen0Collections;
        target["gen1Collections"] = sample.Gen1Collections;
        target["gen2Collections"] = sample.Gen2Collections;
    }

    private sealed record ProcessSample(DateTimeOffset Utc, long PrivateMemorySize64, long WorkingSet64,
        long ManagedBytes, long AllocatedBytes, int HandleCount, int ThreadCount,
        int Gen0Collections, int Gen1Collections, int Gen2Collections);

    private sealed record Entry(object? Sample, object? Summary, string[]? ResultLines, bool SampleProcess, bool ReportFailure)
    {
        internal long Enqueued { get; } = Stopwatch.GetTimestamp();
        internal TaskCompletionSource? Completion { get; init; }
    }

    private sealed class Duration
    {
        private long _count;
        private double _sum, _maximum;
        internal void Add(double milliseconds) { _count++; _sum += milliseconds; _maximum = Math.Max(_maximum, milliseconds); }
        internal object Snapshot() => new { count = _count, mean = _count == 0 ? 0 : _sum / _count, max = _maximum };
    }
}
