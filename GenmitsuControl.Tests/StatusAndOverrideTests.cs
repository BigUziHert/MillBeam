using System.Collections.Concurrent;
using System.Text;
using GenmitsuControl.Core;

namespace GenmitsuControl.Tests;

/// <summary>Readable GRBL codes, live status fields (FS/F, Pn, Ov, A) and real-time overrides.</summary>
internal static partial class Program
{
    private static readonly (GrblOverride Command, byte Value, string Label)[] OverrideBytes =
    [
        (GrblOverride.FeedReset, 0x90, "Feed override 100%"),
        (GrblOverride.FeedPlus10, 0x91, "Feed override +10%"),
        (GrblOverride.FeedMinus10, 0x92, "Feed override -10%"),
        (GrblOverride.FeedPlus1, 0x93, "Feed override +1%"),
        (GrblOverride.FeedMinus1, 0x94, "Feed override -1%"),
        (GrblOverride.RapidFull, 0x95, "Rapid override 100%"),
        (GrblOverride.RapidHalf, 0x96, "Rapid override 50%"),
        (GrblOverride.RapidQuarter, 0x97, "Rapid override 25%"),
        (GrblOverride.SpindleReset, 0x99, "Spindle override 100%"),
        (GrblOverride.SpindlePlus10, 0x9A, "Spindle override +10%"),
        (GrblOverride.SpindleMinus10, 0x9B, "Spindle override -10%"),
        (GrblOverride.SpindlePlus1, 0x9C, "Spindle override +1%"),
        (GrblOverride.SpindleMinus1, 0x9D, "Spindle override -1%"),
    ];

    private static async Task RunStatusAndOverrideTests()
    {
        await RunGrblCodeTests();
        await RunLiveStatusTests();
        await RunOverrideTests();
        await RunSimulatorStatusTests();
    }

    private static async Task RunGrblCodeTests()
    {
        await Run("GRBL error, alarm and state descriptions cover every documented code", async () =>
        {
            foreach (int code in Enumerable.Range(1, 17).Concat(Enumerable.Range(20, 19)))
            {
                var description = GrblCodes.DescribeError(code);
                Check(!string.IsNullOrWhiteSpace(description) && description.EndsWith('.'), $"error:{code} has no description.");
                // The console classifies a line with '<', '|' and '>' as a status report.
                Check(!description!.Contains('|') && !description.Contains('>'), $"error:{code} description could be mistaken for a status report.");
            }
            foreach (int code in new[] { int.MinValue, -1, 0, 18, 19, 39, 100, int.MaxValue })
                Check(GrblCodes.DescribeError(code) is null, $"Undocumented error:{code} received a description.");
            foreach (int code in Enumerable.Range(1, 9))
            {
                var description = GrblCodes.DescribeAlarm(code);
                Check(!string.IsNullOrWhiteSpace(description) && !description.Contains('|') && !description.Contains('>'), $"ALARM:{code} has no usable description.");
            }
            foreach (int code in new[] { -1, 0, 10, 99 })
                Check(GrblCodes.DescribeAlarm(code) is null, $"Undocumented ALARM:{code} received a description.");

            Check(GrblCodes.DescribeError(1)!.StartsWith("Expected command letter: G-code words consist of a letter and a value. Letter was not found.", StringComparison.Ordinal), "error:1 text differs from GRBL.");
            Check(GrblCodes.DescribeError(3)!.Contains("'$' system command was not recognized or supported", StringComparison.Ordinal), "error:3 text differs from GRBL.");
            Check(GrblCodes.DescribeError(8)!.Contains("'$' command cannot be used unless Grbl is Idle", StringComparison.Ordinal), "error:8 text differs from GRBL.");
            Check(GrblCodes.DescribeError(9)!.Contains("G-code locked out during alarm or jog state", StringComparison.Ordinal), "error:9 text differs from GRBL.");
            Check(GrblCodes.DescribeError(15) == "Jog target exceeds machine travel. Jog command has been ignored.", "error:15 text differs from GRBL.");
            Check(GrblCodes.DescribeError(20) == "Unsupported or invalid g-code command found in block.", "error:20 text differs from GRBL.");
            Check(GrblCodes.DescribeError(22) == "Feed rate has not yet been set or is undefined.", "error:22 text differs from GRBL.");
            Check(GrblCodes.DescribeAlarm(1)!.Contains("likely lost") && GrblCodes.DescribeAlarm(1)!.Contains("re-homing"), "ALARM:1 must state that position is likely lost.");
            Check(GrblCodes.DescribeAlarm(2)!.Contains("retained") && GrblCodes.DescribeAlarm(2)!.Contains("unlocked"), "ALARM:2 must state that position is retained.");
            Check(GrblCodes.DescribeAlarm(3)!.Contains("Reset while in motion") && GrblCodes.DescribeAlarm(3)!.Contains("likely lost"), "ALARM:3 must state that position is likely lost.");
            Check(GrblCodes.DescribeAlarm(4)!.Contains("already triggered") && GrblCodes.DescribeAlarm(5)!.Contains("did not contact"), "Probe alarms are not distinguishable.");
            Check(GrblCodes.DescribeAlarm(8)!.Contains("pull-off") && GrblCodes.DescribeAlarm(9)!.Contains("limit switch"), "Homing alarms are not distinguishable.");

            var states = new Dictionary<string, string>
            {
                ["Hold:0"] = "Hold complete. Ready to resume.",
                ["Hold:1"] = "Hold in progress. Reset will throw an alarm.",
                ["Door:0"] = "Door closed. Ready to resume.",
                ["Door:1"] = "Machine stopped. Door still ajar. Can't resume until closed.",
                ["Door:2"] = "Door opened. Hold (or parking retract) in progress.",
                ["Door:3"] = "Door closed and resuming. Restoring from park, if applicable.",
            };
            foreach (var (state, text) in states) Check(GrblCodes.DescribeState(state) == text, $"{state} description differs from GRBL.");
            foreach (var state in new[] { "Idle", "Run", "Jog", "Home", "Alarm", "Check", "Sleep" })
                Check(!string.IsNullOrWhiteSpace(GrblCodes.DescribeState(state)), $"{state} has no description.");
            Check(GrblCodes.DescribeState("Alarm")!.Contains("locked out"), "The Alarm state description does not explain the lockout.");
            foreach (var state in new[] { "Hold:2", "Door:4", "Hold", "Bogus", "", "Disconnected" })
                Check(GrblCodes.DescribeState(state) is null, $"Unknown state '{state}' received a description.");
            await Task.CompletedTask;
        });

        await Run("Annotate describes exact error and ALARM lines and leaves every other line unchanged", async () =>
        {
            Check(GrblCodes.Annotate("error:22") == "error:22 (Feed rate has not yet been set or is undefined.)", "error:22 was not annotated.");
            Check(GrblCodes.Annotate("ERROR:22") == "ERROR:22 (Feed rate has not yet been set or is undefined.)", "Error annotation must be case-insensitive and keep the raw text.");
            Check(GrblCodes.Annotate("error:20") == "error:20 (Unsupported or invalid g-code command found in block.)", "error:20 was not annotated.");
            Check(GrblCodes.Annotate("ALARM:5") == $"ALARM:5 ({GrblCodes.DescribeAlarm(5)})", "ALARM:5 was not annotated.");
            Check(GrblCodes.Annotate("alarm:1") == $"alarm:1 ({GrblCodes.DescribeAlarm(1)})", "Alarm annotation must be case-insensitive.");
            Check(GrblCodes.Annotate("error:05") == $"error:05 ({GrblCodes.DescribeError(5)})", "A zero-padded code was not recognized.");
            // Documented choice: an unknown code is left exactly as received.
            foreach (var line in new[] { "ok", "error:999", "error:0", "error:18", "ALARM:10", "ALARM:0", "error:", "error:x", "error: 22",
                "error:22 ", "error:+22", "error:-1", "error:2.0", "error:1234567890", "error:99999999999999999999", "errors:2", "ALARMS:2",
                "[MSG:'$H'|'$X' to unlock]", "<Idle|MPos:0.000,0.000,0.000|FS:0,0>", "Grbl 1.1h ['$' for help]", "$22=1", "" })
                Check(GrblCodes.Annotate(line) == line, $"'{line}' must be returned unchanged.");
            foreach (var line in new[] { "error:22", "ALARM:3", "error:999" })
                Check(GrblCodes.Annotate(GrblCodes.Annotate(line)) == GrblCodes.Annotate(line), $"Annotating '{line}' twice appended a second description.");
            await MustFail(() => Task.FromResult(GrblCodes.Annotate(null!)));
        });

        await Run("A rejected command reports the GRBL description while keeping the raw response", async () => await WithController(async (c, t) =>
        {
            var log = new ConcurrentQueue<string>();
            c.Log += log.Enqueue;
            t.FailNextCommand = "G0 X1";
            var rejected = await Expect<GrblCommandException>(() => c.SendConsoleAsync("G0 X1"));
            Check(rejected.Response == "error:9" && rejected.Command == "G0 X1", "The exception lost the raw controller response or command.");
            Check(rejected.Message == "Controller rejected 'G0 X1': error:9 (G-code locked out during alarm or jog state.)", $"Unexpected rejection text: {rejected.Message}");
            Check(log.Contains("< error:9 (G-code locked out during alarm or jog state.)") && !log.Contains("< error:9"), "The console log does not show the described error.");
            Check(c.Snapshot.Message.Contains("error:9 (G-code locked out during alarm or jog state.)"), "The operator message does not include the error description.");
            Check(c.Snapshot.Connected && c.Snapshot.CanMutate, "A described rejection changed the connection or interlocks.");
            Check(t.Commands.Count(x => x == "G0 X1") == 1, "The rejected command was replayed.");
        }));

        await Run("An ALARM line states its GRBL description in the message, log and pending failure", async () => await WithController(async (c, t) =>
        {
            var log = new ConcurrentQueue<string>();
            c.Log += log.Enqueue;
            t.State = "Alarm";
            t.Emit("ALARM:2");
            Check(c.Snapshot.Message == $"Controller ALARM:2 ({GrblCodes.DescribeAlarm(2)}). Inspect the machine before continuing.", $"Unexpected alarm message: {c.Snapshot.Message}");
            Check(log.Contains($"< ALARM:2 ({GrblCodes.DescribeAlarm(2)})"), "The console log does not show the described alarm.");
            Check(c.Snapshot.State.StartsWith("Alarm", StringComparison.Ordinal) && !c.Snapshot.CanMutate, "ALARM did not lock out mutation.");

            t.State = "Idle";
            t.DropNextCommand = "$G";
            var pending = c.SendConsoleAsync("$G");
            await WaitUntil(() => t.Commands.Contains("$G"), TimeSpan.FromSeconds(1));
            t.State = "Alarm";
            t.Emit("ALARM:1");
            var failed = await Expect<GrblCommandException>(() => pending);
            Check(failed.Response == "ALARM:1" && failed.Message.Contains(GrblCodes.DescribeAlarm(1)!), "A command failed by ALARM lost the raw alarm or its description.");
        }));

        await Run("A rejected job line names the GRBL error in the job message", async () =>
        {
            await using var t = new SimulatedGrblTransport { MotionDuration = TimeSpan.FromMilliseconds(40), FailNextCommand = "G1 Y30" };
            await using var c = new GrblController(t, TimeSpan.FromMilliseconds(500), TimeSpan.Zero);
            await c.ConnectAsync();
            await MustFail(() => c.StartJobAsync(GCodeParser.Parse("G21 G90\nG1 X20 F600\nG1 Y30\nM5\nG1 X25", "reject.nc")));
            await WaitUntil(() => !c.Snapshot.Connected && !c.Snapshot.Busy, TimeSpan.FromSeconds(3));
            Check(c.Job.State == GCodeJobState.Failed && c.Job.Message.StartsWith(
                "Job rejected: error:20 (Unsupported or invalid g-code command found in block.). No further lines will be sent.", StringComparison.Ordinal),
                $"Unexpected job rejection text: {c.Job.Message}");
        });
    }

    private static async Task RunLiveStatusTests()
    {
        await Run("Status before any Ov field leaves overrides unknown and Pn-absent means no active input", async () => await WithController(async (c, t) =>
        {
            var s = c.Snapshot;
            Check(s.FeedOverride is null && s.RapidOverride is null && s.SpindleOverride is null && s.Accessories is null, "Overrides were invented before GRBL reported them.");
            Check(s.InputPins == "" && s.LiveFeedRate == 0 && s.LiveSpindleSpeed == 0, "FS:0,0 without Pn was not reported as stopped with no active input.");
            Check(!t.Realtime.Any(b => b is >= 0x90 and <= 0x9D), "Connecting sent an override automatically.");
            await Task.CompletedTask;
        }));

        await Run("Status reports publish live feed, spindle, pins, overrides and accessories with GRBL retention rules", async () => await WithController(async (c, t) =>
        {
            async Task Settle(Func<ControllerSnapshot, bool> condition, string message)
            {
                t.SendStatus();
                try { await WaitUntil(() => condition(c.Snapshot), TimeSpan.FromSeconds(1)); }
                catch (TimeoutException) { throw new Exception(message); }
            }
            var s = c.Snapshot;
            Check(s.LiveFeedRate == 1250 && s.LiveSpindleSpeed == 8000, "FS feed and spindle were not parsed.");
            Check(s.InputPins == "XZP", $"Pn was not normalized to XYZPDHRS order: '{s.InputPins}'.");
            Check(s.FeedOverride == 110 && s.RapidOverride == 50 && s.SpindleOverride == 90, "Ov percentages were not parsed.");
            Check(s.Accessories == "SF", $"A was not normalized to SCFM order: '{s.Accessories}'.");

            t.StatusSuffix = "";
            await Settle(x => x.InputPins == "", "A report without Pn must mean no active input.");
            s = c.Snapshot;
            Check(s.FeedOverride == 110 && s.RapidOverride == 50 && s.SpindleOverride == 90 && s.Accessories == "SF",
                "Overrides or accessories were dropped by a report that did not include Ov.");

            t.StatusSuffix = "|Ov:120,100,100";
            await Settle(x => x.FeedOverride == 120 && x.Accessories == "", "Ov without A must mean no accessory is on.");
            Check(c.Snapshot.RapidOverride == 100 && c.Snapshot.SpindleOverride == 100, "A later Ov field was not applied.");

            t.StatusSuffix = "|Ov:1x0,100,100|A:M";
            await Settle(x => x.Accessories == "M", "A with a malformed Ov was not applied.");
            Check(c.Snapshot.FeedOverride == 120, "A malformed Ov field replaced the last valid override.");

            t.StatusSuffix = "|Pn:EPq";
            await Settle(x => x.InputPins == "PE", "Unfamiliar input letters must be kept after the known GRBL pins.");

            t.FeedSpeedField = "F:300";
            await Settle(x => x.LiveFeedRate == 300 && x.LiveSpindleSpeed is null, "F: must report feed only, with spindle unknown.");
            t.FeedSpeedField = "FS:abc,-5";
            await Settle(x => x.LiveFeedRate is null && x.LiveSpindleSpeed is null, "Malformed FS values must be unknown.");
            t.FeedSpeedField = "FS:612.5,0";
            await Settle(x => x.LiveFeedRate == 612.5 && x.LiveSpindleSpeed == 0, "A decimal feed was not parsed.");
            t.FeedSpeedField = "";
            await Settle(x => x.LiveFeedRate is null && x.LiveSpindleSpeed is null, "A report without FS/F must leave feed and spindle unknown.");

            await c.DisconnectAsync();
            s = c.Snapshot;
            Check(s.LiveFeedRate is null && s.LiveSpindleSpeed is null && s.InputPins is null && s.FeedOverride is null &&
                s.RapidOverride is null && s.SpindleOverride is null && s.Accessories is null, "Disconnect retained live status or overrides.");

            t.StatusSuffix = "";
            t.FeedSpeedField = "FS:0,0";
            await c.ConnectAsync();
            s = c.Snapshot;
            Check(s.FeedOverride is null && s.Accessories is null && s.InputPins == "", "Overrides from the previous session survived reconnecting.");
        }, setup: t => { t.FeedSpeedField = "FS:1250,8000"; t.StatusSuffix = "|Pn:PZX|Ov:110,50,90|A:FS"; }));

        await Run("Inch status reports convert the live feed to millimetres while S stays raw", async () => await WithController(async (c, t) =>
        {
            Check(c.Snapshot.ReportInches && Math.Abs(c.Snapshot.LiveFeedRate!.Value - 635) < 1e-9 && c.Snapshot.LiveSpindleSpeed == 12000,
                "$13=1 feed was not converted to mm/min, or S was scaled.");
            t.FeedSpeedField = "F:10";
            t.SendStatus();
            await WaitUntil(() => c.Snapshot.LiveFeedRate is { } feed && Math.Abs(feed - 254) < 1e-9, TimeSpan.FromSeconds(1));
            Position(c.Snapshot.MachinePosition, 50, 60, 10);
        }, setup: t => { t.Settings[13] = 1; t.ParserInches = true; t.FeedSpeedField = "FS:25,12000"; }));

        await Run("Live readings are withheld while status is not fresh and cleared by a controller reset", async () => await WithController(async (c, t) =>
        {
            t.State = "Alarm";
            t.SendStatus();
            // ALARM invalidates the last status: speed and pins must not be shown as live.
            t.SuppressStatus = true;
            t.Emit("ALARM:1");
            var s = c.Snapshot;
            Check(s.LiveFeedRate is null && s.LiveSpindleSpeed is null && s.InputPins is null, "Stale feed, spindle or pins were presented as live.");
            Check(s.FeedOverride == 105 && s.Accessories == "S", "Retained override state was lost without a reset.");
            t.SuppressStatus = false;
            t.SendStatus();
            await WaitUntil(() => c.Snapshot.InputPins == "X" && c.Snapshot.LiveFeedRate == 400, TimeSpan.FromSeconds(1));

            t.Emit("Grbl 1.1h ['$' for help]");
            s = c.Snapshot;
            Check(s.FeedOverride is null && s.RapidOverride is null && s.SpindleOverride is null && s.Accessories is null &&
                s.InputPins is null && s.LiveFeedRate is null, "A controller reset retained override or live status from before the reset.");
            await WaitUntil(() => !c.Snapshot.Busy, TimeSpan.FromSeconds(2));
        }, setup: t => { t.FeedSpeedField = "FS:400,1000"; t.StatusSuffix = "|Pn:X|Ov:105,100,100|A:S"; }));
    }

    private static async Task RunOverrideTests()
    {
        await Run("Each override command writes exactly its GRBL real-time byte and logs it", async () => await WithController(async (c, t) =>
        {
            Check(Enum.GetValues<GrblOverride>().Length == OverrideBytes.Length && OverrideBytes.Select(x => x.Value).Distinct().Count() == OverrideBytes.Length,
                "The override test table does not cover every command exactly once.");
            var log = new ConcurrentQueue<string>();
            c.Log += log.Enqueue;
            foreach (var (command, value, label) in OverrideBytes)
            {
                t.Realtime.Clear();
                t.Commands.Clear();
                await c.SendOverrideAsync(command);
                var written = t.Realtime.Where(b => b >= 0x80).ToArray();
                Check(written.SequenceEqual([value]), $"{command} wrote [{string.Join(", ", written.Select(b => $"0x{b:X2}"))}] instead of 0x{value:X2}.");
                Check(t.Commands.IsEmpty, $"{command} sent a line command.");
                Check(log.Contains($"> [{label} / 0x{value:X2}]"), $"{command} was not logged as '{label} / 0x{value:X2}'.");
            }
            Check(log.Contains("> [Feed override +10% / 0x91]"), "The feed override log format changed.");
            Check(c.Snapshot.Connected && c.Snapshot.CanMutate && !c.Snapshot.Busy, "An override changed the operation state.");
        }));

        await Run("Overrides are rejected before connecting, after disconnect, after disposal and for unknown commands", async () =>
        {
            var transport = new FakeTransport();
            var controller = new GrblController(transport, TimeSpan.FromMilliseconds(500), TimeSpan.Zero);
            var notConnected = await Expect<InvalidOperationException>(() => controller.SendOverrideAsync(GrblOverride.FeedPlus10));
            Check(notConnected.Message == "Connect to the controller first.", $"Unexpected message: {notConnected.Message}");
            await controller.ConnectAsync();
            await Expect<ArgumentOutOfRangeException>(() => controller.SendOverrideAsync((GrblOverride)99));
            await controller.DisconnectAsync();
            var disconnected = await Expect<InvalidOperationException>(() => controller.SendOverrideAsync(GrblOverride.SpindleReset));
            Check(disconnected.Message == "Connect to the controller first.", $"Unexpected message: {disconnected.Message}");
            await controller.DisposeAsync();
            await Expect<ObjectDisposedException>(() => controller.SendOverrideAsync(GrblOverride.FeedReset));
            Check(!transport.Realtime.Any(b => b >= 0x80), "A rejected override reached the serial port.");
        });

        await Run("Overrides apply while busy, during jogs, paused jogs and alarms without disturbing them", async () =>
        {
            await WithWorkController(async (c, t) =>
            {
                t.HoldWorkMove = true;
                var pending = c.MoveToWorkZeroAsync(500);
                await WaitUntil(() => c.Snapshot.State == "Run", TimeSpan.FromSeconds(2));
                Check(c.Snapshot.Busy && !pending.IsCompleted, "The work return was not in progress.");
                await c.SendOverrideAsync(GrblOverride.FeedMinus10);
                await c.SendOverrideAsync(GrblOverride.RapidQuarter);
                Check(t.Realtime.Contains((byte)0x92) && t.Realtime.Contains((byte)0x97) && !pending.IsCompleted && c.Snapshot.Busy,
                    "Overrides were blocked or ended the busy operation.");
                t.CompleteWorkMove();
                await pending;
                Check(c.Snapshot.IsIdle && !c.Snapshot.Busy && c.Snapshot.Message.StartsWith("At G54 work zero", StringComparison.Ordinal), "The operation did not finish normally after overrides.");
                Position(c.Snapshot.WorkPosition, 0, 0, 0);
            });
            await WithController(async (c, t) =>
            {
                await c.JogAsync('X', 10, 500);
                t.AdvanceJog(0.3);
                t.SendStatus();
                await c.SendOverrideAsync(GrblOverride.FeedPlus10);
                Check(c.Snapshot.CanPauseJog && t.JogTarget is not null, "An override disturbed the tracked jog.");
                await c.PauseJogAsync();
                await c.SendOverrideAsync(GrblOverride.SpindleMinus1);
                Check(c.Snapshot.IsJogPaused && c.Snapshot.CanResumeJog, "An override discarded the paused jog.");
                t.Commands.Clear();
                await c.ResumeJogAsync();
                Check(t.Commands.Count(IsMotion) == 1 && t.JogTarget is { X: 60 }, "Resume after an override did not continue to the original target.");
                t.AdvanceJog(1);
                t.State = "Alarm";
                t.SendStatus();
                await c.SendOverrideAsync(GrblOverride.FeedReset);
                Check(t.Realtime.Where(b => b >= 0x90).SequenceEqual(new byte[] { 0x91, 0x9D, 0x90 }), "Overrides were not all delivered in order.");
            });
        });

        await Run("An override write failure closes the connection; a caller cancellation does not", async () => await WithController(async (c, t) =>
        {
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Expect<OperationCanceledException>(() => c.SendOverrideAsync(GrblOverride.FeedPlus10, cancelled.Token));
            }
            Check(c.Snapshot.Connected && t.IsOpen && !t.Realtime.Any(b => b >= 0x80), "A cancelled override was sent or closed the connection.");
            t.BeforeRealtime = value => { if (value == 0x9A) throw new IOException("USB cable removed"); };
            await Expect<IOException>(() => c.SendOverrideAsync(GrblOverride.SpindlePlus10));
            await WaitUntil(() => !c.Snapshot.Connected && !t.IsOpen && !c.Snapshot.Busy, TimeSpan.FromSeconds(2));
            Check(c.Snapshot.Message.StartsWith("Override could not be delivered: USB cable removed", StringComparison.Ordinal), $"Unexpected message: {c.Snapshot.Message}");
        }));

        await Run("Closing without a reset states the overrides GRBL keeps; a delivered reset restores 100% and says nothing", async () =>
        {
            const string Released = "Disconnected. Serial port released for LightBurn.";
            const string Retained = " The controller last reported overrides of feed 100%, rapid 50% and spindle/laser 200%; they stay active until GRBL is reset or power-cycled.";
            static void Overridden(FakeTransport t) => t.StatusSuffix = "|Ov:100,50,200";
            // Closing the port leaves GRBL's overrides in place, so the next sender inherits them.
            await WithController(async (c, t) =>
            {
                var log = new ConcurrentQueue<string>();
                c.Log += log.Enqueue;
                t.Realtime.Clear();
                await c.DisconnectAsync();
                Check(c.Snapshot.Message == Released + Retained && log.Contains(Released + Retained), $"Unexpected message: {c.Snapshot.Message}");
                Check(c.Snapshot.SpindleOverride is null && t.Realtime.IsEmpty, "Disconnect wrote to the controller or kept presenting its overrides.");
            }, setup: Overridden);
            await WithController(async (c, t) =>
            {
                t.Fault("USB cable removed");
                await WaitUntil(() => !c.Snapshot.Connected && !c.Snapshot.Busy, TimeSpan.FromSeconds(2));
                Check(c.Snapshot.Message == "Serial connection lost: USB cable removed. Reconnect before continuing." + Retained, $"Unexpected message: {c.Snapshot.Message}");
            }, setup: Overridden);
            await WithController(async (c, t) =>
            {
                await c.StopAsync();
                Check(t.Realtime.Contains((byte)0x18) && c.Snapshot.Message.StartsWith("Software stop sent;", StringComparison.Ordinal) &&
                    !c.Snapshot.Message.Contains("override", StringComparison.Ordinal), $"Unexpected message after a delivered reset: {c.Snapshot.Message}");
            }, setup: Overridden);
            await WithController(async (c, t) =>
            {
                t.BeforeRealtime = value => { if (value == 0x18) throw new IOException("USB cable removed"); };
                await c.StopAsync();
                Check(c.Snapshot.Message.StartsWith("Software stop delivery could not be confirmed: USB cable removed.", StringComparison.Ordinal) &&
                    c.Snapshot.Message.EndsWith(Retained, StringComparison.Ordinal), $"Unexpected message after an undelivered reset: {c.Snapshot.Message}");
            }, setup: Overridden);
            // Nothing to state at 100%, or before GRBL has reported any override.
            foreach (var suffix in new[] { "|Ov:100,100,100", "" })
                await WithController(async (c, t) =>
                {
                    await c.DisconnectAsync();
                    Check(c.Snapshot.Message == Released, $"Unexpected message with '{suffix}': {c.Snapshot.Message}");
                }, setup: t => t.StatusSuffix = suffix);
        });

        await Run("Overrides change a running simulator job without disturbing acknowledgements and are never reset automatically", async () =>
        {
            await using var t = new SimulatedGrblTransport { MotionDuration = TimeSpan.FromMilliseconds(1000) };
            await using var c = new GrblController(t, TimeSpan.FromMilliseconds(500), TimeSpan.Zero);
            var log = new ConcurrentQueue<string>();
            c.Log += log.Enqueue;
            await c.ConnectAsync();
            Check(c.Snapshot.FeedOverride == 100 && c.Snapshot.RapidOverride == 100 && c.Snapshot.SpindleOverride == 100 && c.Snapshot.Accessories == "",
                "The simulator did not report GRBL's power-up overrides.");
            var program = GCodeParser.Parse("G21 G90\nG1 X20 F600\nG1 Y30\nG0 X25\nM5", "override.nc");
            var run = c.StartJobAsync(program);
            await WaitUntil(() => c.Snapshot.State == "Run", TimeSpan.FromSeconds(3));
            for (int i = 0; i < 5; i++) await c.SendOverrideAsync(GrblOverride.FeedMinus10);
            await c.SendOverrideAsync(GrblOverride.RapidQuarter);
            await c.SendOverrideAsync(GrblOverride.SpindlePlus10);
            await WaitUntil(() => c.Snapshot is { FeedOverride: 50, RapidOverride: 25, SpindleOverride: 110 }, TimeSpan.FromSeconds(2));
            await WaitUntil(() => c.Snapshot.LiveFeedRate is { } feed && Math.Abs(feed - 300) < 0.01, TimeSpan.FromSeconds(3));
            await WaitUntil(() => c.Snapshot.LiveFeedRate is { } feed && Math.Abs(feed - 250) < 0.01, TimeSpan.FromSeconds(4));
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Check(c.Job.State == GCodeJobState.Completed && c.Job.AcknowledgedLines == program.Lines.Count && c.Snapshot.IsIdle,
                "Overrides disturbed job acknowledgements or completion.");
            Position(c.Snapshot.WorkPosition, 25, 30, 5);
            Check(c.Snapshot.FeedOverride == 50 && c.Snapshot.RapidOverride == 25, "Overrides were reset at the end of the job.");
            Check(log.Count(line => line.StartsWith("> [", StringComparison.Ordinal) && line.Contains("override", StringComparison.Ordinal)) == 7,
                "An override was sent automatically.");

            // GRBL does not apply the feed override to jogs; FS shows the commanded jog feed.
            await c.JogAsync('X', -5, 600);
            await WaitUntil(() => c.Snapshot.State == "Jog" && c.Snapshot.LiveFeedRate is { } feed && Math.Abs(feed - 600) < 0.01, TimeSpan.FromSeconds(2));
            await WaitUntil(() => c.Snapshot.IsIdle, TimeSpan.FromSeconds(3));
        });
    }

    private static async Task RunSimulatorStatusTests()
    {
        await Run("Simulator applies, clamps and reports override bytes like GRBL", async () =>
        {
            await using var sim = new SimulatorWire(TimeSpan.FromMilliseconds(200));
            Check(await sim.Field("Ov") == "100,100,100" && await sim.Field("A") is null && await sim.Field("Pn") is null, "Unexpected power-up status.");
            await sim.Realtime(Enumerable.Repeat((byte)0x92, 10).Append((byte)0x94).ToArray());
            Check(await sim.Field("Ov") == "10,100,100", "Feed override did not clamp at 10%.");
            await sim.Realtime(0x90);
            Check(await sim.Field("Ov") == "100,100,100", "Feed override reset did not restore 100%.");
            await sim.Realtime(Enumerable.Repeat((byte)0x91, 15).Append((byte)0x93).ToArray());
            Check(await sim.Field("Ov") == "200,100,100", "Feed override did not clamp at 200%.");
            await sim.Realtime(0x94, 0x94, 0x92);
            Check(await sim.Field("Ov") == "188,100,100", "Fine and coarse feed decrements were not applied.");
            await sim.Realtime(0x96);
            Check(await sim.Field("Ov") == "188,50,100", "Rapid 50% was not applied.");
            await sim.Realtime(0x97);
            Check(await sim.Field("Ov") == "188,25,100", "Rapid 25% was not applied.");
            await sim.Realtime(0x95);
            Check(await sim.Field("Ov") == "188,100,100", "Rapid 100% was not applied.");
            await sim.Realtime(Enumerable.Repeat((byte)0x9B, 20).Append((byte)0x9C).ToArray());
            Check(await sim.Field("Ov") == "188,100,11", "Spindle override did not clamp at 10% before the fine increment.");
            await sim.Realtime(0x99);
            await sim.Realtime(Enumerable.Repeat((byte)0x9A, 11).Append((byte)0x9D).ToArray());
            Check(await sim.Field("Ov") == "188,100,199", "Spindle override did not clamp at 200% before the fine decrement.");
            var before = await sim.Status();
            await sim.Realtime(0x98, 0x9E, 0x80, 0xFF);
            Check(await sim.Status() == before, "Unassigned real-time bytes changed the simulator.");
            Check((await sim.Send("$G")).Contains("ok"), "Unassigned real-time bytes corrupted the line buffer.");
            await sim.Realtime(0x18);
            Check(await sim.Field("Ov") == "100,100,100", "Reset did not restore 100% overrides.");
        });

        await Run("Simulator reports accessories, input pins and overridden feed and spindle in report units", async () =>
        {
            await using var sim = new SimulatorWire(TimeSpan.FromMilliseconds(400));
            Check((await sim.Send("M3S500")).SequenceEqual(["ok"]), "M3 S500 was rejected.");
            Check(await sim.Field("A") == "S" && await sim.Field("FS") == "0,500", "Spindle CW state or speed was not reported.");
            await sim.Realtime(0x9A);
            Check(await sim.Field("FS") == "0,550", "The spindle override did not scale the reported speed.");
            await sim.Send("M4");
            await sim.Send("M8");
            Check(await sim.Field("A") == "CF", "CCW spindle and flood were not reported in GRBL order.");
            Check((await sim.Send("$G"))[0].Contains(" M4 M8 ", StringComparison.Ordinal), "$G did not report the spindle direction and flood.");
            await sim.Send("M5");
            Check(await sim.Field("A") == "F" && await sim.Field("FS") == "0,0", "Spindle off still reported speed or direction.");
            await sim.Send("M9");
            Check(await sim.Field("A") is null && await sim.Field("Ov") is not null, "A must be omitted when nothing is on, while Ov is still sent.");
            await sim.Send("M3S5000");
            Check(await sim.Field("FS") == "0,1000", "Spindle speed was not limited to $30.");
            await sim.Send("M5");

            sim.Transport.TestInputPins = "pzxQ";
            Check(await sim.Field("Pn") == "XZP", "Test input pins were not reported in GRBL order.");
            var status = await sim.Status();
            Check(status.IndexOf("|FS:", StringComparison.Ordinal) < status.IndexOf("|Pn:", StringComparison.Ordinal) &&
                status.IndexOf("|Pn:", StringComparison.Ordinal) < status.IndexOf("|WCO:", StringComparison.Ordinal), $"Status fields are not in GRBL order: {status}");
            sim.Transport.TestInputPins = "";
            Check(await sim.Field("Pn") is null, "Pn must be omitted when no input is active.");

            await sim.Realtime(0x92, 0x92, 0x92, 0x92, 0x92);
            await sim.Send("G1X5F600");
            Check(await sim.Field("FS") == "300,0", "A feed move did not report the feed override.");
            await sim.WaitIdle();
            await sim.Realtime(0x97);
            await sim.Send("G0X0");
            Check(await sim.Field("FS") == "250,0", "A rapid move did not report the rapid override.");
            await sim.WaitIdle();
            await sim.Send("$J=G91G21X1F800");
            Check(await sim.Field("FS") == "800,0", "A jog was scaled by an override.");
            await sim.WaitIdle();
            await sim.Send("$13=1");
            await sim.Send("$J=G91G21X1F635");
            Check(await sim.Field("FS") == "25,0", "Inch reports did not state the feed in inches per minute.");
            await sim.WaitIdle();
        });

        await Run("Controller reads simulator overrides, pins and accessories end to end", async () =>
        {
            await using var t = new SimulatedGrblTransport { MotionDuration = TimeSpan.FromMilliseconds(40) };
            await using var c = new GrblController(t, TimeSpan.FromMilliseconds(500), TimeSpan.Zero);
            await c.ConnectAsync();
            Check(c.Snapshot is { FeedOverride: 100, RapidOverride: 100, SpindleOverride: 100, Accessories: "", InputPins: "" }, "Initial simulator status was not read.");
            t.TestInputPins = "P";
            await WaitUntil(() => c.Snapshot.InputPins == "P", TimeSpan.FromSeconds(2));
            for (int i = 0; i < 10; i++) await c.SendOverrideAsync(GrblOverride.FeedMinus10);
            await c.SendOverrideAsync(GrblOverride.RapidHalf);
            await WaitUntil(() => c.Snapshot is { FeedOverride: 10, RapidOverride: 50 }, TimeSpan.FromSeconds(2));
            await c.SendConsoleAsync("M3 S800");
            await WaitUntil(() => c.Snapshot is { Accessories: "S", LiveSpindleSpeed: 800 }, TimeSpan.FromSeconds(2));
            await c.SendConsoleAsync("M5");
            await WaitUntil(() => c.Snapshot is { Accessories: "", LiveSpindleSpeed: 0 }, TimeSpan.FromSeconds(2));
            await c.SendConsoleAsync("$13=1");
            t.MotionDuration = TimeSpan.FromMilliseconds(1000);
            await c.JogAsync('X', 10, 600);
            await WaitUntil(() => c.Snapshot.State == "Jog" && c.Snapshot.LiveFeedRate is { } feed && Math.Abs(feed - 600) < 0.01, TimeSpan.FromSeconds(2));
            await WaitUntil(() => c.Snapshot.IsIdle, TimeSpan.FromSeconds(3));
            await c.SendConsoleAsync("$13=0");
            await c.DisconnectAsync();
            Check(c.Snapshot is { FeedOverride: null, InputPins: null, Accessories: null, LiveFeedRate: null }, "Disconnect retained simulator status.");
            await c.ConnectAsync();
            Check(c.Snapshot is { FeedOverride: 100, RapidOverride: 100, SpindleOverride: 100 }, "Reconnecting (a GRBL reset) did not report 100% overrides.");
        });
    }

    private static async Task<T> Expect<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T ex) { return ex; }
        throw new Exception($"Expected {typeof(T).Name}, but the operation reported success.");
    }

    /// <summary>Drives the simulator directly at the wire level, as a GRBL sender would.</summary>
    private sealed class SimulatorWire : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly List<string> _received = new();
        // Every line, including those a motion delivers later; never cleared.
        private readonly List<string> _transcript = new();
        public SimulatedGrblTransport Transport { get; }

        public SimulatorWire(TimeSpan motionDuration)
        {
            Transport = new SimulatedGrblTransport { MotionDuration = motionDuration };
            Transport.LineReceived += line => { lock (_gate) { _received.Add(line); _transcript.Add(line); } };
            Transport.OpenAsync().GetAwaiter().GetResult();
        }

        public int Mark() { lock (_gate) return _transcript.Count; }

        /// <summary>Non-status lines received since <paramref name="mark"/>, once <paramref name="last"/> has arrived.</summary>
        public async Task<string[]> RepliesSince(int mark, string last)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                string[] lines;
                lock (_gate) lines = _transcript.Skip(mark).Where(line => !line.StartsWith('<')).ToArray();
                if (lines.Contains(last)) return lines;
                if (DateTime.UtcNow > deadline) throw new TimeoutException($"'{last}' did not arrive; received [{string.Join(", ", lines)}].");
                await Task.Delay(10);
            }
        }

        public async Task<string[]> Send(string command) => await Write(Encoding.ASCII.GetBytes(command + "\n"));
        public async Task Realtime(params byte[] values) => await Write(values);
        public async Task<string> Status() => (await Write([(byte)'?'])).Single(line => line.StartsWith('<'));

        public async Task<string?> Field(string name)
        {
            var status = await Status();
            return status[1..^1].Split('|').FirstOrDefault(field => field.StartsWith(name + ":", StringComparison.Ordinal))?[(name.Length + 1)..];
        }

        public async Task WaitIdle()
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!(await Status()).StartsWith("<Idle|", StringComparison.Ordinal))
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("The simulator did not return to Idle.");
                await Task.Delay(20);
            }
        }

        private async Task<string[]> Write(byte[] data)
        {
            lock (_gate) _received.Clear();
            await Transport.WriteAsync(data);
            lock (_gate) return _received.ToArray();
        }

        public ValueTask DisposeAsync() => Transport.DisposeAsync();
    }
}
