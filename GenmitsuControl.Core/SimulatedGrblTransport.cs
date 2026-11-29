using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GenmitsuControl.Core;

/// <summary>Deterministic GRBL demonstration device. It never accesses hardware.</summary>
public sealed class SimulatedGrblTransport : IGrblTransport
{
    private readonly object _gate = new();
    private readonly StringBuilder _input = new();
    private readonly Queue<string> _queuedCommands = new();
    // A planned move runs after the current one; jog segments keep their Jog state and real duration.
    private readonly Queue<(double[] Target, double Feed, FeedKind Kind, string State, TimeSpan? Duration)> _plannedMoves = new();
    private double[]? _plannerEnd;
    private const int PlannerCapacity = 15;
    private readonly SortedDictionary<int, double> _settings = new()
    {
        [0] = 10, [1] = 25, [10] = 1, [11] = .01, [12] = .002, [13] = 0, [20] = 0, [21] = 1,
        [22] = 1, [23] = 3, [30] = 1000, [31] = 0, [32] = 0,
        [100] = 200, [101] = 200, [102] = 200,
        [110] = 6000, [111] = 6000, [112] = 2000,
        [120] = 300, [121] = 300, [122] = 300,
        [130] = 600, [131] = 500, [132] = 115
    };
    private readonly double[] _machine = [-200, -100, -15];
    private readonly double[] _g54 = [-210, -120, -20];
    private CancellationTokenSource? _motionCancellation;
    private Task? _motionTask;
    private long _motionVersion;
    private string _state = "Idle";
    private bool _open;
    private bool _disposed;
    private bool _inches;
    private bool _incremental;
    private bool _held;
    private string _motionState = "Run";
    private int _motionMode;
    private int _toolNumber;
    private double _programFeed;
    private double _spindle;
    private bool _spindleOn;
    private bool _spindleCounterClockwise;
    private bool _flood;
    private double _feed;
    private FeedKind _feedKind;
    private int _feedOverride = 100, _rapidOverride = 100, _spindleOverride = 100;
    private double? _probeSurface = -40;
    private bool _probeMode;
    private double[] _probePosition = [0, 0, 0];
    private bool _probeSucceeded;
    // GRBL reads the probe input at step resolution; a report-level epsilon is enough here.
    private const double ProbeContactEpsilon = 1e-6;
    // Deceleration after the trigger: GRBL reports the trigger point, not where it stopped.
    private const double ProbeOvershoot = 0.02;

    // GRBL scales G0 by the rapid override and G1/G2/G3 by the feed override;
    // jogs, homing and dwells are not overridden.
    private enum FeedKind { Fixed, Rapid, Feed }

    public event Action<string>? LineReceived;
    public event Action<Exception>? Faulted;
    public bool IsOpen { get { lock (_gate) return _open; } }

    /// <summary>Inject error:20 once for this command (case/whitespace insensitive).</summary>
    public string? FailNextCommand { get; set; }
    /// <summary>Ignore one matching command completely, to test acknowledgement timeout handling.</summary>
    public string? IgnoreNextCommand { get; set; }
    public TimeSpan MotionDuration { get; set; } = TimeSpan.FromMilliseconds(1000);
    /// <summary>Input pins to report as active (any of XYZPDHRS), for tests. Reported in GRBL's Pn order.</summary>
    public string TestInputPins { get; set; } = "";
    /// <summary>Machine Z (mm) of the touch plate surface for G38.2; null means there is nothing to touch.</summary>
    public double? ProbeSurfaceMachineZ { get { lock (_gate) return _probeSurface; } set { lock (_gate) _probeSurface = value; } }

    public Task OpenAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_open) throw new InvalidOperationException("The simulator is already connected.");
            _open = true;
            _input.Clear();
            // The startup banner stands for a controller reset, which restores 100%.
            _feedOverride = _rapidOverride = _spindleOverride = 100;
        }
        Emit("Grbl 1.1h ['$' for help]");
        Emit("[MSG:SIMULATOR - no physical machine connected]");
        return Task.CompletedTask;
    }

    public Task WriteAsync(byte[] data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ct.ThrowIfCancellationRequested();
        var lines = new List<string>();
        lock (_gate)
        {
            if (!_open) throw new IOException("The simulator is disconnected.");
            foreach (var value in data)
            {
                if (value == (byte)'?') lines.Add(Status());
                else if (value == 0x18) Reset(lines);
                else if (value == 0x85)
                {
                    if (_state == "Jog")
                    {
                        // GRBL flushes every planned jog segment. A jog line still waiting for
                        // planner space is parsed afterwards and starts a new jog, as on GRBL.
                        CancelMotion();
                        _plannedMoves.Clear();
                        _plannerEnd = null;
                        _state = "Idle";
                        while (_queuedCommands.TryPeek(out var next) && !MustWaitForPlanner(next))
                        {
                            _queuedCommands.Dequeue();
                            ProcessCommand(next, lines);
                        }
                    }
                }
                else if (value == (byte)'!')
                {
                    if (_state is "Run" or "Jog" or "Idle") { _held = true; _state = "Hold:0"; }
                }
                else if (value == (byte)'~')
                {
                    if (_state.StartsWith("Hold", StringComparison.Ordinal))
                    { _held = false; _state = _motionCancellation is not null ? _motionState : "Idle"; }
                }
                else if (value is >= 0x90 and <= 0x9D) Override(value);
                else if (value is (byte)'\r' or (byte)'\n')
                {
                    if (_input.Length == 0) continue;
                    var command = Normalize(_input.ToString());
                    _input.Clear();
                    if (_queuedCommands.Count != 0 || MustWaitForPlanner(command))
                        _queuedCommands.Enqueue(command);
                    else ProcessCommand(command, lines);
                }
                else if (value < 0x80 && value != 0)
                {
                    _input.Append((char)value);
                    if (_input.Length > 256)
                    {
                        _input.Clear();
                        lines.Add("error:11");
                    }
                }
            }
        }
        foreach (var line in lines) Emit(line);
        return Task.CompletedTask;
    }

    private void ProcessCommand(string command, List<string> lines)
    {
        if (IgnoreNextCommand is { } ignored && Normalize(ignored) == command)
        {
            IgnoreNextCommand = null;
            return;
        }
        if (FailNextCommand is { } failed && Normalize(failed) == command)
        {
            FailNextCommand = null;
            lines.Add("error:20");
            return;
        }
        if (command == "$$")
        {
            foreach (var entry in _settings) lines.Add($"${entry.Key}={Number(entry.Value)}");
            lines.Add("ok");
            return;
        }
        if (command == "$#")
        {
            lines.Add($"[G54:{Coordinates(_g54)}]");
            foreach (var index in new[] { 55, 56, 57, 58, 59, 28, 30, 92 })
                lines.Add($"[G{index}:0.000,0.000,0.000]");
            lines.Add("[TLO:0.000]");
            lines.Add($"[PRB:{Coordinates(_probePosition)}:{(_probeSucceeded ? 1 : 0)}]");
            lines.Add("ok");
            return;
        }
        if (command == "$G")
        {
            lines.Add($"[GC:{(_probeMode ? "G38.2" : $"G{_motionMode}")} G54 {(_inches ? "G20" : "G21")} {(_incremental ? "G91" : "G90")} G94 {(_spindleOn ? _spindleCounterClockwise ? "M4" : "M3" : "M5")} {(_flood ? "M8" : "M9")} T{_toolNumber} F{Number(_programFeed / (_inches ? 25.4 : 1))} S{Number(_spindle)}]");
            lines.Add("ok");
            return;
        }
        if (command == "$I")
        {
            lines.Add("[VER:1.1h.20190825:MillBeam Simulator]");
            lines.Add("[OPT:V,15,128]");
            lines.Add("ok");
            return;
        }
        if (command == "$X")
        {
            if (_state == "Alarm") _state = "Idle";
            if (_state != "Idle") { lines.Add("error:8"); return; }
            lines.Add("[MSG:Caution: Unlocked]");
            lines.Add("ok");
            return;
        }
        if (command == "$H")
        {
            if (_settings[22] == 0) { lines.Add("error:5"); return; }
            if (_state is not ("Idle" or "Alarm")) { lines.Add("error:8"); return; }
            StartMotion([-1, -1, -1], "Home", acknowledgeAtEnd: true);
            return;
        }
        // GRBL accepts further jog lines while jogging and plans them behind the current one.
        bool jogWhileJogging = _state == "Jog" && command.StartsWith("$J=", StringComparison.Ordinal);
        if (_state != "Idle" && !jogWhileJogging && !(_state == "Run" && !command.StartsWith('$')))
        {
            lines.Add(_state == "Alarm" ? "error:9" : "error:8");
            return;
        }
        var setting = Regex.Match(command, @"^\$(\d+)=([-+]?(?:\d+(?:\.\d*)?|\.\d+))$");
        if (setting.Success)
        {
            var key = int.Parse(setting.Groups[1].Value, CultureInfo.InvariantCulture);
            var value = double.Parse(setting.Groups[2].Value, CultureInfo.InvariantCulture);
            if (!_settings.ContainsKey(key)) { lines.Add("error:3"); return; }
            if (!double.IsFinite(value) || value < 0 || (key is 13 or 20 or 21 or 22 or 32 && value is not (0 or 1)))
            { lines.Add("error:3"); return; }
            _settings[key] = value;
            lines.Add("ok");
            return;
        }
        if (command.StartsWith("G10", StringComparison.Ordinal))
        {
            // Like GRBL, only the axis words present are written (probing sets Z alone).
            var datum = Regex.Match(command, @"^G10L(2|20)P1(?:X([-+]?(?:\d+(?:\.\d*)?|\.\d+)))?(?:Y([-+]?(?:\d+(?:\.\d*)?|\.\d+)))?(?:Z([-+]?(?:\d+(?:\.\d*)?|\.\d+)))?$");
            if (!datum.Success || !(datum.Groups[2].Success || datum.Groups[3].Success || datum.Groups[4].Success)) { lines.Add("error:20"); return; }
            var setFromPosition = datum.Groups[1].Value == "20";
            for (var axis = 0; axis < 3; axis++)
            {
                if (!datum.Groups[axis + 2].Success) continue;
                var desired = double.Parse(datum.Groups[axis + 2].Value, CultureInfo.InvariantCulture) * (_inches ? 25.4 : 1);
                _g54[axis] = setFromPosition ? _machine[axis] - desired : desired;
            }
            lines.Add("ok");
            return;
        }
        if (command.StartsWith("$J=", StringComparison.Ordinal))
        {
            // Jogging is modal-state independent. Resume uses an absolute machine target
            // so a cancelled move's remaining travel cannot be confused with its full step.
            var words = Regex.Matches(command[3..], @"([A-Z])([-+]?(?:\d+(?:\.\d*)?|\.\d+))");
            if (string.Concat(words.Select(word => word.Value)) != command[3..]) { lines.Add("error:20"); return; }
            // Like GRBL's parser position, a jog planned behind a running jog starts where that one ends.
            bool append = jogWhileJogging && _motionCancellation is not null;
            var origin = append && _plannerEnd is not null ? _plannerEnd : _machine;
            var target = (double[])origin.Clone();
            bool? incremental = null;
            var machineCoordinates = false;
            double? scale = null;
            double? feed = null;
            var axes = new HashSet<int>();
            foreach (Match word in words)
            {
                var letter = word.Groups[1].Value[0];
                var value = double.Parse(word.Groups[2].Value, CultureInfo.InvariantCulture);
                if (letter == 'G' && value is 90 or 91 && incremental is null) incremental = value == 91;
                else if (letter == 'G' && value == 53 && !machineCoordinates) machineCoordinates = true;
                else if (letter == 'G' && value is 20 or 21 && scale is null) scale = value == 20 ? 25.4 : 1;
                else if (letter == 'F' && feed is null) feed = value;
                else if (letter is 'X' or 'Y' or 'Z')
                {
                    var axis = letter == 'X' ? 0 : letter == 'Y' ? 1 : 2;
                    if (!axes.Add(axis)) { lines.Add("error:25"); return; }
                    target[axis] = value; // Convert to absolute millimetres after units are known.
                }
                else { lines.Add("error:20"); return; }
            }
            if (incremental is null || scale is null || feed is null || !double.IsFinite(feed.Value) || feed <= 0 || axes.Count == 0 || (machineCoordinates && incremental.Value))
            { lines.Add("error:22"); return; }
            foreach (var axis in axes)
                target[axis] = target[axis] * scale.Value + (incremental.Value ? origin[axis] : machineCoordinates ? 0 : _g54[axis]);
            if (append) _plannedMoves.Enqueue((target, feed.Value * scale.Value, FeedKind.Fixed, "Jog", JogDuration(origin, target, feed.Value * scale.Value)));
            else
            {
                StartMotion(target, "Jog", acknowledgeAtEnd: false);
                _feed = feed.Value * scale.Value;
                _feedKind = FeedKind.Fixed;
            }
            _plannerEnd = target;
            lines.Add("ok");
            return;
        }
        if (command.StartsWith("G38", StringComparison.Ordinal))
        {
            ProcessProbe(command, lines);
            return;
        }
        if (ProcessProgramCommand(command, lines)) return;
        // Unsupported console commands must never appear to have executed successfully.
        lines.Add("error:20");
    }

    private bool ProcessProgramCommand(string command, List<string> lines)
    {
        var words = Regex.Matches(command, @"([A-Z])([-+]?(?:\d+(?:\.\d*)?|\.\d+))");
        if (words.Count == 0 || string.Concat(words.Select(w => w.Value)) != command) return false;
        var values = words.Select(w => (Letter: w.Groups[1].Value[0], Value: double.Parse(w.Groups[2].Value, CultureInfo.InvariantCulture))).ToArray();
        if (values.Any(w => !double.IsFinite(w.Value) || w.Letter switch
        {
            'G' => w.Value is not (0 or 1 or 2 or 3 or 4 or 17 or 20 or 21 or 40 or 49 or 54 or 80 or 90 or 91 or 94),
            'M' => w.Value is not (2 or 3 or 4 or 5 or 8 or 9 or 30),
            'T' => w.Value < 0 || w.Value > 255 || w.Value != Math.Truncate(w.Value),
            'X' or 'Y' or 'Z' or 'I' or 'J' or 'R' or 'P' or 'F' or 'S' or 'N' => false,
            _ => true
        })) return false;
        if (values.Count(w => w.Letter == 'T') > 1) { lines.Add("error:25"); return true; }
        var motionWord = values.FirstOrDefault(w => w.Letter == 'G' && w.Value is 0 or 1 or 2 or 3 or 80);
        if ((motionWord.Letter == 'G' ? (int)motionWord.Value : _motionMode) is 2 or 3 &&
            !values.Any(w => w.Letter is 'X' or 'Y'))
        {
            // A modal arc with only I/J/R leaves unused words; an explicit arc needs plane axes.
            int error = values.Any(w => w.Letter == 'Z') ? 32 : motionWord.Letter == 'G' ? 26 :
                values.Any(w => w.Letter is 'I' or 'J' or 'R') ? 36 : 0;
            if (error != 0) { lines.Add($"error:{error}"); return true; }
        }
        foreach (var word in values.Where(w => w.Letter == 'G'))
        {
            if (word.Value is 0 or 1 or 2 or 3 or 80) { _motionMode = (int)word.Value; _probeMode = false; }
            if (word.Value is 20 or 21) _inches = word.Value == 20;
            if (word.Value is 90 or 91) _incremental = word.Value == 91;
        }
        double scale = _inches ? 25.4 : 1;
        foreach (var word in values)
        {
            if (word.Letter == 'F') _programFeed = word.Value * scale;
            if (word.Letter == 'S') _spindle = word.Value;
            // GRBL records T as metadata. It does not move the machine or perform a tool change.
            if (word.Letter == 'T') _toolNumber = (int)word.Value;
            if (word.Letter == 'M' && word.Value is 3 or 4) { _spindleOn = true; _spindleCounterClockwise = word.Value == 4; }
            if (word.Letter == 'M' && word.Value is 2 or 5 or 30) _spindleOn = false;
            if (word.Letter == 'M' && word.Value == 8) _flood = true;
            if (word.Letter == 'M' && word.Value is 2 or 9 or 30) _flood = false;
        }
        if (values.Any(w => w.Letter == 'G' && w.Value == 4))
        {
            var dwell = values.FirstOrDefault(w => w.Letter == 'P').Value;
            if (dwell < 0 || dwell > GCodeParser.MaximumDwellSeconds) { lines.Add("error:2"); return true; }
            StartMotion((double[])_machine.Clone(), "Idle", acknowledgeAtEnd: true, TimeSpan.FromSeconds(GCodeParser.FirmwareDwellSeconds(dwell)));
            return true;
        }
        var axisWords = values.Where(w => w.Letter is 'X' or 'Y' or 'Z').ToArray();
        if (axisWords.Length > 0 || (_motionMode is 2 or 3 && values.Any(w => w.Letter is 'I' or 'J')))
        {
            // Modal G38.2 would probe again; the simulator supports only the explicit probe block.
            if (_probeMode) { lines.Add("error:20"); return true; }
            if (_motionMode == 80) { lines.Add("error:31"); return true; }
            if (_motionMode != 0 && _programFeed <= 0) { lines.Add("error:22"); return true; }
            var origin = _plannerEnd ?? _machine;
            var target = (double[])origin.Clone();
            foreach (var word in axisWords)
            {
                int axis = word.Letter == 'X' ? 0 : word.Letter == 'Y' ? 1 : 2;
                target[axis] = word.Value * scale + (_incremental ? origin[axis] : _g54[axis]);
            }
            // Simulator motion timing is deliberately shortened. Arc endpoints
            // are honored; the desktop viewer supplies the tessellated arc path.
            double feed = _motionMode == 0 ? 1000 : _programFeed;
            var kind = _motionMode == 0 ? FeedKind.Rapid : FeedKind.Feed;
            if (_motionCancellation is null)
            {
                StartMotion(target, "Run", acknowledgeAtEnd: false);
                _feed = feed;
                _feedKind = kind;
            }
            else _plannedMoves.Enqueue((target, feed, kind, "Run", null));
            _plannerEnd = target;
        }
        lines.Add("ok");
        return true;
    }

    private bool MustWaitForPlanner(string command)
    {
        if (_motionCancellation is null) return false;
        if (_motionState == "Idle") return true; // G4 waits before parsing the next block.
        // A jog line waits for planner space while jogging; in any other state GRBL rejects it at once.
        if (command.StartsWith("$J=", StringComparison.Ordinal)) return _state == "Jog" && _plannedMoves.Count + 1 >= PlannerCapacity;
        if (command.StartsWith('$')) return false;
        return _held || _plannedMoves.Count + 1 >= PlannerCapacity ||
            command.Contains('M') || command.Contains("G4", StringComparison.Ordinal) || command.StartsWith("G10", StringComparison.Ordinal) ||
            command.StartsWith("G38", StringComparison.Ordinal);
    }

    /// <summary>
    /// GRBL G38.2 in the form this application sends: "G38.2 Z… F…" in absolute work
    /// coordinates. Like GRBL, a triggered input raises ALARM:4 without moving; no
    /// contact within travel raises ALARM:5 and reports [PRB:…:0]; both still end the
    /// block with 'ok'. A contact reports the trigger point in machine coordinates.
    /// </summary>
    private void ProcessProbe(string command, List<string> lines)
    {
        var probe = Regex.Match(command, @"^G38\.2Z([-+]?(?:\d+(?:\.\d*)?|\.\d+))F((?:\d+(?:\.\d*)?|\.\d+))$");
        if (!probe.Success || _incremental) { lines.Add("error:20"); return; }
        double scale = _inches ? 25.4 : 1;
        double targetZ = double.Parse(probe.Groups[1].Value, CultureInfo.InvariantCulture) * scale + _g54[2];
        double feed = double.Parse(probe.Groups[2].Value, CultureInfo.InvariantCulture) * scale;
        if (!double.IsFinite(targetZ) || !double.IsFinite(feed)) { lines.Add("error:2"); return; }
        if (feed <= 0) { lines.Add("error:22"); return; }
        if (Math.Abs(targetZ - _machine[2]) < 1e-9) { lines.Add("error:33"); return; }
        _programFeed = feed;
        _probeMode = true;
        if (_probeSurface is { } triggered && _machine[2] <= triggered + ProbeContactEpsilon)
        {
            _state = "Alarm";
            lines.Add("ALARM:4");
            lines.Add("ok");
            return;
        }
        bool contact = _probeSurface is { } plate && targetZ <= plate + ProbeContactEpsilon;
        var trigger = (double[])_machine.Clone();
        trigger[2] = contact ? _probeSurface!.Value : targetZ;
        var stop = (double[])trigger.Clone();
        if (contact) stop[2] = Math.Max(targetZ, trigger[2] - ProbeOvershoot);
        StartMotion(stop, "Run", acknowledgeAtEnd: true, finish: completion =>
        {
            _probePosition = trigger;
            _probeSucceeded = contact;
            if (!contact)
            {
                _state = "Alarm";
                completion.Add("ALARM:5");
            }
            completion.Add($"[PRB:{Coordinates(trigger)}:{(contact ? 1 : 0)}]");
            completion.Add("ok");
        });
        // GRBL does not apply the feed override to probe cycles by default.
        _feed = feed;
        _feedKind = FeedKind.Fixed;
    }

    private void StartMotion(double[] target, string state, bool acknowledgeAtEnd, TimeSpan? requestedDuration = null, Action<List<string>>? finish = null)
    {
        CancelMotion();
        _state = state;
        _motionState = state;
        var cancellation = new CancellationTokenSource();
        _motionCancellation = cancellation;
        var version = _motionVersion;
        var start = (double[])_machine.Clone();
        var duration = requestedDuration ?? (MotionDuration > TimeSpan.Zero ? MotionDuration : TimeSpan.FromMilliseconds(20));
        _motionTask = Task.Run(async () =>
        {
            try
            {
                for (var step = 1; step <= 20; step++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, duration.TotalMilliseconds / 20)), cancellation.Token).ConfigureAwait(false);
                    while (true)
                    {
                        lock (_gate)
                        {
                            if (!_open || version != _motionVersion) return;
                            if (!_held)
                            {
                                for (var axis = 0; axis < 3; axis++)
                                    _machine[axis] = start[axis] + (target[axis] - start[axis]) * step / 20;
                                break;
                            }
                        }
                        await Task.Delay(20, cancellation.Token).ConfigureAwait(false);
                    }
                }
                var completionLines = new List<string>();
                while (true)
                {
                    lock (_gate)
                    {
                        if (!_open || version != _motionVersion) return;
                        if (!_held)
                        {
                            _state = "Idle";
                            _feed = 0;
                            _motionCancellation = null;
                            if (finish is not null) finish(completionLines);
                            else if (acknowledgeAtEnd) completionLines.Add("ok");
                            if (_plannedMoves.TryDequeue(out var nextMove))
                            {
                                StartMotion(nextMove.Target, nextMove.State, acknowledgeAtEnd: false, nextMove.Duration);
                                _feed = nextMove.Feed;
                                _feedKind = nextMove.Kind;
                            }
                            else _plannerEnd = null;
                            while (_queuedCommands.TryPeek(out var next) && !MustWaitForPlanner(next))
                            {
                                _queuedCommands.Dequeue();
                                ProcessCommand(next, completionLines);
                            }
                            break;
                        }
                    }
                    await Task.Delay(20, cancellation.Token).ConfigureAwait(false);
                }
                foreach (var line in completionLines) Emit(line);
            }
            catch (OperationCanceledException) { }
            finally { cancellation.Dispose(); }
        });
    }

    /// <summary>
    /// A jog segment planned behind a running jog takes about as long as GRBL would need at its
    /// feed (limited by $110–$112), so a streamed continuous jog moves at its commanded speed. It is
    /// never longer than <see cref="MotionDuration"/>, which still times a jog started from Idle.
    /// </summary>
    private TimeSpan JogDuration(double[] origin, double[] target, double feed)
    {
        double distance = Math.Sqrt(Enumerable.Range(0, 3).Sum(axis => Math.Pow(target[axis] - origin[axis], 2)));
        double rate = feed;
        for (var axis = 0; axis < 3; axis++)
        {
            double travel = Math.Abs(target[axis] - origin[axis]);
            if (travel > 0 && _settings.TryGetValue(110 + axis, out double maximum) && maximum > 0) rate = Math.Min(rate, maximum * distance / travel);
        }
        var longest = MotionDuration > TimeSpan.Zero ? MotionDuration : TimeSpan.FromMilliseconds(20);
        if (!(rate > 0) || !(distance > 0)) return TimeSpan.FromMilliseconds(1);
        double milliseconds = Math.Clamp(distance / rate * 60000, 1, Math.Max(1, longest.TotalMilliseconds));
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private void CancelMotion()
    {
        _motionVersion++;
        try { _motionCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        _motionCancellation = null;
        _held = false;
        _feed = 0;
    }

    private void Reset(List<string> lines)
    {
        var wasMoving = _state is "Jog" or "Run" or "Home" or "Hold:1";
        CancelMotion();
        _queuedCommands.Clear();
        _plannedMoves.Clear();
        _plannerEnd = null;
        _input.Clear();
        _inches = false;
        _incremental = false;
        _motionMode = 0;
        _probeMode = false;
        _toolNumber = 0;
        _programFeed = _spindle = 0;
        _spindleOn = _spindleCounterClockwise = _flood = false;
        _feedOverride = _rapidOverride = _spindleOverride = 100;
        _state = wasMoving || _state == "Alarm" ? "Alarm" : "Idle";
        lines.Add("Grbl 1.1h ['$' for help]");
        if (_state == "Alarm") lines.Add("[MSG:'$H'|'$X' to unlock]");
    }

    private void Override(byte value)
    {
        // GRBL limits feed and spindle overrides to 10–200%; rapid has three fixed levels.
        static int Clamp(int percent) => Math.Clamp(percent, 10, 200);
        switch (value)
        {
            case 0x90: _feedOverride = 100; break;
            case 0x91: _feedOverride = Clamp(_feedOverride + 10); break;
            case 0x92: _feedOverride = Clamp(_feedOverride - 10); break;
            case 0x93: _feedOverride = Clamp(_feedOverride + 1); break;
            case 0x94: _feedOverride = Clamp(_feedOverride - 1); break;
            case 0x95: _rapidOverride = 100; break;
            case 0x96: _rapidOverride = 50; break;
            case 0x97: _rapidOverride = 25; break;
            case 0x99: _spindleOverride = 100; break;
            case 0x9A: _spindleOverride = Clamp(_spindleOverride + 10); break;
            case 0x9B: _spindleOverride = Clamp(_spindleOverride - 10); break;
            case 0x9C: _spindleOverride = Clamp(_spindleOverride + 1); break;
            case 0x9D: _spindleOverride = Clamp(_spindleOverride - 1); break;
        }
    }

    // Real GRBL alternates WCO and Ov between reports; sending both in every
    // report keeps an unchanged Idle report identical, as tests compare them.
    private string Status()
    {
        double inch = _settings[13] == 1 ? 25.4 : 1;
        double scale = _feedKind switch { FeedKind.Rapid => _rapidOverride / 100.0, FeedKind.Feed => _feedOverride / 100.0, _ => 1 };
        double feed = _held ? 0 : _feed * scale / inch;
        double spindle = _spindleOn ? _spindle * _spindleOverride / 100.0 : 0;
        if (_settings.TryGetValue(30, out double maximum) && maximum > 0) spindle = Math.Min(spindle, maximum);
        var status = new StringBuilder($"<{_state}|MPos:{Coordinates(_machine)}|FS:{Number(feed)},{Number(spindle)}");
        string pins = InputPins();
        if (pins.Length > 0) status.Append("|Pn:").Append(pins);
        status.Append("|WCO:").Append(Coordinates(_g54));
        status.Append(CultureInfo.InvariantCulture, $"|Ov:{_feedOverride},{_rapidOverride},{_spindleOverride}");
        string accessories = (_spindleOn ? _spindleCounterClockwise ? "C" : "S" : "") + (_flood ? "F" : "");
        if (accessories.Length > 0) status.Append("|A:").Append(accessories);
        return status.Append('>').ToString();
    }

    private string InputPins()
    {
        string requested = (TestInputPins ?? "").ToUpperInvariant();
        // The clip and plate close the probe circuit while the bit rests on the plate.
        if (_probeSurface is { } surface && _machine[2] <= surface + ProbeContactEpsilon) requested += "P";
        return string.Concat("XYZPDHRS".Where(requested.Contains));
    }

    private string Coordinates(double[] values) => string.Join(",", values.Select(value => (value / (_settings[13] == 1 ? 25.4 : 1)).ToString(_settings[13] == 1 ? "0.0000" : "0.000", CultureInfo.InvariantCulture)));
    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Normalize(string command) => string.Concat(command.Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant();

    private void Emit(string line)
    {
        if (LineReceived is not { } handlers) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try { handler(line); }
            catch { /* The simulator receive loop follows serial transport semantics. */ }
        }
    }

    /// <summary>Force a controller state for tests without transmitting a command.</summary>
    public void SetStatusForTest(string state)
    {
        lock (_gate)
        {
            CancelMotion();
            _plannedMoves.Clear();
            _queuedCommands.Clear();
            _plannerEnd = null;
            _state = state;
        }
    }

    /// <summary>Simulate an unplugged serial device.</summary>
    public void InjectFault(Exception? error = null)
    {
        lock (_gate)
        {
            CancelMotion();
            _open = false;
            _input.Clear();
            _queuedCommands.Clear();
            _plannedMoves.Clear();
            _plannerEnd = null;
        }
        Faulted?.Invoke(error ?? new IOException("Simulated serial device disconnected."));
    }

    public async Task CloseAsync()
    {
        Task? motion;
        lock (_gate)
        {
            var wasMoving = _state is "Jog" or "Run" or "Home";
            _open = false;
            _input.Clear();
            _queuedCommands.Clear();
            _plannedMoves.Clear();
            _plannerEnd = null;
            CancelMotion();
            if (wasMoving) _state = "Alarm";
            motion = _motionTask;
            _motionTask = null;
        }
        if (motion is not null) await motion.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await CloseAsync().ConfigureAwait(false);
    }
}
