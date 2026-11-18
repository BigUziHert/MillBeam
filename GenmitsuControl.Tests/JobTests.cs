using System.Collections.Concurrent;
using System.Text;
using GenmitsuControl.Core;

namespace GenmitsuControl.Tests;

internal static class JobTests
{
    public static async Task RunAsync()
    {
        await CompletesOnlyAfterIdleAsync();
        await StreamsDeclaredToolMetadataAsync();
        await StreamsInitialManualToolSetupAsync();
        await SimulatorToolMetadataDoesNotMoveAsync();
        await CancelsPreparationBeforeDispatchAsync();
        await HoldsPendingAcknowledgementAndResumesAsync();
        await StopDiscardsJobAndLateAcknowledgementAsync();
        await ErrorAbortsWithoutContinuingAsync();
        await LostAcknowledgementClosesSessionAsync();
        await RejectsAmbiguousOriginAsync();
        await FaultsAbortQueuedMotionAsync();
        await RejectsTravelAndStaleConfirmationAsync();
        await UnlockAndIdleDwellAsync();
        await BuffersLaserWithinReportedCapacityAsync();
        await DisconnectWaitsForHoldOrTimeoutAsync();
    }

    private static async Task StreamsDeclaredToolMetadataAsync()
    {
        await WithController(async (c, t) =>
        {
            t.Inner.MotionDuration = TimeSpan.FromMilliseconds(50);
            var program = Parse("G90 G94\nG17\nG20\nM9\nT1\nS18000 M3\nG54\nG0 X0 Y0\nG1 Z0.1 F35\nM5\nM30");
            await c.StartJobAsync(program).WaitAsync(TimeSpan.FromSeconds(10));
            Check(c.Job.State == GCodeJobState.Completed && c.Snapshot.IsIdle, "A file declaring T1 did not complete.");
            Check(c.JobProgram?.ToolNumber == 1 && t.Commands.Count(x => x == "T1") == 1, "The declared tool metadata was dropped or replayed.");
            Position(c.Snapshot.WorkPosition, 0, 0, 2.54);
            var readback = new List<string>();
            t.LineReceived += readback.Add;
            await c.SendConsoleAsync("$G");
            Check(readback.Any(line => line.StartsWith("[GC:", StringComparison.Ordinal) && line.Contains(" T1 ", StringComparison.Ordinal)), "Tool metadata did not persist through the job's later commands.");
        });
    }

    private static async Task StreamsInitialManualToolSetupAsync()
    {
        foreach (var toolBlock in new[] { "T1M6", "T1\nM6" })
        {
            await WithController(async (c, t) =>
            {
                t.Inner.MotionDuration = TimeSpan.FromMilliseconds(50);
                // Deliberately leave spindle/output on at EOF to exercise the sender's final M5 M9.
                var source = "(Fusion-style initial manual tool setup)\nG90G94\nG17\nG20\nM9\n" + toolBlock +
                    "\nS18000M3\nG54\nG0X0Y0\nG1Z0.1F35";
                int lastSourceLine = toolBlock.Contains('\n') ? 11 : 10;
                var program = Parse(source);
                Check(program.RequiresInitialToolSetup && program.ToolNumber == 1,
                    "Startup M6 did not retain the required manual tool setup metadata.");
                Check(program.Lines.Count == 9 && program.Lines.Single(line => line.Command == "T1").SourceLine == 6,
                    "Normalizing startup M6 dropped T metadata or counted a skipped command.");
                Check(program.Lines[^1].SourceLine == lastSourceLine,
                    "Normalizing startup M6 shifted original source-line numbers.");

                await c.StartJobAsync(program).WaitAsync(TimeSpan.FromSeconds(10));
                Check(c.Job.State == GCodeJobState.Completed && c.Snapshot.IsIdle,
                    "A file declaring initial manual tool setup did not complete.");
                Check(c.JobProgram is { RequiresInitialToolSetup: true, ToolNumber: 1 } reparsed
                    && reparsed.SourceText == source && reparsed.Lines.SequenceEqual(program.Lines),
                    "Controller reparse lost initial tool setup metadata, original text or source mapping.");
                Check(c.Job.AcknowledgedLines == 9 && c.Job.TotalLines == 9 && c.Job.CurrentSourceLine == lastSourceLine,
                    "Job progress counted skipped M6 or lost the final source line.");
                Position(c.Snapshot.WorkPosition, 0, 0, 2.54);
                var commands = t.Commands.ToArray();
                Check(commands.Count(command => command == "T1") == 1
                    && !commands.Any(command => command.Contains("M6", StringComparison.Ordinal)),
                    "Initial tool setup sent M6 to GRBL or dropped/replayed T1.");
                Check(commands.Last() == "M5 M9", "EOF did not synchronize spindle and coolant off.");
                var readback = new ConcurrentQueue<string>();
                t.LineReceived += readback.Enqueue;
                await c.SendConsoleAsync("$G");
                Check(readback.Any(line => line.StartsWith("[GC:", StringComparison.Ordinal)
                    && line.Contains(" M5 M9 T1 ", StringComparison.Ordinal)),
                    "Final modal state did not retain T1 with spindle and coolant off.");
            });
        }
    }

    private static async Task SimulatorToolMetadataDoesNotMoveAsync()
    {
        await using var transport = new SimulatedGrblTransport();
        var received = new List<string>();
        transport.LineReceived += received.Add;
        await transport.OpenAsync();

        async Task<string[]> Send(string command)
        {
            received.Clear();
            await transport.WriteAsync(Encoding.ASCII.GetBytes(command + "\n"));
            return received.ToArray();
        }

        var positionBefore = (await Send("?"))[0];
        foreach (var command in new[] { "T0", "T255", "T1.0", "T1" })
        {
            Check((await Send(command)).SequenceEqual(["ok"]), $"Valid tool metadata was rejected: {command}");
            Check((await Send("?"))[0] == positionBefore, $"Tool metadata moved the machine: {command}");
        }
        foreach (var command in new[] { "T-1", "T256", "T1.5", "T1T1", "T1T2", "T2M6", "T2G99" })
        {
            Check((await Send(command)).Single().StartsWith("error:", StringComparison.Ordinal), $"Invalid or unsupported tool command was accepted: {command}");
            Check((await Send("$G"))[0].Contains(" T1 ", StringComparison.Ordinal), $"Rejected command changed tool metadata: {command}");
            Check((await Send("?"))[0] == positionBefore, $"Rejected tool command moved the machine: {command}");
        }
        await transport.WriteAsync([0x18]);
        Check((await Send("$G"))[0].Contains(" T0 ", StringComparison.Ordinal), "Reset did not clear tool metadata.");
        Check((await Send("G3I-10Z4F600")).SequenceEqual(["error:32"]), "A helical arc needs an in-plane axis.");
        Check((await Send("G2I5F600")).SequenceEqual(["error:26"]), "An explicit arc needs axis words.");
        Check((await Send("G91G2X0I5F600")).SequenceEqual(["ok"]), "An explicit incremental full circle is valid.");
        using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!(await Send("?"))[0].StartsWith("<Idle", StringComparison.Ordinal))
            await Task.Delay(20, settle.Token);
        Check((await Send("I5J0")).SequenceEqual(["error:36"]), "Unused modal arc offsets must be rejected.");
    }

    private static async Task CancelsPreparationBeforeDispatchAsync()
    {
        var program = Parse("G21G91\nG1F600\n" + string.Concat(Enumerable.Repeat("X0.001\n", 5000)));
        foreach (bool stop in new[] { true, false })
        {
            await WithController(async (c, t) =>
            {
                // Pause exactly at the first post-parse write boundary. This does not
                // depend on parser duration, thread-pool scheduling or a sleep race.
                t.HoldJobSetupBeforeWrite = true;
                var run = c.StartJobAsync(program);
                await t.JobSetupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(c.Job.State == GCodeJobState.Preparing && c.JobProgram is null,
                    "The preparation gate was not reached before publishing run geometry.");
                if (stop) await c.StopJobAsync().WaitAsync(TimeSpan.FromSeconds(3));
                else await c.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
                await ThrowsAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
                Check(run.IsCompleted, "The cancelled preparation task did not finish.");
                Check(!c.Snapshot.Connected && !c.Snapshot.Busy && !c.Job.IsActive && c.JobProgram is null,
                    "Cancelled preparation retained a live session or published stale geometry.");
                Check(c.Job.AcknowledgedLines == 0 && c.Job.CurrentSourceLine == 0
                    && t.ForwardedCommands.All(command => command.StartsWith('$')),
                    "An obsolete preparation continuation forwarded setup or source commands after cancellation.");
                Check(t.Realtime.Contains((byte)0x18), "Cancelling the preparation write did not deliver reset.");
                Check(c.Job.State == (stop ? GCodeJobState.Stopped : GCodeJobState.Failed),
                    "Cancelled preparation lost its Stop/disconnect result.");
            });
        }
    }

    private static async Task CompletesOnlyAfterIdleAsync()
    {
        await WithController(async (c, t) =>
        {
            t.Inner.MotionDuration = TimeSpan.FromMilliseconds(180);
            var program = Parse("G21 G90\nG0 X0 Y0 Z5\nG1 X4 Y3 F600\nG91 G1 X2 Z-1\nG90 G0 Z5\nM2");
            var run = c.StartJobAsync(program);
            await UntilAsync(() => c.Snapshot.State == "Run");
            Check(!run.IsCompleted && c.Job.IsActive && !c.Snapshot.CanMutate, "Acknowledgement must not finish the job while movement is active.");
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Check(c.Job.State == GCodeJobState.Completed && c.Snapshot.IsIdle && !c.Snapshot.Busy, "Expected completed Idle job.");
            Check(c.Job.AcknowledgedLines == program.Lines.Count, "Every source command must be acknowledged.");
            Position(c.Snapshot.WorkPosition, 6, 3, 5);
            var commands = t.Commands.ToArray();
            Check(commands.Last() == "M5 M9", "Job completion must synchronize tool and coolant off.");
            foreach (var line in program.Lines) Check(commands.Count(x => x == line.Command) == 1, $"Line was skipped or replayed: {line.Command}");
            Position(c.JobProgram!.Segments[0].Start, 10, 20, 5);
        });
    }

    private static async Task HoldsPendingAcknowledgementAndResumesAsync()
    {
        await WithController(async (c, t) =>
        {
            t.Inner.MotionDuration = TimeSpan.FromMilliseconds(950);
            var program = Parse("G21 G90\nG1 X20 F600\nG1 Y30\nG1 X25\nM5");
            var run = c.StartJobAsync(program);
            await UntilAsync(() => c.Snapshot.State == "Run" && t.Commands.Contains("G1Y30"));
            Task? prematureResume = null;
            bool checkingPause = true;
            c.StateChanged += () =>
            {
                if (checkingPause && c.Job.State == GCodeJobState.Paused && prematureResume is null)
                {
                    Check(!c.Job.CanResume, "Resume became available before the pause operation completed.");
                    prematureResume = c.ResumeJobAsync();
                }
            };
            await c.PauseJobAsync();
            checkingPause = false;
            Check(prematureResume is not null, "The test did not observe pause confirmation.");
            await ThrowsAsync(() => prematureResume!);
            Check(!t.Realtime.Contains((byte)'~'), "Resume was sent before pause confirmation had completed.");
            Check(c.Job.State == GCodeJobState.Paused && c.Snapshot.State == "Hold:0", "Pause must await confirmed Hold:0.");
            var before = c.Snapshot.WorkPosition;
            int sent = t.Commands.Count;
            // Exceeds the normal acknowledgement timeout while a planner command
            // remains pending, which is legitimate during feed hold.
            await Task.Delay(700);
            Check(c.Snapshot.Connected && !run.IsCompleted && c.Job.IsActive, "Feed hold must not trigger the ordinary command timeout.");
            Check(t.Commands.Count == sent, "A source line was dispatched while paused.");
            Position(c.Snapshot.WorkPosition, before!.X, before.Y, before.Z);
            await ThrowsAsync(() => c.JogAsync('X', 1, 100));
            await ThrowsAsync(() => c.SendConsoleAsync("G0 X100"));
            await ThrowsAsync(() => c.SetWorkDatumAsync());
            await ThrowsAsync(() => c.CancelJogAsync());
            await c.ResumeJobAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(12));
            Position(c.Snapshot.WorkPosition, 25, 30, 5);
            Check(c.Job.State == GCodeJobState.Completed, "The explicitly resumed job did not finish.");
            Check(t.Realtime.Count(x => x == (byte)'~') == 1, "Resume must issue one explicit cycle start.");
        }, commandTimeout: TimeSpan.FromMilliseconds(250));
    }

    private static async Task StopDiscardsJobAndLateAcknowledgementAsync()
    {
        await WithController(async (c, t) =>
        {
            t.Inner.MotionDuration = TimeSpan.FromSeconds(2);
            var run = c.StartJobAsync(Parse("G21 G90\nG1 X20 F600\nG1 Y30\nM5\nG1 X99"));
            await UntilAsync(() => c.Snapshot.State == "Run");
            await c.StopJobAsync();
            await ThrowsAsync(() => run);
            Check(c.Job.State == GCodeJobState.Stopped && !c.Snapshot.Connected, "Stop must discard the job and disconnect.");
            Check(t.Realtime.Contains((byte)0x18), "Stop must reset the planner before closing.");
            var realtime = t.Realtime.ToArray();
            Check(Array.IndexOf(realtime, (byte)'!') >= 0 && Array.IndexOf(realtime, (byte)'!') < Array.IndexOf(realtime, (byte)0x18),
                "Job Stop did not hold before resetting.");
            Check(!t.Commands.Contains("G1X99"), "Commands continued after Stop.");
            t.Emit("ok");
            Check(c.Job.State == GCodeJobState.Stopped, "A late acknowledgement changed a stopped job.");
            await c.ConnectAsync();
            await ThrowsAsync(() => c.ResumeJobAsync());
            Check(!t.Commands.Contains("G1X99"), "Reconnect replayed the file.");
        });
    }

    private static async Task ErrorAbortsWithoutContinuingAsync()
    {
        await WithController(async (c, t) =>
        {
            t.Inner.FailNextCommand = "G1 Y30";
            await ThrowsAsync(() => c.StartJobAsync(Parse("G21 G90\nG1 X20 F600\nG1 Y30\nM5\nG1 X99")));
            await UntilAsync(() => !c.Snapshot.Connected && !c.Snapshot.Busy);
            Check(c.Job.State == GCodeJobState.Failed && t.Realtime.Contains((byte)0x18), "A rejected line must fail the job and reset queued motion.");
            Check(!t.Commands.Contains("G1X99"), "Sender continued after an error.");
        });
    }

    private static async Task LostAcknowledgementClosesSessionAsync()
    {
        await WithController(async (c, t) =>
        {
            t.Inner.IgnoreNextCommand = "G21 G90";
            await ThrowsAsync(() => c.StartJobAsync(Parse("G21 G90\nG1 X20 F600")));
            Check(c.Job.State == GCodeJobState.Failed && !c.Snapshot.Connected, "Lost acknowledgement must close the session.");
            Check(!t.Commands.Contains("G1X20F600"), "Sender continued after a missing acknowledgement.");
            t.Emit("ok");
            Check(c.Job.State == GCodeJobState.Failed, "A late acknowledgement changed a failed job.");
        }, commandTimeout: TimeSpan.FromMilliseconds(250));
    }

    private static async Task RejectsAmbiguousOriginAsync()
    {
        await WithController(async (c, t) =>
        {
            t.NonzeroToolOffset = true;
            await ThrowsAsync(() => c.StartJobAsync(Parse("G21 G90\nG1 X20 F600")));
            Check(c.Job.State == GCodeJobState.Failed && c.Snapshot.Connected, "Origin validation should fail before dispatch, keeping a synchronized session.");
            Check(!t.Commands.Any(x => x.StartsWith("M5 M9 G21", StringComparison.Ordinal) || x == "G1X20F600"), "Motion/modal setup was sent with an ambiguous origin.");
        });
    }

    private static async Task FaultsAbortQueuedMotionAsync()
    {
        foreach (string fault in new[] { "reset", "alarm", "disconnect" })
        {
            await WithController(async (c, t) =>
            {
                t.Inner.MotionDuration = TimeSpan.FromSeconds(2);
                var run = c.StartJobAsync(Parse("G21 G90\nG1 X20 F600\nG1 Y30\nM5\nG1 X99"));
                await UntilAsync(() => c.Snapshot.State == "Run");
                if (fault == "reset") t.Emit("Grbl 1.1h ['$' for help]");
                else if (fault == "alarm") t.Emit("ALARM:1");
                else t.Inner.InjectFault();
                await ThrowsAsync(() => run);
                await UntilAsync(() => !c.Snapshot.Connected && !c.Snapshot.Busy);
                Check(c.Job.State == GCodeJobState.Failed, $"{fault} did not invalidate the active job.");
                Check(!t.Commands.Contains("G1X99"), $"{fault} allowed queued commands to continue.");
                await ThrowsAsync(() => c.ResumeJobAsync());
            });
        }
    }

    private static GCodeProgram Parse(string text) => GCodeParser.Parse(text, "test.nc");

    private static async Task DisconnectWaitsForHoldOrTimeoutAsync()
    {
        foreach (bool release in new[] { true, false })
        {
            await WithController(async (c, t) =>
            {
                t.Inner.MotionDuration = TimeSpan.FromSeconds(2);
                var run = c.StartJobAsync(Parse("G21 G90\nG1 X20 F600\nM5\nG1 X25"));
                await UntilAsync(() => c.Snapshot.State == "Run");
                t.HoldDecelerating = true;
                var first = c.DisconnectAsync();
                var second = c.DisconnectAsync();
                await t.HoldReport.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Check(!t.Realtime.Contains((byte)0x18) && !first.IsCompleted && !second.IsCompleted,
                    "Disconnect reset or released the machine while still decelerating.");
                if (release) t.HoldDecelerating = false;
                await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(4));
                await ThrowsAsync(() => run);
                Check(!t.Commands.Contains("G1X25") && t.Realtime.Count(x => x == 0x18) == 1 &&
                    c.Snapshot.Message.Contains(release ? "Feed hold confirmed" : "ALARM:3"),
                    "Concurrent disconnect did not report the hold outcome or flush motion exactly once.");
            });
        }
    }

    private static async Task RejectsTravelAndStaleConfirmationAsync()
    {
        await WithController(async (c, t) =>
        {
            await ThrowsAsync(() => c.StartJobAsync(Parse("G21 G90\nG1 X220 F600")));
            Check(c.Job.Message.Contains("X travel") && c.Snapshot.Connected, "Positive machine-space travel passed preflight.");
            await ThrowsAsync(() => c.StartJobAsync(Parse("G21 G91\nG1 X-510 F600")));
            Check(c.Job.Message.Contains("X travel"), "Offset incremental travel passed preflight.");
            await ThrowsAsync(() => c.StartJobAsync(Parse("G21 G91\nG1 X1 F600"), confirmedWorkPosition: new(0, 0, 0)));
            Check(c.Job.Message.Contains("after setup confirmation") && !t.Commands.Any(x => x.StartsWith("M5 M9 G21")),
                "Changed setup position allowed dispatch.");
        });
    }

    private static async Task UnlockAndIdleDwellAsync()
    {
        await WithController(async (c, t) =>
        {
            await c.SendConsoleAsync("$22=0");
            t.Inner.SetStatusForTest("Alarm");
            await c.SendConsoleAsync("$X");
            Check(c.Snapshot.IsIdle && c.Snapshot.Message.Contains("position", StringComparison.OrdinalIgnoreCase) &&
                !t.Commands.Contains("$H"), "Alarm recovery did not work without homing.");
            t.Inner.MotionDuration = TimeSpan.FromMilliseconds(30);
            var run = c.StartJobAsync(Parse("G21 G90\nG4 P0.8\nG1 X20 F600"));
            await UntilAsync(() => t.Commands.Contains("G4P0.8"));
            await Task.Delay(400);
            Check(c.Snapshot.IsIdle && !run.IsCompleted && !t.Commands.Contains("G1X20F600"), "Dwell did not remain pending at Idle.");
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }, commandTimeout: TimeSpan.FromMilliseconds(250));
    }

    private static async Task BuffersLaserWithinReportedCapacityAsync()
    {
        await WithController(async (c, t) =>
        {
            await c.SwitchModeAsync(true);
            await c.SetWorkDatumAsync();
            t.Inner.MotionDuration = TimeSpan.FromMilliseconds(100);
            t.DelayLaserReplies = true;
            var source = "G21 G90\n" + string.Join("\n", Enumerable.Range(1, 12).Select(x => $"G1X{x}F600"));
            var run = c.StartJobAsync(Parse(source));
            await UntilAsync(() => t.Commands.Contains("G1X3F600"));
            await Task.Delay(50);
            var buffered = t.Commands.Where(cmd => cmd.StartsWith("G1X")).ToArray();
            Check(buffered.Length == 3 && buffered.Sum(cmd => cmd.Length + 1) <= 31,
                "Laser streaming exceeded the advertised byte window or waited one round trip per line.");
            t.ReleaseLaserReplies();
            await run.WaitAsync(TimeSpan.FromSeconds(8));
            Check(c.Job.AcknowledgedLines == 13 && c.Job.State == GCodeJobState.Completed, "Buffered responses lost source progress.");
            Position(c.Snapshot.WorkPosition, 12, 0, 0);
        });
    }

    private static async Task WithController(Func<GrblController, RecordingTransport, Task> test, TimeSpan? commandTimeout = null)
    {
        var transport = new RecordingTransport();
        await using var controller = new GrblController(transport, commandTimeout ?? TimeSpan.FromMilliseconds(500), TimeSpan.Zero);
        await controller.ConnectAsync();
        await test(controller, transport);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline) throw new Exception("Timed out waiting for job test state.");
            await Task.Delay(20);
        }
    }

    private static async Task ThrowsAsync(Func<Task> action)
    {
        try { await action(); }
        catch { return; }
        throw new Exception("Expected the job operation to reject the request.");
    }

    private static void Position(AxisPosition? position, double x, double y, double z) =>
        Check(position is not null && Math.Abs(position.X - x) < 0.002 && Math.Abs(position.Y - y) < 0.002 && Math.Abs(position.Z - z) < 0.002,
            $"Unexpected position: {position}; expected {x}, {y}, {z}.");

    private static void Check(bool success, string message) { if (!success) throw new Exception(message); }

    private sealed class RecordingTransport : IGrblTransport
    {
        public SimulatedGrblTransport Inner { get; } = new();
        public ConcurrentQueue<string> Commands { get; } = new();
        public ConcurrentQueue<string> ForwardedCommands { get; } = new();
        public ConcurrentQueue<byte> Realtime { get; } = new();
        public bool HoldJobSetupBeforeWrite { get; set; }
        public TaskCompletionSource<bool> JobSetupEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool NonzeroToolOffset { get; set; }
        public bool DelayLaserReplies { get; set; }
        public volatile bool HoldDecelerating;
        public TaskCompletionSource<bool> HoldReport { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _replyLock = new();
        private int _delayedReplies;
        public bool IsOpen => Inner.IsOpen;
        public event Action<string>? LineReceived;
        public event Action<Exception>? Faulted;

        public RecordingTransport()
        {
            Inner.LineReceived += line =>
            {
                if (HoldDecelerating && line.StartsWith("<Hold:0|", StringComparison.Ordinal))
                {
                    line = "<Hold:1|" + line[8..];
                    HoldReport.TrySetResult(true);
                }
                lock (_replyLock)
                {
                    if (DelayLaserReplies && line == "ok" && Commands.LastOrDefault()?.StartsWith("G1X", StringComparison.Ordinal) == true)
                    { _delayedReplies++; return; }
                }
                Emit(NonzeroToolOffset && line.StartsWith("[TLO:", StringComparison.Ordinal) ? "[TLO:2.000]"
                    : line.StartsWith("[OPT:", StringComparison.Ordinal) ? "[OPT:V,15,32]" : line);
            };
            Inner.Faulted += error => Faulted?.Invoke(error);
        }
        public void ReleaseLaserReplies()
        {
            int count;
            lock (_replyLock)
            {
                DelayLaserReplies = false;
                count = _delayedReplies;
                _delayedReplies = 0;
            }
            for (int i = 0; i < count; i++) Emit("ok");
        }
        public void Emit(string line) => LineReceived?.Invoke(line);
        public Task OpenAsync(CancellationToken ct = default) => Inner.OpenAsync(ct);
        public Task CloseAsync() => Inner.CloseAsync();
        public ValueTask DisposeAsync() => Inner.DisposeAsync();
        public async Task WriteAsync(byte[] data, CancellationToken ct = default)
        {
            if (data.Length == 1) Realtime.Enqueue(data[0]);
            else
            {
                var command = Encoding.ASCII.GetString(data).Trim();
                Commands.Enqueue(command);
                if (HoldJobSetupBeforeWrite && command == "M5 M9 G21 G90 G17 G94 G54 G40 G49 G80 S0")
                {
                    JobSetupEntered.TrySetResult(true);
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                ForwardedCommands.Enqueue(command);
            }
            await Inner.WriteAsync(data, ct).ConfigureAwait(false);
        }
    }
}
