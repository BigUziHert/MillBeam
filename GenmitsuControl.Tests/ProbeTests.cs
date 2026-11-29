using System.Collections.Concurrent;
using GenmitsuControl.Core;

namespace GenmitsuControl.Tests;

/// <summary>Z touch-plate probing (G38.2) against the wire-level fake and the simulator.</summary>
internal static partial class Program
{
    private static readonly ZProbeSettings Plate10 = new(10, 25, 50, 5);

    private static async Task RunProbeTests()
    {
        await RunProbeControllerTests();
        await RunProbeRefusalTests();
        await RunProbeFailureTests();
        await RunSimulatorProbeTests();
    }

    // A homed-style negative machine position: work (50, 40, 20); the plate surface is 15.5 mm below the bit.
    private static Task WithProbeController(Func<GrblController, FakeTransport, Task> test, Action<FakeTransport>? setup = null) =>
        WithController(test, t =>
        {
            t.Machine = new(-100, -80, -10);
            t.G54 = new(-150, -120, -30);
            t.ProbeSurfaceZ = -25.5;
            setup?.Invoke(t);
        });

    private static bool IsProbe(string command) => command.StartsWith("G38", StringComparison.Ordinal);
    private static string[] LineCommands(FakeTransport t) => t.Commands.Where(x => !x.StartsWith('$')).ToArray();

    private static async Task RunProbeControllerTests()
    {
        await Run("Probe Z sets only the G54 Z offset from the contact point and retracts", async () => await WithProbeController(async (c, t) =>
        {
            var pins = new ConcurrentQueue<string?>();
            c.StateChanged += () => pins.Enqueue(c.Snapshot.InputPins);
            t.Commands.Clear();
            var result = await c.ProbeZAsync(Plate10);
            Sequence(LineCommands(t), "M5", "G21 G90 G94 G54", "G38.2 Z-5 F50", "G10 L2 P1 Z-35.5", "G21 G90 G54 G0 Z15");
            Check(t.ProbeFeed == 50, "The probe did not use the requested feed.");
            Position(result.ContactMachine, -100, -80, -25.5);
            Check(result.PlateThickness == 10 && result.NewG54Z == -35.5, $"Unexpected probe result: {result}.");
            Check(Math.Abs(result.ContactMachine.Z - result.NewG54Z - 10) < 1e-9, "Work Z at the contact point is not the plate thickness.");
            Check(t.G54 == new AxisPosition(-150, -120, -35.5), $"G54 must change in Z only: {t.G54}.");
            Position(c.Snapshot.G54Offset, -150, -120, -35.5);
            // Retract 5 mm above the contact, verified from fresh reports.
            Position(t.Machine, -100, -80, -20.5);
            Position(c.Snapshot.MachinePosition, -100, -80, -20.5);
            Position(c.Snapshot.WorkPosition, 50, 40, 15);
            Check(c.Snapshot.Message == "Z probed: work Z zero set from the 10 mm plate; retracted 5 mm. Remove the probe clip and plate before cutting.",
                $"Unexpected message: {c.Snapshot.Message}");
            Check(c.Snapshot.IsIdle && c.Snapshot.CanMutate && !c.Snapshot.Busy, "Probing did not finish Idle.");
            Check(pins.Contains("P") && c.Snapshot.InputPins == "", "The probe input was not seen in contact and then released.");
        }));

        await Run("Probe waits for the cycle at the feed GRBL actually runs: the requested feed capped by $112", async () => await WithProbeController(async (c, t) =>
        {
            var log = new ConcurrentQueue<string>();
            c.Log += log.Enqueue;
            t.Commands.Clear();
            await c.ProbeZAsync(Plate10 with { FeedRate = 1000 });
            // 25 mm at the $112 = 100 mm/min GRBL runs takes 15 s, not 1.5 s; the command keeps the requested feed.
            Check(log.Contains("Probe cycle: at most 25 mm at 100 mm/min; GRBL limits the requested 1000 mm/min to the Z maximum rate ($112). Waiting up to 45 s for it to finish."),
                $"The probe deadline ignored $112: {log.FirstOrDefault(line => line.StartsWith("Probe cycle", StringComparison.Ordinal))}");
            Check(LineCommands(t).Contains("G38.2 Z-5 F1000") && t.ProbeFeed == 1000, "The probe command did not carry the requested feed.");
            // At or below $112 the requested feed applies.
            log.Clear();
            await c.ProbeZAsync(Plate10);
            Check(log.Contains("Probe cycle: at most 25 mm at 50 mm/min. Waiting up to 60 s for it to finish."),
                $"Unexpected probe deadline: {log.FirstOrDefault(line => line.StartsWith("Probe cycle", StringComparison.Ordinal))}");
        }, setup: t => t.Settings[112] = 100));

        await Run("Probe retract never rises above the height the probe started from", async () => await WithProbeController(async (c, t) =>
        {
            t.Commands.Clear();
            var result = await c.ProbeZAsync(Plate10);
            Check(result.NewG54Z == -21.5, $"Unexpected G54 Z {result.NewG54Z}.");
            Check(LineCommands(t).Last() == "G21 G90 G54 G0 Z11.5", $"Retract was not limited to the start height: {LineCommands(t).Last()}");
            Position(c.Snapshot.MachinePosition, -100, -80, -10);
            Position(c.Snapshot.WorkPosition, 50, 40, 11.5);
            Check(c.Snapshot.Message.Contains("retracted 1.5 mm.", StringComparison.Ordinal), $"Unexpected message: {c.Snapshot.Message}");
        }, setup: t => t.ProbeSurfaceZ = -11.5));

        await Run("Probe with inch reports converts the contact and offsets while commands stay in millimetres", async () => await WithProbeController(async (c, t) =>
        {
            t.Commands.Clear();
            var result = await c.ProbeZAsync(Plate10);
            Sequence(LineCommands(t), "M5", "G21 G90 G94 G54", "G38.2 Z-5 F50", "G10 L2 P1 Z-35.5", "G21 G90 G54 G0 Z15");
            Check(c.Snapshot.ReportInches && !t.ParserInches && t.Settings[13] == 1, "Probing changed the report or parser units unexpectedly.");
            Position(result.ContactMachine, -100, -80, -25.5);
            Check(Math.Abs(t.G54.Z + 35.5) < 1e-9 && t.G54.X == -150 && t.G54.Y == -120, $"G54 was not written in millimetres: {t.G54}.");
            Check(Math.Abs(c.Snapshot.G54Offset!.Z + 35.5) < 0.003, "The inch G54 readback was not converted.");
            Position(c.Snapshot.WorkPosition, 50, 40, 15);
        }, setup: t => { t.Settings[13] = 1; t.ParserInches = true; }));

        await Run("Probe accepts the setting boundaries: a 0 mm plate, fastest feed and shortest retract", async () => await WithProbeController(async (c, t) =>
        {
            var result = await c.ProbeZAsync(new ZProbeSettings(0, 25, 1000, 0.5));
            Check(result.NewG54Z == -25.5 && t.ProbeFeed == 1000, $"Unexpected result {result} at feed {t.ProbeFeed}.");
            Position(c.Snapshot.WorkPosition, 50, 40, 0.5);
            Check(c.Snapshot.Message.StartsWith("Z probed: work Z zero set from the 0 mm plate; retracted 0.5 mm.", StringComparison.Ordinal), $"Unexpected message: {c.Snapshot.Message}");
            // The largest settings pass validation; this one is then refused by the travel check.
            t.Commands.Clear();
            var refused = await Expect<InvalidOperationException>(() => c.ProbeZAsync(new ZProbeSettings(100, 200, 1000, 50)));
            Check(refused.Message.Contains("exceeds configured Z travel", StringComparison.Ordinal) && !t.Commands.Any(IsProbe), $"Unexpected refusal: {refused.Message}");
        }));
    }

    private static async Task RunProbeRefusalTests()
    {
        await Run("Probe settings are validated before any command", async () => await WithProbeController(async (c, t) =>
        {
            t.Commands.Clear();
            var invalid = new[]
            {
                Plate10 with { PlateThickness = -0.001 }, Plate10 with { PlateThickness = 100.001 }, Plate10 with { PlateThickness = double.NaN },
                Plate10 with { PlateThickness = double.PositiveInfinity }, Plate10 with { PlateThickness = double.NegativeInfinity },
                Plate10 with { MaxTravel = 0.999 }, Plate10 with { MaxTravel = 200.001 }, Plate10 with { MaxTravel = double.NaN },
                Plate10 with { FeedRate = 0.999 }, Plate10 with { FeedRate = 1000.001 }, Plate10 with { FeedRate = double.NaN }, Plate10 with { FeedRate = double.PositiveInfinity },
                Plate10 with { Retract = 0.499 }, Plate10 with { Retract = 50.001 }, Plate10 with { Retract = double.NaN },
            };
            foreach (var settings in invalid) await Expect<ArgumentOutOfRangeException>(() => c.ProbeZAsync(settings));
            await Expect<ArgumentNullException>(() => c.ProbeZAsync(null!));
            Check(t.Commands.IsEmpty && c.Snapshot.CanMutate && !c.Snapshot.Busy, "An invalid probe setting reached the controller or left it busy.");
        }));

        await Run("Probe refuses an already-triggered probe input without motion", async () => await WithProbeController(async (c, t) =>
        {
            t.Commands.Clear();
            var refused = await Expect<InvalidOperationException>(() => c.ProbeZAsync(Plate10));
            Check(refused.Message == "The probe input is already triggered. Check the clip and plate before probing.", $"Unexpected message: {refused.Message}");
            Check(!t.Commands.Any(IsProbe) && !t.Commands.Any(IsMotion) && !t.Commands.Any(IsAnyDatumWrite), "A triggered probe input still commanded motion or wrote an offset.");
            Check(t.Commands.Contains("M5") && c.Snapshot.Connected && c.Snapshot.IsIdle, "The refusal changed the connection or state.");
            Check(c.Snapshot.Message.StartsWith("Probe Z incomplete: The probe input is already triggered.", StringComparison.Ordinal), $"Unexpected message: {c.Snapshot.Message}");
        }, setup: t => t.ProbeSurfaceZ = -5));

        await Run("Probe refuses temporary G92 or tool-length offsets without motion", async () =>
        {
            foreach (Action<FakeTransport> offset in new Action<FakeTransport>[] { t => t.G92 = new(0, 0, 1), t => t.ToolLength = 2 })
                await WithProbeController(async (c, t) =>
                {
                    t.Commands.Clear();
                    var refused = await Expect<InvalidOperationException>(() => c.ProbeZAsync(Plate10));
                    Check(refused.Message == "Clear temporary G92 and tool-length offsets before probing.", $"Unexpected message: {refused.Message}");
                    Check(!t.Commands.Any(IsProbe) && !t.Commands.Any(IsMotion) && !t.Commands.Any(IsAnyDatumWrite), "An ambiguous origin still commanded a probe or offset write.");
                    Check(c.Snapshot.Connected && c.Snapshot.IsIdle, "The refusal closed the connection.");
                }, setup: offset);
        });

        await Run("Homed travel check refuses a probe that would leave configured Z travel", async () => await WithProbeController(async (c, t) =>
        {
            t.Commands.Clear();
            var refused = await Expect<InvalidOperationException>(() => c.ProbeZAsync(Plate10));
            Check(refused.Message.StartsWith("Path exceeds configured Z travel ($132 = 110 mm).", StringComparison.Ordinal), $"Unexpected message: {refused.Message}");
            Check(!t.Commands.Any(IsProbe) && !t.Commands.Any(IsMotion), "An out-of-travel probe was commanded.");
            // The same probe fits when it stays inside the envelope.
            t.Commands.Clear();
            await Expect<InvalidOperationException>(() => c.ProbeZAsync(Plate10 with { MaxTravel = 10.001 }));
            Check(!t.Commands.Any(IsProbe), "A probe ending 0.001 mm below travel was commanded.");
            t.ProbeSurfaceZ = -105;
            var result = await c.ProbeZAsync(Plate10 with { MaxTravel = 10 });
            Check(result.NewG54Z == -115 && t.Commands.Count(IsProbe) == 1, $"A probe inside travel was refused or miscomputed: {result}.");
        }, setup: t => { t.Machine = new(-100, -80, -100); t.G54 = new(-150, -120, -120); t.ProbeSurfaceZ = null; }));

        await Run("Probing is refused while a jog runs and while another probe is busy; Software Stop aborts a probe", async () => await WithProbeController(async (c, t) =>
        {
            await c.JogAsync('X', 10, 500);
            t.Commands.Clear();
            await MustFail(() => c.ProbeZAsync(Plate10));
            Check(!t.Commands.Any(IsProbe) && !t.Commands.Contains("M5"), "A probe started while the controller was jogging.");
            t.AdvanceJog(1);
            t.SendStatus();
            await WaitUntil(() => c.Snapshot.CanMutate, TimeSpan.FromSeconds(2));

            t.HoldProbe = true;
            t.Commands.Clear();
            var probing = c.ProbeZAsync(Plate10);
            await WaitUntil(() => t.Commands.Any(IsProbe), TimeSpan.FromSeconds(5));
            await WaitUntil(() => c.Snapshot.State == "Run", TimeSpan.FromSeconds(2));
            Check(!probing.IsCompleted && c.Snapshot.Busy && !c.Snapshot.CanMutate, "The probe completed before the controller acknowledged the cycle.");
            await MustFail(() => c.ProbeZAsync(Plate10));
            await MustFail(() => c.SetWorkDatumAsync());
            await c.StopAsync();
            await MustFail(() => probing);
            t.CompleteProbe();
            Check(t.Realtime.Contains((byte)0x18) && !c.Snapshot.Connected, "Software stop did not reset and disconnect.");
            Check(t.Commands.Count(IsProbe) == 1 && !t.Commands.Any(IsAnyDatumWrite) && !t.Commands.Any(IsMotion), "A stopped probe was replayed or wrote work zero.");
        }));
    }

    private static async Task RunProbeFailureTests()
    {
        await Run("ALARM:5 with a separately delivered PRB and ok cannot acknowledge the recovery's settings readback", async () => await WithProbeController(async (c, t) =>
        {
            var log = new ConcurrentQueue<string>();
            c.Log += log.Enqueue;
            var datum = t.G54;
            bool? readbackAfterTrailingOk = null;
            t.BeforeCommand = command => { if (command == "$$") readbackAfterTrailingOk ??= t.ProbeReplyComplete; };
            // The trailing ok arrives ~120 ms after the alarm; '$$' replies take 150 ms. Sent
            // straight after the alarm, '$$' would be completed by that ok with no settings.
            t.ProbeReplyInterval = TimeSpan.FromMilliseconds(60);
            t.DelayReplyTo = "$$";
            t.ReplyDelay = TimeSpan.FromMilliseconds(150);
            t.Commands.Clear();
            var failed = await Expect<InvalidOperationException>(() => c.ProbeZAsync(Plate10));
            string alarm = $"ALARM:5 ({GrblCodes.DescribeAlarm(5)})";
            Check(failed.Message == $"The probe cycle ended with {alarm} Work zero was not changed. Check the probe clip and plate, then unlock the alarm.", $"Unexpected message: {failed.Message}");
            Check(failed.InnerException is GrblCommandException { Response: "ALARM:5" }, "The raw controller alarm was not preserved.");
            Check(readbackAfterTrailingOk == true, "Recovery sent '$$' before the alarmed probe block's trailing ok arrived.");
            Check(c.Snapshot.Connected && c.Snapshot.State.StartsWith("Alarm", StringComparison.Ordinal) && !c.Snapshot.CanMutate, "The probe alarm did not leave a synchronized Alarm state.");
            Check(c.Snapshot.Message.StartsWith($"Probe Z incomplete: The probe cycle ended with {alarm}", StringComparison.Ordinal) &&
                c.Snapshot.Message.EndsWith("Actual controller state refreshed; no rollback was attempted.", StringComparison.Ordinal), $"Unexpected message: {c.Snapshot.Message}");
            Check(c.Snapshot.Settings.Count == t.Settings.Count && t.Settings.All(p => c.Snapshot.Settings.TryGetValue(p.Key, out var v) && v == p.Value),
                "The recovery readback did not receive every setting.");
            Check(!log.Any(line => line.StartsWith("Controller refresh failed", StringComparison.Ordinal)), "The recovery readback failed.");
            Check(log.Contains("< [PRB:-100.000000,-80.000000,-35.000000:0]") && log.Contains($"< {alarm}"), "The probe failure report was not logged.");
            Check(t.G54 == datum && !t.Commands.Any(IsAnyDatumWrite) && t.Commands.Count(IsProbe) == 1 && !t.Commands.Any(IsMotion), "A failed probe wrote an offset, retracted or was replayed.");
            Position(c.Snapshot.MachinePosition, -100, -80, -35);

            t.BeforeCommand = command => { if (command == "$X") t.State = "Idle"; };
            await c.UnlockAlarmAsync();
            await c.SendConsoleAsync("$G");
            Check(c.Snapshot.IsIdle && c.Snapshot.Connected, "Commands after the probe alarm were not synchronized.");
            Position(c.Snapshot.G54Offset, -150, -120, -30);
        }, setup: t => t.ProbeSurfaceZ = null));

        await Run("ALARM:4 from an unreported probe input stops without motion and stays synchronized", async () => await WithProbeController(async (c, t) =>
        {
            t.Commands.Clear();
            var failed = await Expect<InvalidOperationException>(() => c.ProbeZAsync(Plate10));
            Check(failed.Message.Contains($"ALARM:4 ({GrblCodes.DescribeAlarm(4)})", StringComparison.Ordinal), $"Unexpected message: {failed.Message}");
            Check(c.Snapshot.Connected && c.Snapshot.State.StartsWith("Alarm", StringComparison.Ordinal), "ALARM:4 did not leave a connected Alarm state.");
            Check(c.Snapshot.Settings.Count == t.Settings.Count && !t.Commands.Any(IsAnyDatumWrite) && !t.Commands.Any(IsMotion), "ALARM:4 lost synchronization or changed offsets.");
            Position(c.Snapshot.MachinePosition, -100, -80, -10);
        }, setup: t => { t.ProbeSurfaceZ = -5; t.ReportProbePin = false; }));

        await Run("A probe alarm whose trailing ok never arrives in time closes the connection", async () => await WithProbeController(async (c, t) =>
        {
            t.ProbeReplyInterval = TimeSpan.FromSeconds(2);
            t.Commands.Clear();
            await Expect<TimeoutException>(() => c.ProbeZAsync(Plate10));
            await WaitUntil(() => !c.Snapshot.Connected && !t.IsOpen && !c.Snapshot.Busy, TimeSpan.FromSeconds(2));
            Check(c.Snapshot.Message.StartsWith("The controller did not finish 'G38.2 Z-5 F50' after its alarm.", StringComparison.Ordinal), $"Unexpected message: {c.Snapshot.Message}");
            var commands = t.Commands.ToArray();
            Check(commands.Last() == "G38.2 Z-5 F50", $"A command was sent while the probe's acknowledgement was outstanding: {string.Join(", ", commands)}");
        }, setup: t => t.ProbeSurfaceZ = null));

        await Run("A probe without its own contact report or with a mismatched G54 readback keeps work zero and does not retract", async () =>
        {
            await WithProbeController(async (c, t) =>
            {
                var log = new ConcurrentQueue<string>();
                c.Log += log.Enqueue;
                await c.ProbeZAsync(Plate10);
                t.OmitProbeReport = true;
                t.Commands.Clear();
                var failed = await Expect<InvalidOperationException>(() => c.ProbeZAsync(Plate10));
                Check(failed.Message == "Probe did not report a contact position; work zero was not changed.", $"Unexpected message: {failed.Message}");
                // The '$#' read before this probe still listed the earlier successful PRB.
                var lines = log.ToArray();
                int secondProbe = Array.LastIndexOf(lines, "> G38.2 Z-10 F50");
                Check(secondProbe > 0 && lines.Take(secondProbe).Reverse().TakeWhile(l => l != "> G21 G90 G54 G0 Z15").Contains("< [PRB:-100.000000,-80.000000,-25.500000:1]"),
                    "The stale contact report was not present before the second probe.");
                Check(!t.Commands.Any(IsAnyDatumWrite) && !t.Commands.Any(IsMotion) && t.G54.Z == -35.5, "A probe without its contact report changed work zero or retracted.");
            });
            await WithProbeController(async (c, t) =>
            {
                t.Commands.Clear();
                var failed = await Expect<InvalidOperationException>(() => c.ProbeZAsync(Plate10));
                Check(failed.Message == "The G54 readback after probing is not Z -35.5 mm with X/Y unchanged. Check the work offsets; the bit was not retracted from the plate.",
                    $"Unexpected message: {failed.Message}");
                Check(t.Commands.Count(IsAnyDatumWrite) == 1 && !t.Commands.Any(IsMotion), "A probe with a mismatched readback retracted.");
                Position(t.Machine, -100, -80, -25.52);
            }, setup: t => t.IgnoreClearG54 = true);
        });
    }

    private static async Task RunSimulatorProbeTests()
    {
        await Run("Simulator probe reports the trigger point, sets G54 Z and retracts out of contact", async () =>
        {
            await using var t = new SimulatedGrblTransport { MotionDuration = TimeSpan.FromMilliseconds(60) };
            await using var c = new GrblController(t, TimeSpan.FromMilliseconds(500), TimeSpan.Zero);
            var log = new ConcurrentQueue<string>();
            var pins = new ConcurrentQueue<string?>();
            c.Log += log.Enqueue;
            await c.ConnectAsync();
            c.StateChanged += () => pins.Enqueue(c.Snapshot.InputPins);
            Check(c.Snapshot.InputPins == "", "The simulator plate touched the bit before probing.");
            var result = await c.ProbeZAsync(new ZProbeSettings(10, 30, 100, 5));
            Position(result.ContactMachine, -200, -100, -40);
            Check(result.NewG54Z == -50, $"Unexpected G54 Z {result.NewG54Z}.");
            Position(c.Snapshot.G54Offset, -210, -120, -50);
            Position(c.Snapshot.MachinePosition, -200, -100, -35);
            Position(c.Snapshot.WorkPosition, 10, 20, 15);
            Check(log.Contains("> G38.2 Z-25 F100") && log.Contains("< [PRB:-200.000,-100.000,-40.000:1]"), "The simulator probe exchange was not logged as expected.");
            Check(pins.Contains("P") && c.Snapshot.InputPins == "", "Pn:P was not reported in contact or not released by the retract.");
            Check(c.Snapshot.IsIdle && c.Snapshot.Message.StartsWith("Z probed: work Z zero set from the 10 mm plate; retracted 5 mm.", StringComparison.Ordinal), $"Unexpected message: {c.Snapshot.Message}");

            // Already resting on the plate: the controller refuses before GRBL's ALARM:4.
            // Work Z 10 is the plate surface; 9.99 rests the bit on it.
            await c.SendConsoleAsync("G0 Z9.99");
            await WaitUntil(() => c.Snapshot.IsIdle && c.Snapshot.InputPins == "P", TimeSpan.FromSeconds(3));
            var refused = await Expect<InvalidOperationException>(() => c.ProbeZAsync(new ZProbeSettings(10, 30, 100, 5)));
            Check(refused.Message.StartsWith("The probe input is already triggered.", StringComparison.Ordinal) && c.Snapshot.IsIdle, $"Unexpected refusal: {refused.Message}");
        });

        await Run("Simulator probe without contact raises ALARM:5, keeps work zero and recovers after unlock", async () =>
        {
            await using var t = new SimulatedGrblTransport { MotionDuration = TimeSpan.FromMilliseconds(60), ProbeSurfaceMachineZ = null };
            await using var c = new GrblController(t, TimeSpan.FromMilliseconds(500), TimeSpan.Zero);
            await c.ConnectAsync();
            var failed = await Expect<InvalidOperationException>(() => c.ProbeZAsync(new ZProbeSettings(10, 20, 100, 5)));
            Check(failed.Message.Contains($"ALARM:5 ({GrblCodes.DescribeAlarm(5)})", StringComparison.Ordinal), $"Unexpected message: {failed.Message}");
            Check(c.Snapshot.Connected && c.Snapshot.State.StartsWith("Alarm", StringComparison.Ordinal), "ALARM:5 did not leave the simulator in Alarm.");
            Check(c.Snapshot.Settings.Count >= 20 && c.Snapshot.Message.EndsWith("Actual controller state refreshed; no rollback was attempted.", StringComparison.Ordinal),
                $"The recovery did not read the settings: {c.Snapshot.Message}");
            Position(c.Snapshot.G54Offset, -210, -120, -20);
            Position(c.Snapshot.MachinePosition, -200, -100, -35);
            await c.UnlockAlarmAsync();
            await c.SendConsoleAsync("$$");
            Check(c.Snapshot.IsIdle && c.Snapshot.CanMutate, "The simulator did not recover after unlocking the probe alarm.");
        });

        await Run("Simulator G38.2 follows GRBL probe replies, modal state, units and pin reporting", async () =>
        {
            await using var sim = new SimulatorWire(TimeSpan.FromMilliseconds(150));
            foreach (var form in new[] { "G38.2X1F100", "G38.2Z-30", "G38.3Z-30F100", "G38.4Z-30F100", "G38.2Z-30F100X1", "G21G38.2Z-30F100" })
                Check((await sim.Send(form)).SequenceEqual(["error:20"]), $"Unsupported probe form '{form}' was accepted.");
            await sim.Send("G91");
            Check((await sim.Send("G38.2Z-5F100")).SequenceEqual(["error:20"]), "An incremental probe was accepted.");
            await sim.Send("G90");
            Check((await sim.Send("G38.2Z5F100")).SequenceEqual(["error:33"]), "A zero-length probe was accepted.");
            Check((await sim.Send("G38.2Z-30F0")).SequenceEqual(["error:22"]), "A zero probe feed was accepted.");

            await sim.Realtime(0x92, 0x92, 0x92, 0x92, 0x92);
            int mark = sim.Mark();
            Check((await sim.Send("G38.2Z-30F100")).Length == 0, "The probe was acknowledged before its cycle ended.");
            Check(await sim.Field("FS") == "100,0" && (await sim.Status()).StartsWith("<Run|", StringComparison.Ordinal), "The probe feed was overridden or the cycle was not running.");
            Check((await sim.RepliesSince(mark, "ok")).SequenceEqual(["[PRB:-200.000,-100.000,-40.000:1]", "ok"]), "A contact did not report the trigger point before ok.");
            Check(await sim.Field("MPos") == "-200.000,-100.000,-40.020" && await sim.Field("Pn") == "P", "The simulator did not stop just past the plate with the probe input active.");
            Check((await sim.Send("$G"))[0].StartsWith("[GC:G38.2 G54 G21 G90", StringComparison.Ordinal), "$G did not report the probe motion mode.");
            Check((await sim.Send("$#")).Contains("[PRB:-200.000,-100.000,-40.000:1]"), "$# did not report the last probe.");
            Check((await sim.Send("Z-10")).SequenceEqual(["error:20"]), "A modal probe block was accepted.");

            Check((await sim.Send("G38.2Z-30F100")).SequenceEqual(["ALARM:4", "ok"]) && (await sim.Status()).StartsWith("<Alarm|", StringComparison.Ordinal),
                "A probe started in contact did not raise ALARM:4 followed by ok.");
            Check((await sim.Send("G0Z0")).SequenceEqual(["error:9"]), "Motion was accepted during the probe alarm.");
            Check((await sim.Send("$X")).Contains("ok"), "The probe alarm could not be unlocked.");
            await sim.Send("G0Z0");
            await sim.WaitIdle();
            Check(await sim.Field("Pn") is null, "The probe input stayed active after leaving the plate.");

            await sim.Send("$13=1");
            await sim.Send("G20");
            mark = sim.Mark();
            await sim.Send("G38.2Z-1F4");
            Check((await sim.RepliesSince(mark, "ok")).SequenceEqual(["[PRB:-7.8740,-3.9370,-1.5748:1]", "ok"]), "The inch probe did not report in inches.");
            await sim.Send("G21");
            await sim.Send("$13=0");
            await sim.Send("G0Z0");
            await sim.WaitIdle();

            sim.Transport.ProbeSurfaceMachineZ = null;
            mark = sim.Mark();
            await sim.Send("G38.2Z-10F100");
            Check((await sim.RepliesSince(mark, "ok")).SequenceEqual(["ALARM:5", "[PRB:-200.000,-100.000,-30.000:0]", "ok"]), "No contact did not raise ALARM:5, then PRB:0, then ok.");
            Check((await sim.Status()).StartsWith("<Alarm|MPos:-200.000,-100.000,-30.000|", StringComparison.Ordinal) && await sim.Field("Pn") is null,
                "A failed probe did not stop at its target in Alarm.");
        });
    }
}
