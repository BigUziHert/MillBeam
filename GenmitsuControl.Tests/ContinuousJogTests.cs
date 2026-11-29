using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using GenmitsuControl.Core;

namespace GenmitsuControl.Tests;

/// <summary>Hold-to-jog streaming against the wire-level fake and the simulator.</summary>
internal static partial class Program
{
    // At 600 mm/min: v = 10 mm/s, 2 mm segments and a lead of max(5, 2.5 + 1.2·10²/(2·300) + 2) = 5 mm.
    private const double Lead600 = 5;

    private static async Task RunContinuousJogTests()
    {
        await RunContinuousJogStreamTests();
        await RunContinuousJogEnvelopeTests();
        await RunContinuousJogStopTests();
        await RunSimulatorContinuousJogTests();
    }

    // Homed machine space well inside the default fake's travel: X -100 (of -600..0), Y -80, Z -10.
    private static Task WithJogController(Func<GrblController, FakeTransport, Task> test, Action<FakeTransport>? setup = null, TimeSpan? commandTimeout = null) =>
        WithController(test, t =>
        {
            t.Machine = new(-100, -80, -10);
            setup?.Invoke(t);
        }, commandTimeout);

    private static bool IsJog(string command) => command.StartsWith("$J=", StringComparison.Ordinal);
    private static string[] Jogs(FakeTransport t) => t.Commands.Where(IsJog).ToArray();

    private static double JogWord(string command, char axis)
    {
        var word = command.Split(' ').FirstOrDefault(part => part.Length > 1 && part[0] == axis);
        return word is null ? 0 : double.Parse(word[1..], CultureInfo.InvariantCulture);
    }

    /// <summary>The UI side of a held key: confirms the hold every 50 ms until disposed.</summary>
    private sealed class JogHold : IAsyncDisposable
    {
        private readonly CancellationTokenSource _released = new();
        private readonly Task _heartbeat;

        public JogHold(GrblController controller) => _heartbeat = Task.Run(async () =>
        {
            while (!_released.IsCancellationRequested)
            {
                controller.KeepContinuousJogAlive();
                try { await Task.Delay(50, _released.Token); }
                catch (OperationCanceledException) { }
            }
        });

        public async ValueTask DisposeAsync()
        {
            _released.Cancel();
            await _heartbeat;
            _released.Dispose();
        }
    }

    private static async Task RunContinuousJogStreamTests()
    {
        await Run("Continuous jog streams G91 G21 segments at the feed and never queues more than the lead", async () => await WithJogController(async (c, t) =>
        {
            var start = t.Machine;
            var sent = new List<(string Command, double Queued)>();
            double commanded = 0;
            t.BeforeCommand = command =>
            {
                if (!IsJog(command)) return;
                commanded += JogWord(command, 'X');
                sent.Add((command, commanded - (t.Machine.X - start.X)));
            };
            t.Commands.Clear();
            Task jog;
            int atStop;
            await using (new JogHold(c))
            {
                jog = c.ContinuousJogAsync(1, 0, 0, 600);
                await WaitUntil(() => Jogs(t).Length == 2, TimeSpan.FromSeconds(2));
                Check(c.Snapshot.IsContinuousJogging && c.Snapshot.Busy && !c.Snapshot.CanMutate && !c.Snapshot.CanPauseJog && !c.Snapshot.CanResumeJog,
                    "A continuous jog did not hold the operation gate.");
                Check(c.Snapshot.Message == "Continuous jog: release to stop.", $"Unexpected message: {c.Snapshot.Message}");
                await Task.Delay(500);
                Check(Jogs(t).Length == 2, "More than the lead was queued while the machine did not move.");
                // Run at the commanded 10 mm/s for 1.5 s.
                for (int i = 0; i < 30; i++)
                {
                    t.AdvanceJogBy(0.5);
                    await Task.Delay(50);
                }
                Check(Jogs(t).Length >= 8, $"The planner was not kept fed: only {Jogs(t).Length} segments for 15 mm of travel.");
                var stop = c.StopContinuousJogAsync();
                atStop = Jogs(t).Length;
                await stop;
                await jog.WaitAsync(TimeSpan.FromSeconds(3));
            }
            Check(Jogs(t).Length == atStop, "A segment was sent after the stop flag was set.");
            Check(sent.All(s => s.Command == "$J=G91 G21 X2 F600"), $"Unexpected segment: {sent.FirstOrDefault(s => s.Command != "$J=G91 G21 X2 F600").Command}");
            Check(sent.All(s => s.Queued <= Lead600 + 1e-9), $"A segment queued {sent.Max(s => s.Queued):0.###} mm, more than the {Lead600} mm lead.");
            Check(t.Realtime.Contains((byte)0x85) && t.State == "Idle" && t.JogTarget is null, "Release did not cancel the jog with 0x85.");
            Check(!t.Commands.Any(x => !IsJog(x) && IsMotion(x)), "The continuous jog sent a non-jog motion command.");
            Check(c.Snapshot.Message == "Continuous jog stopped. Controller is Idle.", $"Unexpected message: {c.Snapshot.Message}");
            Check(!c.Snapshot.IsContinuousJogging && !c.Snapshot.Busy && c.Snapshot.CanMutate, "The released jog did not free the controller.");
            Check(c.Snapshot.MachinePosition!.Y == start.Y && c.Snapshot.MachinePosition.Z == start.Z, "An X jog moved another axis.");
        }));

        await Run("Every status slot during a held continuous jog refills the stream, so the planner never runs dry", async () => await WithJogController(async (c, t) =>
        {
            // Time is counted in status slots, not wall-clock time: each '?' first moves the fake
            // machine 2.6 mm, more than one 200 ms slot at 10 mm/s. After a refill the stream
            // leaves more than lead − segment = 3 mm queued, so a refill after every report never
            // runs dry; a slot answered for another requester (the background poll) means two
            // advances before the next refill, which empties the queue and stops the jog.
            bool holding = true;
            int slots = 0, starved = 0;
            t.BeforeRealtime = value =>
            {
                if (value != '?' || !Volatile.Read(ref holding) || t.JogTarget is null) return;
                Interlocked.Increment(ref slots);
                t.AdvanceJogBy(2.6);
                if (t.State == "Idle") Interlocked.Increment(ref starved);
            };
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(1, 0, 0, 600);
                await WaitUntil(() => Volatile.Read(ref slots) >= 12, TimeSpan.FromSeconds(8));
                Check(!c.Snapshot.State.Contains("stale", StringComparison.Ordinal), $"The held jog's own status requests did not keep the status fresh: {c.Snapshot.State}.");
                Volatile.Write(ref holding, false);
                await c.StopContinuousJogAsync();
                await jog.WaitAsync(TimeSpan.FromSeconds(3));
            }
            Check(starved == 0, $"GRBL ran out of queued jog {starved} times in {slots} status slots: a status slot passed without a refill.");
            Check(c.Snapshot.Message == "Continuous jog stopped. Controller is Idle." && c.Snapshot.CanMutate, $"Unexpected message: {c.Snapshot.Message}");
            // The background poll stands aside only while the jog runs.
            int queries = t.Realtime.Count(b => b == '?');
            await WaitUntil(() => t.Realtime.Count(b => b == '?') > queries, TimeSpan.FromSeconds(2));
        }));

        await Run("Diagonal continuous jog follows the unit vector; only moving axes set the acceleration", async () =>
        {
            await WithJogController(async (c, t) =>
            {
                t.Commands.Clear();
                await using (new JogHold(c))
                {
                    var jog = c.ContinuousJogAsync(1, -1, 0, 600);
                    await WaitUntil(() => Jogs(t).Length == 2, TimeSpan.FromSeconds(2));
                    t.AdvanceJogBy(2);
                    await WaitUntil(() => Jogs(t).Length == 3, TimeSpan.FromSeconds(2));
                    await Task.Delay(300);
                    // 2 mm along (1, -1)/√2 per segment; the slow Z acceleration does not apply to XY.
                    Check(Jogs(t).Length == 3, $"The XY lead used another axis's acceleration: {Jogs(t).Length} segments.");
                    await c.StopContinuousJogAsync();
                    await jog.WaitAsync(TimeSpan.FromSeconds(3));
                }
                Check(Jogs(t).All(x => x == "$J=G91 G21 X1.4142 Y-1.4142 F600"), $"Unexpected diagonal segment: {string.Join(", ", Jogs(t))}");
                var moved = Subtract(c.Snapshot.MachinePosition!, new AxisPosition(-100, -80, -10));
                Check(Math.Abs(moved.X + moved.Y) < 0.001 && moved.X > 1 && moved.Z == 0, $"The diagonal left its line: {moved}.");
            }, setup: t => t.Settings[122] = 10);

            // Three axes at once: 1.1547 mm each, and the 10 mm/s² Z acceleration lengthens the lead
            // to max(5, 2.5 + 1.2·10²/(2·10) + 2) = 10.5 mm, i.e. five 2 mm segments.
            await WithJogController(async (c, t) =>
            {
                t.Commands.Clear();
                await using (new JogHold(c))
                {
                    var jog = c.ContinuousJogAsync(1, 1, 1, 600);
                    await WaitUntil(() => Jogs(t).Length == 5, TimeSpan.FromSeconds(2));
                    await Task.Delay(400);
                    Check(Jogs(t).Length == 5, $"Expected a five-segment lead, got {Jogs(t).Length}.");
                    await c.StopContinuousJogAsync();
                    await jog.WaitAsync(TimeSpan.FromSeconds(3));
                }
                Check(Jogs(t).All(x => x == "$J=G91 G21 X1.1547 Y1.1547 Z1.1547 F600"), $"Unexpected 3D segment: {string.Join(", ", Jogs(t))}");
            }, setup: t => t.Settings[122] = 10);
        });

        await Run("Continuous jog sizes segments from the axis maximum rate when the feed exceeds it", async () => await WithJogController(async (c, t) =>
        {
            // GRBL limits the jog to $110 = 4,000 mm/min: 13.3333 mm segments, a 38.9 mm lead.
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(-1, 0, 0, 100000);
                await WaitUntil(() => Jogs(t).Length == 2, TimeSpan.FromSeconds(2));
                await Task.Delay(400);
                await c.StopContinuousJogAsync();
                await jog.WaitAsync(TimeSpan.FromSeconds(3));
            }
            Sequence(Jogs(t), "$J=G91 G21 X-13.3333 F100000", "$J=G91 G21 X-13.3333 F100000");
        }));

        await Run("Continuous jog with inch reports commands millimetres without changing parser units", async () => await WithJogController(async (c, t) =>
        {
            var start = t.Machine;
            double worst = 0, commanded = 0;
            t.BeforeCommand = command =>
            {
                if (!IsJog(command)) return;
                commanded += JogWord(command, 'Z');
                worst = Math.Max(worst, -commanded - (start.Z - t.Machine.Z));
            };
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(0, 0, -1, 600);
                for (int i = 0; i < 16; i++)
                {
                    await Task.Delay(50);
                    t.AdvanceJogBy(0.5);
                }
                await c.StopContinuousJogAsync();
                await jog.WaitAsync(TimeSpan.FromSeconds(3));
            }
            Check(Jogs(t).Length >= 3 && Jogs(t).All(x => x == "$J=G91 G21 Z-2 F600"), $"Unexpected inch-report segments: {string.Join(", ", Jogs(t))}");
            Check(worst <= Lead600 + 1e-9, $"Queued {worst:0.###} mm with inch reports.");
            Check(t.ParserInches && c.Snapshot.ReportInches && t.Settings[13] == 1, "The continuous jog changed modal or report units.");
            Position(c.Snapshot.MachinePosition, start.X, start.Y, t.Machine.Z);
            Check(c.Snapshot.Message == "Continuous jog stopped. Controller is Idle.", $"Unexpected message: {c.Snapshot.Message}");
        }, setup: t => { t.Settings[13] = 1; t.ParserInches = true; }));

        await Run("Continuous jog validates directions and feed before any command", async () => await WithJogController(async (c, t) =>
        {
            t.Commands.Clear();
            var realtime = t.Realtime.Count;
            foreach (var (x, y, z) in new[] { (2, 0, 0), (0, -2, 0), (0, 0, 3), (int.MinValue, 1, 0) })
                await Expect<ArgumentOutOfRangeException>(() => c.ContinuousJogAsync(x, y, z, 600));
            await Expect<ArgumentException>(() => c.ContinuousJogAsync(0, 0, 0, 600));
            foreach (var feed in new[] { 0, 0.999, -600, 100000.001, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
                await Expect<ArgumentOutOfRangeException>(() => c.ContinuousJogAsync(1, 0, 0, feed));
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Expect<OperationCanceledException>(() => c.ContinuousJogAsync(1, 0, 0, 600, cancelled.Token));
            }
            Check(t.Commands.IsEmpty && t.Realtime.Skip(realtime).All(b => b == '?'), "An invalid continuous jog reached the controller.");
            Check(!c.Snapshot.Busy && c.Snapshot.CanMutate && !c.Snapshot.IsContinuousJogging, "An invalid continuous jog left the controller busy.");

            t.State = "Run";
            t.SendStatus();
            var refused = await Expect<InvalidOperationException>(() => c.ContinuousJogAsync(1, 0, 0, 600));
            Check(refused.Message == "This action requires Idle; controller is Run." && !t.Commands.Any(IsJog), $"A non-Idle controller was jogged: {refused.Message}");
        }));
    }

    private static async Task RunContinuousJogEnvelopeTests()
    {
        // Run one jog to its travel limit; returns the segments sent.
        static async Task<string[]> RunToLimit(GrblController c, FakeTransport t, int x, int y, int z, int segments)
        {
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(x, y, z, 600);
                await WaitUntil(() => Jogs(t).Length == segments, TimeSpan.FromSeconds(2));
                await Task.Delay(300);
                Check(Jogs(t).Length == segments, $"Segments continued past the travel limit: {string.Join(", ", Jogs(t))}");
                Check(!jog.IsCompleted, "The jog finished before the controller reached the limit.");
                t.AdvanceJog(1);
                await jog.WaitAsync(TimeSpan.FromSeconds(3));
            }
            Check(c.Snapshot.Message == "Continuous jog reached the travel limit.", $"Unexpected message: {c.Snapshot.Message}");
            Check(c.Snapshot.IsIdle && c.Snapshot.CanMutate && !c.Snapshot.IsContinuousJogging, "The limit stop did not end Idle.");
            return Jogs(t);
        }

        await Run("Homed envelope clamps the commanded total 0.5 mm inside travel and reports the limit", async () =>
        {
            // Standard GRBL homing: X in [-600, 0], Y in [-500, 0], Z in [-110, 0].
            await WithJogController(async (c, t) =>
            {
                Sequence(await RunToLimit(c, t, 1, 0, 0, 2), "$J=G91 G21 X2 F600", "$J=G91 G21 X0.7 F600");
                Position(t.Machine, -0.5, -80, -10);
                Position(c.Snapshot.MachinePosition, -0.5, -80, -10);
                // At the boundary nothing more is allowed in that direction, and nothing is sent.
                t.Commands.Clear();
                int cancels = t.Realtime.Count(b => b == 0x85);
                var refused = await Expect<InvalidOperationException>(() => c.ContinuousJogAsync(1, 0, 0, 600));
                Check(refused.Message == "Already at the configured travel limit in this direction." && !t.Commands.Any(IsJog) &&
                    t.Realtime.Count(b => b == 0x85) == cancels, $"The boundary was not refused before motion: {refused.Message}");
                Check(c.Snapshot.Message.StartsWith("Continuous jog incomplete: Already at the configured travel limit in this direction.", StringComparison.Ordinal),
                    $"Unexpected message: {c.Snapshot.Message}");
            }, setup: t => t.Machine = new(-3.2, -80, -10));

            await WithJogController(async (c, t) =>
            {
                Sequence(await RunToLimit(c, t, 0, 0, -1, 1), "$J=G91 G21 Z-1.2 F600");
                Position(t.Machine, -100, -80, -109.5);
            }, setup: t => t.Machine = new(-100, -80, -108.3));

            // A diagonal stops when its nearest axis reaches the margin: Y has 0.7 mm left.
            await WithJogController(async (c, t) =>
            {
                Sequence(await RunToLimit(c, t, 1, -1, 0, 1), "$J=G91 G21 X0.7 Y-0.7 F600");
                Position(t.Machine, -0.8, -499.5, -10);
            }, setup: t => t.Machine = new(-1.5, -498.8, -10));
        });

        await Run("Forced-origin homing keeps a positive-space axis 0.5 mm inside [0, travel]", async () => await WithJogController(async (c, t) =>
        {
            // [OPT:…Z…] with $23 bit 0: X homes to 0 and travels positive; Y and Z stay negative.
            Sequence(await RunToLimit(c, t, -1, 0, 0, 1), "$J=G91 G21 X-1.2 F600");
            Position(t.Machine, 0.5, -80, -10);
        }, setup: t =>
        {
            t.BuildOptions = "[OPT:VZ,15,128]";
            t.Settings[23] = 1;
            t.Machine = new(1.7, -80, -10);
        }));

        await Run("Without homing a continuous jog is capped at each axis's travel span from its start", async () => await WithJogController(async (c, t) =>
        {
            Sequence(await RunToLimit(c, t, 1, 0, 0, 2), "$J=G91 G21 X2 F600", "$J=G91 G21 X1 F600");
            Position(t.Machine, 53, 60, 10);
        }, setup: t =>
        {
            // A power-on origin with an arbitrary positive position; only the 3 mm span is known.
            t.Settings[20] = t.Settings[22] = 0;
            t.Settings[130] = 3;
            t.Machine = new(50, 60, 10);
        }));
    }

    private static async Task RunContinuousJogStopTests()
    {
        await Run("Stop before the first segment sends no motion; Stop and heartbeat are no-ops when idle", async () => await WithJogController(async (c, t) =>
        {
            int realtime = t.Realtime.Count;
            await c.StopContinuousJogAsync();
            c.KeepContinuousJogAlive();
            Check(t.Realtime.Count == realtime && c.Snapshot.CanMutate, "Stop without a continuous jog wrote to the controller.");

            t.Commands.Clear();
            t.SuppressStatus = true;
            int queries = t.Realtime.Count(b => b == '?');
            var jog = c.ContinuousJogAsync(0, 1, 0, 600);
            Check(c.Snapshot.IsContinuousJogging, "The hold state was not created when the operation started.");
            await WaitUntil(() => t.Realtime.Count(b => b == '?') > queries, TimeSpan.FromSeconds(1));
            await c.StopContinuousJogAsync();
            await c.StopContinuousJogAsync();
            t.SuppressStatus = false;
            t.SendStatus();
            await jog.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!t.Commands.Any(IsMotion), "A segment was sent after an early release.");
            Check(t.Realtime.Count(b => b == 0x85) == 1, "Repeated Stop calls sent more than one cancel.");
            Check(c.Snapshot.Message == "Continuous jog stopped before any movement was sent.", $"Unexpected message: {c.Snapshot.Message}");
            Check(!c.Snapshot.IsContinuousJogging && c.Snapshot.CanMutate, "The early release left the controller busy.");
        }));

        await Run("A missed heartbeat stops the continuous jog", async () => await WithJogController(async (c, t) =>
        {
            int sentAtCancel = -1;
            t.BeforeRealtime = value => { if (value == 0x85 && sentAtCancel < 0) sentAtCancel = Jogs(t).Length; };
            t.Commands.Clear();
            var watch = Stopwatch.StartNew();
            var jog = c.ContinuousJogAsync(-1, 0, 0, 600);
            await WaitUntil(() => Jogs(t).Length == 2, TimeSpan.FromSeconds(2));
            await jog.WaitAsync(TimeSpan.FromSeconds(3));
            Check(watch.Elapsed >= TimeSpan.FromMilliseconds(750), $"The jog stopped after {watch.ElapsedMilliseconds} ms, before the heartbeat expired.");
            Check(c.Snapshot.Message == "Continuous jog stopped: the application stopped confirming the held key/button.", $"Unexpected message: {c.Snapshot.Message}");
            Check(sentAtCancel == 2 && Jogs(t).Length == 2 && t.State == "Idle", "The heartbeat stop did not cancel the jog or sent further segments.");
            Check(c.Snapshot.CanMutate && !c.Snapshot.IsContinuousJogging, "The heartbeat stop left the controller busy.");
        }));

        await Run("Jog-panel Stop and the caller's token release a continuous jog; other motion is refused meanwhile", async () => await WithJogController(async (c, t) =>
        {
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(0, 0, 1, 600);
                await WaitUntil(() => Jogs(t).Length == 2, TimeSpan.FromSeconds(2));
                await MustFail(() => c.JogAsync('X', 1, 500));
                await MustFail(() => c.PauseJogAsync());
                await MustFail(() => c.ProbeZAsync(Plate10));
                Check(Jogs(t).Length == 2 && !t.Commands.Any(x => !IsJog(x) && IsMotion(x)), "Another movement was queued during a continuous jog.");
                await c.CancelJogAsync();
                Check(c.Snapshot.Message is "Stopping continuous jog…" or "Continuous jog stopped. Controller is Idle.", $"Unexpected message: {c.Snapshot.Message}");
                await jog.WaitAsync(TimeSpan.FromSeconds(3));
                Check(Jogs(t).Length == 2 && t.State == "Idle", "Jog-panel Stop did not end the stream.");
                Check(c.Snapshot.Message == "Continuous jog stopped. Controller is Idle.", $"Unexpected message: {c.Snapshot.Message}");

                using var release = new CancellationTokenSource();
                t.Commands.Clear();
                int cancels = t.Realtime.Count(b => b == 0x85);
                jog = c.ContinuousJogAsync(0, 0, -1, 600, release.Token);
                await WaitUntil(() => Jogs(t).Length == 2, TimeSpan.FromSeconds(2));
                release.Cancel();
                await jog.WaitAsync(TimeSpan.FromSeconds(3));
                Check(t.Realtime.Count(b => b == 0x85) > cancels && Jogs(t).Length == 2 && t.State == "Idle", "Cancelling the token did not stop the jog with 0x85.");
                Check(c.Snapshot.Message == "Continuous jog stopped. Controller is Idle." && c.Snapshot.Connected, $"Unexpected message: {c.Snapshot.Message}");
            }
            await c.JogAsync('X', -1, 500);
            Check(Jogs(t).Last() == "$J=G91 G21 X-1 F500", "A normal jog was not accepted after the continuous jog.");
        }));

        await Run("A release between a segment's dispatch and its write withholds that segment", async () => await WithJogController(async (c, t) =>
        {
            // The command is logged after the stream's own flag check and before the write lock,
            // so a release from this handler lands exactly in that window.
            Task? release = null;
            int logged = 0;
            c.Log += line => { if (line.StartsWith("> $J=", StringComparison.Ordinal) && ++logged == 2) release = c.StopContinuousJogAsync(); };
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(1, 0, 0, 600);
                await WaitUntil(() => release is not null, TimeSpan.FromSeconds(2));
                await release!;
                await jog.WaitAsync(TimeSpan.FromSeconds(3));
            }
            Check(Jogs(t).Length == 1, $"A segment was written after the stop flag: {string.Join(", ", Jogs(t))}");
            Check(t.State == "Idle" && c.Snapshot.Message == "Continuous jog stopped. Controller is Idle.", $"Unexpected state: {t.State}, {c.Snapshot.Message}");
        }));

        await Run("A segment GRBL parses after the first cancel is cancelled by a second 0x85", async () => await WithJogController(async (c, t) =>
        {
            var statesAtCancel = new ConcurrentQueue<string>();
            t.BeforeRealtime = value =>
            {
                if (value != 0x85) return;
                statesAtCancel.Enqueue(t.State);
                // Status answers resume only with a cancel of the late jog itself.
                if (t.State == "Jog") t.SuppressStatus = false;
            };
            t.DelayReplyTo = "$J=G91 G21 X2 F600";
            t.ReplyDelay = TimeSpan.FromMilliseconds(300);
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(1, 0, 0, 600);
                await WaitUntil(() => Jogs(t).Length == 1, TimeSpan.FromSeconds(2));
                // The segment is still unparsed in GRBL's receive buffer when the cancel arrives.
                await c.StopContinuousJogAsync();
                Check(statesAtCancel.SequenceEqual(["Idle"]), "The first cancel did not arrive before the segment was parsed.");
                // The repeat must follow the late 'ok' itself; a status report never arrives first.
                t.SuppressStatus = true;
                await jog.WaitAsync(TimeSpan.FromSeconds(3));
            }
            Check(Jogs(t).Length == 1, "A segment was sent after release.");
            Check(statesAtCancel.Count >= 2 && statesAtCancel.ElementAt(1) == "Jog", $"The late jog was not cancelled again: [{string.Join(", ", statesAtCancel)}].");
            Check(t.State == "Idle" && t.JogTarget is null, "The late segment kept moving.");
            Check(c.Snapshot.Message == "Continuous jog stopped. Controller is Idle." && c.Snapshot.CanMutate, $"Unexpected message: {c.Snapshot.Message}");
        }, commandTimeout: TimeSpan.FromMilliseconds(1500)));

        await Run("A rejected segment (error:15) stops the stream cleanly and reports the annotated error", async () => await WithJogController(async (c, t) =>
        {
            int segments = 0;
            t.FailureResponse = "error:15";
            t.BeforeCommand = command => { if (IsJog(command) && ++segments == 3) t.FailNextCommand = command; };
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(1, 0, 0, 600);
                await WaitUntil(() => Jogs(t).Length == 2, TimeSpan.FromSeconds(2));
                t.AdvanceJogBy(1.5);
                var rejected = await Expect<GrblCommandException>(() => jog.WaitAsync(TimeSpan.FromSeconds(3)));
                Check(rejected.Response == "error:15" && rejected.Message.Contains("error:15 (Jog target exceeds machine travel. Jog command has been ignored.)", StringComparison.Ordinal),
                    $"Unexpected rejection: {rejected.Message}");
            }
            Check(Jogs(t).Length == 3, "Segments continued after the rejection.");
            Check(t.Realtime.Contains((byte)0x85) && t.State == "Idle" && t.JogTarget is null, "The queued segments were not cancelled after the rejection.");
            Check(c.Snapshot.Message.StartsWith("Continuous jog incomplete: Controller rejected '$J=G91 G21 X2 F600': error:15 (Jog target exceeds machine travel.", StringComparison.Ordinal),
                $"Unexpected message: {c.Snapshot.Message}");
            Check(c.Snapshot.Connected && c.Snapshot.IsIdle && c.Snapshot.CanMutate && !c.Snapshot.IsContinuousJogging, "The rejection left the controller unusable.");
        }));

        await Run("A controller alarm during a continuous jog ends it without further segments", async () => await WithJogController(async (c, t) =>
        {
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(0, -1, 0, 600);
                await WaitUntil(() => Jogs(t).Length == 2, TimeSpan.FromSeconds(2));
                t.State = "Alarm";
                t.Emit("ALARM:1");
                var interrupted = await Expect<InvalidOperationException>(() => jog.WaitAsync(TimeSpan.FromSeconds(3)));
                Check(interrupted.Message == "Continuous jog interrupted; controller state is Alarm.", $"Unexpected failure: {interrupted.Message}");
            }
            Check(Jogs(t).Length == 2 && c.Snapshot.Connected && !c.Snapshot.IsContinuousJogging && !c.Snapshot.Busy, "The alarm did not end the stream cleanly.");
        }));

        await Run("An alarm that fails a pending segment closes the connection when no response follows", async () => await WithJogController(async (c, t) =>
        {
            t.DropNextCommand = "$J=G91 G21 Y-2 F600";
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(0, -1, 0, 600);
                await WaitUntil(() => Jogs(t).Length == 1, TimeSpan.FromSeconds(2));
                t.State = "Alarm";
                t.Emit("ALARM:1");
                await Expect<TimeoutException>(() => jog.WaitAsync(TimeSpan.FromSeconds(3)));
            }
            Check(!c.Snapshot.Connected && Jogs(t).Length == 1, "A hard-limit alarm left the connection without command synchronization.");
            Check(c.Snapshot.Message.Contains("did not finish '$J=G91 G21 Y-2 F600' after its alarm", StringComparison.Ordinal), $"Unexpected message: {c.Snapshot.Message}");
        }));

        foreach (var action in new[] { "Disconnect", "USB fault", "Software Stop" })
            await Run($"{action} during a held continuous jog ends it without further segments", async () => await WithJogController(async (c, t) =>
            {
                t.Commands.Clear();
                Task jog;
                int sent;
                await using (new JogHold(c))
                {
                    jog = c.ContinuousJogAsync(0, -1, 0, 600);
                    await WaitUntil(() => Jogs(t).Length == 2, TimeSpan.FromSeconds(2));
                    if (action == "Disconnect") await c.DisconnectAsync();
                    else if (action == "USB fault") t.Fault("USB removed during a continuous jog");
                    else await c.StopAsync();
                    sent = Jogs(t).Length;
                    await AllowFailure(() => jog.WaitAsync(TimeSpan.FromSeconds(2)));
                }
                await WaitUntil(() => jog.IsCompleted && !c.Snapshot.Busy, TimeSpan.FromSeconds(2));
                Check(!c.Snapshot.Connected && !c.Snapshot.IsContinuousJogging, $"{action} left a continuous jog active.");
                Check(Jogs(t).Length == sent && sent == 2, $"{action} was followed by another segment.");
                if (action == "Software Stop") Check(t.Realtime.Contains((byte)0x18), "Software Stop did not reset the controller.");
                c.KeepContinuousJogAlive();
                await c.StopContinuousJogAsync();
            }));

        await Run("A stop that never reaches Idle resets and closes the connection", async () => await WithJogController(async (c, t) =>
        {
            t.Commands.Clear();
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(1, 0, 0, 600);
                await WaitUntil(() => Jogs(t).Length == 2, TimeSpan.FromSeconds(2));
                t.HoldJogCancel = true;
                await c.StopContinuousJogAsync();
                await Expect<TimeoutException>(() => jog.WaitAsync(TimeSpan.FromSeconds(8)));
            }
            Check(t.Realtime.Count(b => b == 0x85) >= 2 && t.Realtime.Contains((byte)0x18) && !c.Snapshot.Connected, "A jog that kept running was not reset.");
            Check(Jogs(t).Length == 2, "A segment was sent after release.");
            Check(c.Snapshot.Message.StartsWith("Continuous jog did not reach Idle after jog cancel. Reset sent and connection closed;", StringComparison.Ordinal),
                $"Unexpected message: {c.Snapshot.Message}");
        }, commandTimeout: TimeSpan.FromMilliseconds(120)));
    }

    private static async Task RunSimulatorContinuousJogTests()
    {
        await Run("Simulator plans jog lines behind a running jog, and 0x85 flushes them", async () =>
        {
            await using var sim = new SimulatorWire(TimeSpan.FromMilliseconds(300));
            Check((await sim.Send("$J=G91G21X2F600")).SequenceEqual(["ok"]), "The first jog was not accepted.");
            Check((await sim.Send("$J=G91G21X2F600")).SequenceEqual(["ok"]), "A jog line during a jog was rejected instead of planned.");
            Check((await sim.Status()).StartsWith("<Jog|", StringComparison.Ordinal), "The simulator was not jogging.");
            await sim.WaitIdle();
            Check(await sim.Field("MPos") == "-196.000,-100.000,-15.000", "Planned jog segments did not run back to back.");

            sim.Transport.MotionDuration = TimeSpan.FromSeconds(3);
            for (int i = 0; i < 3; i++) Check((await sim.Send("$J=G91G21X2F600")).SequenceEqual(["ok"]), "A streamed jog line was not accepted.");
            await Task.Delay(200);
            await sim.Realtime(0x85);
            var stopped = await sim.Field("MPos");
            Check((await sim.Status()).StartsWith("<Idle|", StringComparison.Ordinal), "Jog cancel did not stop the simulator.");
            await Task.Delay(400);
            Check(await sim.Field("MPos") == stopped && stopped!.StartsWith("-195.", StringComparison.Ordinal), $"Flushed segments still ran after 0x85: {stopped}");

            // A full planner holds the next line unacknowledged; after a cancel GRBL parses it as a new jog.
            for (int i = 0; i < 15; i++) Check((await sim.Send("$J=G91G21Y-1F600")).SequenceEqual(["ok"]), $"Jog line {i + 1} did not fit the planner.");
            Check((await sim.Send("$J=G91G21Y-1F600")).Length == 0, "A jog line was acknowledged although the planner was full.");
            int mark = sim.Mark();
            await sim.Realtime(0x85);
            Check((await sim.RepliesSince(mark, "ok")).SequenceEqual(["ok"]), "The waiting jog line was not parsed after the cancel.");
            Check((await sim.Status()).StartsWith("<Jog|", StringComparison.Ordinal), "The waiting line did not start a new jog.");
            await sim.Realtime(0x85);
            Check((await sim.Status()).StartsWith("<Idle|", StringComparison.Ordinal), "The second cancel did not stop the late jog.");
            Check((await sim.Send("$G")).Contains("ok"), "The simulator's command stream was not intact after the cancels.");
        });

        await Run("Simulator continuous jog runs to the homed Z limit at the maximum rate", async () =>
        {
            await using var t = new SimulatedGrblTransport { MotionDuration = TimeSpan.FromMilliseconds(150) };
            await using var c = new GrblController(t, TimeSpan.FromMilliseconds(500), TimeSpan.Zero);
            await c.ConnectAsync();
            var segments = new ConcurrentQueue<string>();
            c.Log += line => { if (line.StartsWith("> $J=", StringComparison.Ordinal)) segments.Enqueue(line[2..]); };
            await using (new JogHold(c)) await c.ContinuousJogAsync(0, 0, 1, 6000).WaitAsync(TimeSpan.FromSeconds(10));
            Check(c.Snapshot.Message == "Continuous jog reached the travel limit.", $"Unexpected message: {c.Snapshot.Message}");
            // $112 = 2,000 mm/min limits the segments to 6.6666 mm; Z stops 0.5 mm below 0.
            Sequence(segments, "$J=G91 G21 Z6.6666 F6000", "$J=G91 G21 Z6.6666 F6000", "$J=G91 G21 Z1.1668 F6000");
            Position(c.Snapshot.MachinePosition, -200, -100, -0.5);
            Check(c.Snapshot.IsIdle && c.Snapshot.CanMutate && !c.Snapshot.IsContinuousJogging, "The simulator jog did not end Idle.");
        });

        await Run("Simulator continuous jog moves while held and stops on release", async () =>
        {
            await using var t = new SimulatedGrblTransport { MotionDuration = TimeSpan.FromMilliseconds(200) };
            await using var c = new GrblController(t, TimeSpan.FromMilliseconds(500), TimeSpan.Zero);
            await c.ConnectAsync();
            var segments = new ConcurrentQueue<string>();
            c.Log += line => { if (line.StartsWith("> $J=", StringComparison.Ordinal)) segments.Enqueue(line[2..]); };
            await using (new JogHold(c))
            {
                var jog = c.ContinuousJogAsync(1, 0, 0, 1200);
                await Task.Delay(1200);
                Check(c.Snapshot.State == "Jog" && c.Snapshot.IsContinuousJogging, $"The simulator was not jogging while held: {c.Snapshot.State}.");
                await c.StopContinuousJogAsync();
                await jog.WaitAsync(TimeSpan.FromSeconds(3));
            }
            var stopped = c.Snapshot.MachinePosition!;
            double commanded = segments.Sum(x => JogWord(x, 'X'));
            Check(segments.All(x => x == "$J=G91 G21 X4 F1200"), $"Unexpected segment: {segments.FirstOrDefault(x => x != "$J=G91 G21 X4 F1200")}");
            // The simulator's speed follows Task.Delay resolution (nominally 20 mm/s, about 12.8 mm/s
            // with Windows' 15.6 ms timer), so require more than two full segments of travel, not a
            // wall-clock speed; and never beyond what was commanded.
            Check(stopped.X + 200 > 8 && stopped.X + 200 <= commanded + 0.001, $"Moved {stopped.X + 200:0.###} mm of {commanded:0.###} mm commanded.");
            Check(c.Snapshot.IsIdle && c.Snapshot.Message == "Continuous jog stopped. Controller is Idle.", $"Unexpected state: {c.Snapshot.State}, {c.Snapshot.Message}");
            await Task.Delay(400);
            await c.RefreshAsync();
            Check(c.Snapshot.MachinePosition == stopped, "The simulator kept moving after release.");
        });
    }

    private static AxisPosition Subtract(AxisPosition a, AxisPosition b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
}
