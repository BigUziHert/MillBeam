using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GenmitsuControl.Core;

namespace GenmitsuControl.Tests;

/// <summary>A deterministic, independently implemented GRBL wire-level test double.</summary>
internal sealed class FakeTransport : IGrblTransport
{
    public event Action<string>? LineReceived;
    public event Action<Exception>? Faulted;
    public bool IsOpen { get; private set; }
    public int CloseCount { get; private set; }
    public int OpenFailuresRemaining { get; set; }
    public TimeSpan CloseDelay { get; set; }
    public ConcurrentQueue<string> Commands { get; } = new();
    public ConcurrentQueue<byte> Realtime { get; } = new();
    public Dictionary<int, double> Settings { get; } = new()
    {
        [13] = 0, [20] = 1, [21] = 1, [22] = 1, [23] = 3, [27] = 2,
        [30] = 1000, [31] = 0, [32] = 0, [100] = 200, [101] = 200,
        [102] = 200, [110] = 4000, [111] = 4000, [112] = 2000,
        [120] = 300, [121] = 300, [122] = 300, [130] = 600, [131] = 500, [132] = 110,
    };
    public AxisPosition Machine { get; set; } = new(50, 60, 10);
    public AxisPosition G54 { get; set; } = new(12, 24, 3);
    public AxisPosition G92 { get; set; } = new(0, 0, 0);
    public double ToolLength { get; set; }
    public string State { get; set; } = "Idle";
    public string ActiveWcs { get; set; } = "G54";
    public bool ParserInches { get; set; }
    public bool SendWorkPosition { get; set; }
    public bool IncludeWco { get; set; } = true;
    public bool SuppressStatus { get; set; }
    public bool SuppressPosition { get; set; }
    public bool HoldJogCancel { get; set; }
    public AxisPosition? JogTarget { get; private set; }
    public double JogFeed { get; private set; }
    public Action<byte>? BeforeRealtime { get; set; }
    public string? FailNextCommand { get; set; }
    /// <summary>The reply sent instead of 'ok' for <see cref="FailNextCommand"/>.</summary>
    public string FailureResponse { get; set; } = "error:9";
    /// <summary>The [OPT:…] line returned by $I, or null for a controller without build options.</summary>
    public string? BuildOptions { get; set; }
    public string? DropNextCommand { get; set; }
    public int? IgnoreSettingWrite { get; set; }
    public bool IgnoreClearG54 { get; set; }
    public int OmitWcoAfterDatumForQueries { get; set; }
    public int HomingStatusQueries { get; private set; }
    public TimeSpan HomeDelay { get; set; }
    public bool HoldWorkMove { get; set; }
    public bool IgnoreWorkMove { get; set; }
    public bool RoundWorkMovesToSteps { get; set; }
    public int OmitWcoAfterWorkForQueries { get; set; }
    /// <summary>The feed/speed field of every status report, in report units; empty omits it.</summary>
    public string FeedSpeedField { get; set; } = "FS:0,0";
    /// <summary>Raw fields appended to every status report, for example "|Pn:P|Ov:100,100,100|A:S".</summary>
    public string StatusSuffix { get; set; } = "";
    /// <summary>Machine Z (mm) where G38.2 touches the plate; null means there is nothing to touch.</summary>
    public double? ProbeSurfaceZ { get; set; }
    /// <summary>Distance the machine coasts past the trigger point before stopping.</summary>
    public double ProbeOvershoot { get; set; } = 0.02;
    /// <summary>Report Pn:P while the machine is at or below the plate surface.</summary>
    public bool ReportProbePin { get; set; } = true;
    /// <summary>Acknowledge a contact without the [PRB] report GRBL normally sends first.</summary>
    public bool OmitProbeReport { get; set; }
    /// <summary>Deliver each line after a probe alarm (PRB, trailing ok) separately, this much later.</summary>
    public TimeSpan ProbeReplyInterval { get; set; }
    /// <summary>Keep the probe cycle running (state Run, no reply) until <see cref="CompleteProbe"/>.</summary>
    public bool HoldProbe { get; set; }
    /// <summary>True once the last line of the latest probe reply has been delivered.</summary>
    public volatile bool ProbeReplyComplete;
    public double ProbeFeed { get; private set; }
    /// <summary>Reply to the next matching command only after <see cref="ReplyDelay"/>, from another thread.</summary>
    public string? DelayReplyTo { get; set; }
    public TimeSpan ReplyDelay { get; set; }
    private string _probeReport = "[PRB:0.000,0.000,0.000:0]";
    private Action? _heldProbe;
    private AxisPosition? _workMoveTarget;
    private int _pendingWcoOmissions;
    private bool _homing;
    public Action<string>? BeforeCommand { get; set; }
    public Task OpenAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (OpenFailuresRemaining > 0)
        {
            OpenFailuresRemaining--;
            throw new IOException("Port is already in use by another application.");
        }
        IsOpen = true;
        return Task.CompletedTask;
    }
    public async Task CloseAsync()
    {
        if (CloseDelay > TimeSpan.Zero) await Task.Delay(CloseDelay);
        IsOpen = false;
        _workMoveTarget = null;
        _heldProbe = null;
        JogTarget = null;
        CloseCount++;
    }
    public async ValueTask DisposeAsync() => await CloseAsync();
    public Task WriteAsync(byte[] data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsOpen) throw new IOException("Test port is closed.");
        if (data.Length == 1 && (data[0] == '?' || data[0] == '!' || data[0] == '~' || data[0] >= 0x80 || data[0] == 0x18))
        {
            var b = data[0];
            Realtime.Enqueue(b);
            BeforeRealtime?.Invoke(b);
            if (b == '?' && _homing) HomingStatusQueries++;
            if (b == '?' && !SuppressStatus && !_homing) SendStatus();
            if (b == 0x18) { _workMoveTarget = null; _heldProbe = null; JogTarget = null; State = "Idle"; Emit("Grbl 1.1h ['$' for help]"); }
            if (b == 0x85 && State == "Jog") { JogTarget = null; if (!HoldJogCancel) State = "Idle"; }
            if (b == '!') State = "Hold:0";
            return Task.CompletedTask;
        }
        foreach (var command in Encoding.ASCII.GetString(data).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            Commands.Enqueue(command);
            BeforeCommand?.Invoke(command);
            if (Matches(FailNextCommand, command)) { FailNextCommand = null; Emit(FailureResponse); continue; }
            if (Matches(DropNextCommand, command)) { DropNextCommand = null; continue; }
            if (Matches(DelayReplyTo, command))
            {
                DelayReplyTo = null;
                _ = Task.Run(async () => { await Task.Delay(ReplyDelay); if (IsOpen) Execute(command); });
                continue;
            }
            Execute(command);
        }
        return Task.CompletedTask;
    }
    private void Execute(string command)
    {
        if (command == "$$")
        {
            foreach (var entry in Settings.OrderBy(x => x.Key)) Emit($"${entry.Key}={Number(entry.Value)}");
        }
        else if (command == "$#")
        {
            Emit($"[G54:{Position(G54)}]");
            foreach (var index in new[] { 55, 56, 57, 58, 59 }) Emit($"[G{index}:0.000,0.000,0.000]");
            Emit("[G28:0.000,0.000,0.000]");
            Emit("[G30:0.000,0.000,0.000]");
            Emit($"[G92:{Position(G92)}]");
            Emit($"[TLO:{Number(Report(ToolLength))}]");
            Emit(_probeReport);
        }
        else if (command == "$I") { if (BuildOptions is { } options) Emit(options); }
        else if (command == "$G") Emit($"[GC:G0 {ActiveWcs} G17 {(ParserInches ? "G20" : "G21")} G90 G94 M5 M9 T0 F0 S0]");
        else if (Regex.Match(command, @"^\$(\d+)\s*=\s*([-+\d.]+)$") is { Success: true } setting)
        {
            var key = int.Parse(setting.Groups[1].Value, CultureInfo.InvariantCulture);
            if (key != IgnoreSettingWrite) Settings[key] = double.Parse(setting.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else if (command.Contains("G10", StringComparison.OrdinalIgnoreCase))
        {
            if (command.Contains("L20", StringComparison.OrdinalIgnoreCase))
                G54 = new(Machine.X - G92.X, Machine.Y - G92.Y, Machine.Z - G92.Z - ToolLength);
            else if (command.Contains("L2", StringComparison.OrdinalIgnoreCase) && !IgnoreClearG54)
            {
                // Only the axis words given are written, in the parser's units.
                double Word(char axis, double current) => Regex.Match(command, $@"{axis}([-+]?[\d.]+)") is { Success: true } word
                    ? double.Parse(word.Groups[1].Value, CultureInfo.InvariantCulture) * (ParserInches ? 25.4 : 1) : current;
                G54 = new(Word('X', G54.X), Word('Y', G54.Y), Word('Z', G54.Z));
            }
            _pendingWcoOmissions = OmitWcoAfterDatumForQueries;
        }
        else if (command == "$H")
        {
            if (HomeDelay > TimeSpan.Zero)
            {
                _homing = true;
                State = "Home";
                _ = Task.Run(async () =>
                {
                    await Task.Delay(HomeDelay);
                    if (!IsOpen) return;
                    Machine = new(-2, -2, -2);
                    State = "Idle";
                    _homing = false;
                    Emit("ok");
                });
                return;
            }
            Machine = new(-2, -2, -2);
            State = "Idle";
        }
        else if (command is "G21 G90 G54" or "G21 G90 G94 G54") { ActiveWcs = "G54"; ParserInches = false; }
        else if (Regex.Match(command, @"^G38\.2 Z([-+\d.]+) F([\d.]+)$") is { Success: true } probe)
        {
            Probe(double.Parse(probe.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(probe.Groups[2].Value, CultureInfo.InvariantCulture));
            return;
        }
        else if (Regex.Match(command, @"^G21 G90 G54 G0 Z([-+\d.]+)$") is { Success: true } rapid)
        {
            ParserInches = false;
            ActiveWcs = "G54";
            if (!IgnoreWorkMove)
            {
                _workMoveTarget = Machine with { Z = double.Parse(rapid.Groups[1].Value, CultureInfo.InvariantCulture) + G54.Z + G92.Z + ToolLength };
                State = "Run";
                if (!HoldWorkMove) CompleteWorkMove();
            }
        }
        else if (Regex.Match(command, @"^G21 G90 G54 G1 (X0 Y0|Z([-+\d.]+)) F\d+(?:\.\d+)?$") is { Success: true } move)
        {
            ParserInches = false;
            ActiveWcs = "G54";
            _pendingWcoOmissions = OmitWcoAfterWorkForQueries;
            if (!IgnoreWorkMove)
            {
                _workMoveTarget = move.Groups[1].Value == "X0 Y0" ? Machine with { X = G54.X + G92.X, Y = G54.Y + G92.Y } :
                    Machine with { Z = double.Parse(move.Groups[2].Value, CultureInfo.InvariantCulture) + G54.Z + G92.Z + ToolLength };
                State = "Run";
                if (!HoldWorkMove) CompleteWorkMove();
            }
        }
        else if (command.StartsWith("$J=", StringComparison.OrdinalIgnoreCase))
        {
            var words = Regex.Matches(command[3..], @"([A-Z])\s*([-+]?(?:\d+(?:\.\d*)?|\.\d+))", RegexOptions.IgnoreCase)
                .Select(m => (Letter: char.ToUpperInvariant(m.Groups[1].Value[0]), Value: double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))).ToArray();
            bool incremental = words.Any(w => w.Letter == 'G' && w.Value == 91);
            bool machineCoordinates = words.Any(w => w.Letter == 'G' && w.Value == 53);
            double scale = words.Any(w => w.Letter == 'G' && w.Value == 20) ? 25.4 : 1;
            double Axis(char name, double start, double offset)
            {
                var axis = words.Where(w => w.Letter == name).ToArray();
                return axis.Length == 0 ? start : axis.Single().Value * scale + (incremental ? start : machineCoordinates ? 0 : offset);
            }
            // Like GRBL's planner, a jog line received while jogging extends the jog from its planned end.
            var origin = JogTarget ?? Machine;
            JogTarget = new(Axis('X', origin.X, G54.X + G92.X), Axis('Y', origin.Y, G54.Y + G92.Y), Axis('Z', origin.Z, G54.Z + G92.Z + ToolLength));
            JogFeed = words.Single(w => w.Letter == 'F').Value * scale;
            State = "Jog";
        }
        else if (command == "G54") ActiveWcs = "G54";
        else if (command == "G20") ParserInches = true;
        else if (command == "G21") ParserInches = false;
        else if (command == "G92.1") G92 = new(0, 0, 0);
        else if (command == "G49") ToolLength = 0;
        Emit("ok");
    }
    public void Emit(string line) => LineReceived?.Invoke(line);

    // GRBL 1.1 mc_probe_cycle: a triggered input raises ALARM:4 without moving; no
    // contact raises ALARM:5 then reports [PRB:…:0]; the block still ends with 'ok'.
    private void Probe(double workZ, double feed)
    {
        double scale = ParserInches ? 25.4 : 1;
        var target = Machine with { Z = workZ * scale + G54.Z + G92.Z + ToolLength };
        ProbeFeed = feed * scale;
        ProbeReplyComplete = false;
        if (ProbeSurfaceZ is { } triggered && Machine.Z <= triggered)
        {
            State = "Alarm";
            Reply("ALARM:4", "ok");
            return;
        }
        void Finish()
        {
            if (ProbeSurfaceZ is { } plate && target.Z <= plate)
            {
                var contact = Machine with { Z = plate };
                Machine = Machine with { Z = Math.Max(target.Z, plate - ProbeOvershoot) };
                State = "Idle";
                _probeReport = $"[PRB:{Position(contact)}:1]";
                if (OmitProbeReport) Reply("ok");
                else Reply(_probeReport, "ok");
                return;
            }
            Machine = target;
            State = "Alarm";
            _probeReport = $"[PRB:{Position(target)}:0]";
            Reply("ALARM:5", _probeReport, "ok");
        }
        if (!HoldProbe) { Finish(); return; }
        State = "Run";
        _heldProbe = Finish;
    }
    public void CompleteProbe()
    {
        var finish = _heldProbe;
        _heldProbe = null;
        HoldProbe = false;
        if (finish is not null && IsOpen) finish();
    }
    private void Reply(params string[] lines)
    {
        if (ProbeReplyInterval <= TimeSpan.Zero || lines.Length == 1)
        {
            foreach (var line in lines) Emit(line);
            ProbeReplyComplete = true;
            return;
        }
        Emit(lines[0]);
        _ = Task.Run(async () =>
        {
            foreach (var line in lines.Skip(1))
            {
                await Task.Delay(ProbeReplyInterval);
                if (!IsOpen) return;
                Emit(line);
            }
            ProbeReplyComplete = true;
        });
    }
    public void AdvanceJog(double fraction)
    {
        if (JogTarget is not { } target || !IsOpen) return;
        Machine = new(Machine.X + (target.X - Machine.X) * fraction, Machine.Y + (target.Y - Machine.Y) * fraction, Machine.Z + (target.Z - Machine.Z) * fraction);
        if (fraction >= 1) { JogTarget = null; State = "Idle"; }
    }
    /// <summary>Move along the straight line to the planned jog end by at most <paramref name="distance"/> mm; Idle on arrival.</summary>
    public void AdvanceJogBy(double distance)
    {
        if (JogTarget is not { } target || !IsOpen) return;
        double remaining = Math.Sqrt(Math.Pow(target.X - Machine.X, 2) + Math.Pow(target.Y - Machine.Y, 2) + Math.Pow(target.Z - Machine.Z, 2));
        AdvanceJog(remaining <= distance ? 1 : distance / remaining);
    }
    public void CompleteJogCancel() { JogTarget = null; State = "Idle"; }
    public void CompleteWorkMove()
    {
        if (_workMoveTarget is not { } target || !IsOpen) return;
        HoldWorkMove = false;
        double OnStep(double value, int setting) => Math.Round(value * Settings[setting], MidpointRounding.AwayFromZero) / Settings[setting];
        Machine = RoundWorkMovesToSteps ? new(OnStep(target.X, 100), OnStep(target.Y, 101), OnStep(target.Z, 102)) : target;
        _workMoveTarget = null;
        State = "Idle";
    }
    public void Fault(string message)
    {
        IsOpen = false;
        JogTarget = null;
        Faulted?.Invoke(new IOException(message));
    }
    public void SendStatus()
    {
        var activeOffset = ActiveWcs == "G54" ? G54 : new AxisPosition(0, 0, 0);
        var wco = new AxisPosition(activeOffset.X + G92.X, activeOffset.Y + G92.Y, activeOffset.Z + G92.Z + ToolLength);
        var work = new AxisPosition(Machine.X - wco.X, Machine.Y - wco.Y, Machine.Z - wco.Z);
        bool includeWco = IncludeWco && _pendingWcoOmissions <= 0;
        if (_pendingWcoOmissions > 0) _pendingWcoOmissions--;
        var position = SuppressPosition ? "" : $"|{(SendWorkPosition ? "WPos" : "MPos")}:{Position(SendWorkPosition ? work : Machine)}";
        var feed = FeedSpeedField.Length == 0 ? "" : $"|{FeedSpeedField}";
        var pins = ReportProbePin && ProbeSurfaceZ is { } surface && Machine.Z <= surface ? "|Pn:P" : "";
        Emit($"<{State}{position}{feed}{pins}{(includeWco ? $"|WCO:{Position(wco)}" : "") }{StatusSuffix}>");
    }
    private double Report(double value) => Settings[13] == 1 ? value / 25.4 : value;
    private string Position(AxisPosition position) => $"{Number(Report(position.X))},{Number(Report(position.Y))},{Number(Report(position.Z))}";
    private static string Number(double value) => value.ToString("0.000000", CultureInfo.InvariantCulture);
    private static bool Matches(string? expected, string command) => expected is not null && expected.Replace(" ", "").Equals(command.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
}
