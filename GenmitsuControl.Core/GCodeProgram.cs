using System.Globalization;
using System.Text;

namespace GenmitsuControl.Core;

public readonly record struct ToolpathSegment(AxisPosition Start, AxisPosition End, bool Rapid, int SourceLine);
internal readonly record struct GCodePreviewInterval(double EndSeconds, int SegmentIndex);

/// <summary>A validated GRBL program. All geometry is in millimetres; this is a toolpath, not a stock-removal simulation.</summary>
public sealed class GCodeProgram
{
    private readonly GCodeStorage<GCodePreviewInterval> _previewIntervals;
    private readonly GCodeStorage<MotionProfile>? _motionProfiles;
    private readonly AxisPosition _startPosition;
    private readonly AxisPosition _endPosition;
    internal AxisPosition StartPosition => _startPosition;
    public string Name { get; }
    public string SourceText { get; }
    public IReadOnlyList<GCodeLine> Lines { get; }
    public IReadOnlyList<ToolpathSegment> Segments { get; }
    public AxisPosition Min { get; }
    public AxisPosition Max { get; }
    /// <summary>Estimated programmed motion and dwell at 100% overrides.</summary>
    public TimeSpan EstimatedDuration { get; }
    public AxisPosition? RapidRates { get; }
    public GrblMotionSettings? MotionSettings { get; }
    internal bool CanReuseAt(AxisPosition start, AxisPosition? rapidRates, GrblMotionSettings? motionSettings = null) =>
        _startPosition == start && RapidRates == rapidRates && MotionSettings == motionSettings;
    public bool UsesInches { get; }
    /// <summary>The optional single tool number declared by the file. GRBL tracks this value without changing tools.</summary>
    public int? ToolNumber { get; }
    /// <summary>An initial M6 was converted into manual tool setup before starting; it is never sent to GRBL.</summary>
    public bool RequiresInitialToolSetup { get; }
    /// <summary>The import preview has an assumed initial origin; reparse with the actual work position before running.</summary>
    public bool RequiresStartPosition { get; private set; }
    internal GCodeProgram WithVerifiedStart()
    {
        if (!RequiresStartPosition) return this;
        // Source, geometry and timing are immutable. The preview stays independently usable.
        var verified = (GCodeProgram)MemberwiseClone();
        verified.RequiresStartPosition = false;
        return verified;
    }
    public bool HasMotion => Segments.Count > 0;

    internal GCodeProgram(string name, string sourceText, GCodeStorage<GCodeLine> lines, GCodeStorage<ToolpathSegment> segments,
        AxisPosition min, AxisPosition max, double seconds, bool usesInches, bool requiresStartPosition,
        int? toolNumber, bool requiresInitialToolSetup, GCodeStorage<GCodePreviewInterval> previewIntervals, AxisPosition startPosition, AxisPosition endPosition, AxisPosition? rapidRates,
        GrblMotionSettings? motionSettings, GCodeStorage<MotionProfile>? motionProfiles)
    {
        Name = name;
        SourceText = sourceText;
        Lines = lines;
        Segments = segments;
        Min = min;
        Max = max;
        EstimatedDuration = TimeSpan.FromSeconds(seconds);
        RapidRates = rapidRates;
        MotionSettings = motionSettings;
        _motionProfiles = motionProfiles;
        UsesInches = usesInches;
        RequiresStartPosition = requiresStartPosition;
        ToolNumber = toolNumber;
        RequiresInitialToolSetup = requiresInitialToolSetup;
        _previewIntervals = previewIntervals;
        _startPosition = startPosition;
        _endPosition = endPosition;
    }

    /// <summary>
    /// Samples the estimated job timeline, honoring modal feed rates, rapid estimates and stationary dwells.
    /// Times outside the job are clamped. Lookup is logarithmic even for large toolpaths.
    /// </summary>
    public AxisPosition GetPreviewPosition(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero) return _startPosition;
        if (elapsed >= EstimatedDuration || _previewIntervals.Count == 0) return _endPosition;
        double seconds = elapsed.TotalSeconds;
        int low = 0, high = _previewIntervals.Count - 1;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_previewIntervals[middle].EndSeconds < seconds) low = middle + 1;
            else high = middle;
        }
        var interval = _previewIntervals[low];
        // A negative index is a dwell after ~index segments; no duplicate position objects are needed.
        if (interval.SegmentIndex < 0)
            return interval.SegmentIndex == -1 ? _startPosition : Segments[-interval.SegmentIndex - 2].End;
        double startSeconds = low == 0 ? 0 : _previewIntervals[low - 1].EndSeconds;
        int segmentIndex = interval.SegmentIndex;
        double progress;
        if (_motionProfiles is not null)
        {
            double segmentPosition = _motionProfiles[low].SegmentAt(Math.Max(0, seconds - startSeconds));
            segmentIndex = Math.Min((int)segmentPosition, Segments.Count - 1);
            progress = segmentPosition - segmentIndex;
        }
        else progress = Math.Clamp((seconds - startSeconds) / (interval.EndSeconds - startSeconds), 0, 1);
        var segment = Segments[segmentIndex];
        return new AxisPosition(segment.Start.X + (segment.End.X - segment.Start.X) * progress,
            segment.Start.Y + (segment.End.Y - segment.Start.Y) * progress,
            segment.Start.Z + (segment.End.Z - segment.Start.Z) * progress);
    }
}

/// <summary>
/// Validates the deliberately limited GRBL subset used by file jobs. Unsupported words are rejected rather than
/// omitted. One validated initial M6 becomes manual tool setup before starting instead of a GRBL command.
/// Comments and line numbers are removed from transmitted commands; source line numbers remain available.
/// </summary>
public static class GCodeParser
{
    public const int MaximumFileCharacters = 128 * 1024 * 1024;
    public const int MaximumSourceLines = 5_000_000;
    public const int MaximumSegments = 5_000_000;
    private const double MaximumCoordinate = 1_000_000;
    private const double RapidMillimetersPerMinute = 1000;
    // Stock GRBL 1.1h nuts_bolts.c represents a dwell as a uint16 count of 50 ms ticks.
    internal const double MaximumDwellSeconds = ushort.MaxValue / 20d;
    internal static double FirmwareDwellSeconds(double seconds) => Math.Ceiling((float)seconds * 20f) / 20d;
    private const double TwoPi = 2 * Math.PI;

    public static AxisPosition? GetRapidRates(IReadOnlyDictionary<int, double> settings) =>
        settings.TryGetValue(110, out var x) && settings.TryGetValue(111, out var y) && settings.TryGetValue(112, out var z)
        && ValidRate(x) && ValidRate(y) && ValidRate(z) ? new(x, y, z) : null;

    private static bool ValidRate(double rate) => double.IsFinite(rate) && rate > 0;

    public static GrblMotionSettings? GetMotionSettings(IReadOnlyDictionary<int, double> settings) =>
        settings.TryGetValue(120, out var x) && settings.TryGetValue(121, out var y) && settings.TryGetValue(122, out var z)
        && ValidRate(x) && ValidRate(y) && ValidRate(z) && settings.TryGetValue(11, out var junction)
        && double.IsFinite(junction) && junction >= 0 && settings.TryGetValue(12, out var arc) && ValidRate(arc)
        && settings.TryGetValue(32, out var laser) && laser is 0 or 1 ? new(new(x, y, z), junction, arc, laser == 1) : null;

    public static GCodeProgram Parse(string text, string fileName, AxisPosition? startPosition = null, CancellationToken cancellationToken = default,
        AxisPosition? rapidRates = null, GrblMotionSettings? motionSettings = null) =>
        ParseCore(text, fileName, startPosition, cancellationToken, rapidRates, motionSettings, null);

    public static GCodeProgram Retime(GCodeProgram program, AxisPosition? rates, GrblMotionSettings? settings, CancellationToken token = default) =>
        ParseCore(program.SourceText, program.Name, program.RequiresStartPosition ? null : program.StartPosition, token, rates, settings, program);

    private static GCodeProgram ParseCore(string text, string fileName, AxisPosition? startPosition, CancellationToken cancellationToken,
        AxisPosition? rapidRates, GrblMotionSettings? motionSettings, GCodeProgram? geometry)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(fileName);
        cancellationToken.ThrowIfCancellationRequested();
        if (text.Length > MaximumFileCharacters)
            throw new FormatException("The G-code file exceeds the 128 MiB text limit.");
        if (startPosition is not null && !ValidPosition(startPosition))
            throw new ArgumentOutOfRangeException(nameof(startPosition), "Starting coordinates must be finite and within ±1,000,000 mm.");
        if (rapidRates is not null && !(ValidRate(rapidRates.X) && ValidRate(rapidRates.Y) && ValidRate(rapidRates.Z)))
            throw new ArgumentOutOfRangeException(nameof(rapidRates), "Rapid rates must be finite and positive.");
        if (motionSettings is { } limits && (!(ValidRate(limits.Acceleration.X) && ValidRate(limits.Acceleration.Y) && ValidRate(limits.Acceleration.Z))
            || !double.IsFinite(limits.JunctionDeviation) || limits.JunctionDeviation < 0 || !ValidRate(limits.ArcTolerance)))
            throw new ArgumentOutOfRangeException(nameof(motionSettings), "Invalid GRBL motion limits.");

        var lines = (GCodeStorage<GCodeLine>?)geometry?.Lines ?? new GCodeStorage<GCodeLine>();
        var segments = (GCodeStorage<ToolpathSegment>?)geometry?.Segments ?? new GCodeStorage<ToolpathSegment>();
        int segmentCount = 0;
        var previewIntervals = new GCodeStorage<GCodePreviewInterval>();
        var profiles = motionSettings is null ? null : new GCodeStorage<MotionProfile>();
        var position = startPosition ?? new AxisPosition(0, 0, 0);
        var initialPosition = position;
        double minX = double.PositiveInfinity, minY = minX, minZ = minX;
        double maxX = double.NegativeInfinity, maxY = maxX, maxZ = maxX;
        bool? inches = null, absolute = null;
        int? motion = null;
        int? selectedTool = null;
        double? feed = null;
        bool speedSet = false, usedInches = false, ended = false, requiresStart = false;
        bool requiresInitialToolSetup = false, motionStarted = false, outputEverEnabled = false;
        bool knownX = startPosition is not null, knownY = knownX;
        double seconds = 0;
        int sourceLine = 0;
        var planner = motionSettings is null ? null : new GrblTimePlanner(motionSettings, rapidRates,
            (profile, duration) => AddTime((int)profile.PreviewStart, duration, profile));
        int spindleMode = 5, coolantMode = 9;
        double spindleSpeed = 0;

        void Include(AxisPosition p)
        {
            minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y); minZ = Math.Min(minZ, p.Z);
            maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y); maxZ = Math.Max(maxZ, p.Z);
        }

        void AddTime(int segmentIndex, double duration, MotionProfile profile = default)
        {
            if (duration <= 0) return;
            double endSeconds = seconds + duration;
            // Sub-resolution moves must not create a zero-width interval after a long dwell.
            if (endSeconds <= seconds) return;
            seconds = endSeconds;
            previewIntervals.Append(new(seconds, segmentIndex));
            profiles?.Append(profile);
            if (!double.IsFinite(seconds) || seconds > TimeSpan.MaxValue.TotalSeconds - 1)
                throw Error(sourceLine, "Estimated duration is too large.");
        }

        void AddSegment(AxisPosition end, bool rapid, double duration)
        {
            if ((segmentCount & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (segmentCount >= MaximumSegments)
                throw Error(sourceLine, $"Toolpath exceeds the {MaximumSegments:N0} segment limit.");
            if (!ValidPosition(end)) throw Error(sourceLine, "Coordinates must stay within ±1,000,000 mm.");
            if (segmentCount == 0) Include(position);
            Include(end);
            if (geometry is null) segments.Append(new(position, end, rapid, sourceLine));
            segmentCount++;
            if (planner is null) AddTime(segmentCount - 1, duration);
            position = end;
        }

        var words = new List<Word>(16);
        var values = new WordValues();
        var groups = new HashSet<string>();
        var canonical = new StringBuilder(80);
        var commentBuffer = new StringBuilder();
        int sourceOffset = 0;
        while (sourceOffset < text.Length)
        {
            if ((sourceLine & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            int rawStart = sourceOffset;
            int relativeEnd = text.AsSpan(sourceOffset).IndexOfAny('\r', '\n');
            int rawLength = relativeEnd < 0 ? text.Length - sourceOffset : relativeEnd;
            sourceOffset += rawLength;
            if (sourceOffset < text.Length && text[sourceOffset++] == '\r' && sourceOffset < text.Length && text[sourceOffset] == '\n') sourceOffset++;
            var raw = text.AsSpan(rawStart, rawLength);
            sourceLine++;
            if (sourceLine > MaximumSourceLines) throw Error(sourceLine, $"File exceeds {MaximumSourceLines:N0} source lines.");
            if (raw.Length > 4096) throw Error(sourceLine, "Source line exceeds 4096 characters.");
            var code = RemoveComments(raw, sourceLine, commentBuffer).Trim();
            if (code.Length == 0 || code.SequenceEqual("%")) continue;
            if (ended) throw Error(sourceLine, "Commands after M2/M30 are not supported. Remove the trailing commands.");
            ReadWords(code, sourceLine, words);
            values.Clear();
            groups.Clear();
            canonical.Clear();
            bool dwell = false, endProgram = false, enableOutput = false, enableCoolant = false, initialToolChange = false;
            int? explicitMotion = null;
            int? blockSpindle = null, blockCoolant = null;
            int? previousMotion = motion;

            foreach (var word in words)
            {
                var letter = word.Letter;
                var value = word.Value;
                if (letter == 'G')
                {
                    if (value != Math.Truncate(value)) throw Error(sourceLine, $"G{code.Slice(word.NumberStart, word.NumberLength).ToString()} is not supported.");
                    string group;
                    switch (value)
                    {
                        case 0: case 1: case 2: case 3:
                            group = "motion"; explicitMotion = motion = (int)value; break;
                        case 4: group = "non-modal"; dwell = true; break;
                        case 17: group = "plane"; break;
                        case 20: case 21: group = "units"; inches = value == 20; usedInches |= inches.Value; break;
                        case 90: case 91: group = "distance"; absolute = value == 90; break;
                        case 94: group = "feed mode"; break;
                        case 54: group = "work coordinates"; break;
                        case 40: case 49: case 80:
                            if (segmentCount > 0) throw Error(sourceLine, $"G{value:0} cancellation is supported only before the first move.");
                            group = value == 40 ? "cutter compensation" : value == 49 ? "tool offset" : "motion";
                            if (value == 80) explicitMotion = motion = 80;
                            break;
                        default: throw Error(sourceLine, $"G{code.Slice(word.NumberStart, word.NumberLength).ToString()} is not supported by file jobs.");
                    }
                    if (!groups.Add(group)) throw Error(sourceLine, $"Conflicting G codes in the {group} group.");
                }
                else if (letter == 'M')
                {
                    string group;
                    switch (value)
                    {
                        case 3: case 4: case 5: group = "spindle"; blockSpindle = (int)value; enableOutput = value != 5; break;
                        case 8: case 9: group = "coolant"; blockCoolant = (int)value; enableCoolant = value == 8; break;
                        case 6: group = "tool change"; initialToolChange = true; break;
                        case 2: case 30: group = "program end"; endProgram = true; break;
                        default: throw Error(sourceLine, $"M{code.Slice(word.NumberStart, word.NumberLength).ToString()} is not supported by file jobs.");
                    }
                    if (!groups.Add(group)) throw Error(sourceLine, $"Conflicting M codes in the {group} group.");
                }
                else
                {
                    if (!"XYZIJRFSNPT".Contains(letter)) throw Error(sourceLine, $"The {letter} word is not supported by file jobs.");
                    if (!values.TryAdd(letter, value)) throw Error(sourceLine, $"Duplicate {letter} word.");
                    if (letter == 'N' && (value < 0 || value > 9_999_999 || value != Math.Truncate(value)))
                        throw Error(sourceLine, "N line numbers must be integers between 0 and 9999999.");
                }
                if (letter != 'N' && !(letter == 'M' && value == 6))
                    canonical.Append(letter).Append(code.Slice(word.NumberStart, word.NumberLength));
            }
            if (values.TryGetValue('T', out var tool))
            {
                // GRBL retains T metadata (0..255) but has no automatic tool change command:
                // https://github.com/gnea/grbl/blob/master/grbl/gcode.c (MAX_TOOL_NUMBER and Select tool).
                if (tool < 0 || tool > 255 || tool != Math.Truncate(tool))
                    throw Error(sourceLine, "T tool numbers must be integers between 0 and 255.");
                if (selectedTool is not null && selectedTool != (int)tool)
                    throw Error(sourceLine, "Multiple tools are not supported. Export each tool as a separate file.");
                if (selectedTool is null && segmentCount > 0)
                    throw Error(sourceLine, "Declare the tool before the first move. Mid-job tool selection is not supported.");
                selectedTool = (int)tool;
            }
            if (initialToolChange)
            {
                if (requiresInitialToolSetup)
                    throw Error(sourceLine, "Only one initial M6 is supported. Export later tool changes as separate files.");
                if (motionStarted || outputEverEnabled)
                    throw Error(sourceLine, "M6 is supported only for initial manual tool setup, before motion or enabling spindle/laser/coolant.");
                if (selectedTool is null)
                    throw Error(sourceLine, "Initial M6 requires a T tool number on the same or an earlier line.");
                // Keep this conversion narrow and independent of word order. Even an output-off or modal
                // command must be a separate block so M6 never hides another operation's sequencing.
                if (words.Any(word => word.Letter is not ('N' or 'T') && !(word.Letter == 'M' && word.Value == 6)))
                    throw Error(sourceLine, "Initial M6 can share a block only with T and N words. Put other commands on separate lines.");
                requiresInitialToolSetup = true;
            }
            // A separate M6 line becomes setup metadata only, but it must be validated before being omitted.
            if (canonical.Length == 0) continue;
            if (canonical.Length > 79) throw Error(sourceLine, "Command exceeds GRBL's 79-character line limit after comments and spaces are removed.");
            outputEverEnabled |= enableOutput || enableCoolant;
            if (values.TryGetValue('S', out var speed))
            {
                if (speed < 0 || speed > 1_000_000) throw Error(sourceLine, "S output speed must be between 0 and 1000000.");
                speedSet = true;
            }
            if (enableOutput && !speedSet) throw Error(sourceLine, "Set an explicit S output speed before or with M3/M4.");
            if (values.TryGetValue('F', out var requestedFeed))
            {
                if (inches is null) throw Error(sourceLine, "Declare units with G20 or G21 before setting F.");
                feed = requestedFeed * (inches.Value ? 25.4 : 1);
                if (feed <= 0 || feed > 1_000_000) throw Error(sourceLine, "F feed rate must be positive and at most 1000000 mm/min.");
            }

            bool hasAxes = values.ContainsKey('X') || values.ContainsKey('Y') || values.ContainsKey('Z');
            bool hasArc = values.ContainsKey('I') || values.ContainsKey('J') || values.ContainsKey('R');
            bool changedSpeed = values.TryGetValue('S', out var newSpeed) && newSpeed != spindleSpeed;
            bool laserSync = motionSettings?.LaserMode == true && !hasAxes && spindleMode == 3
                && (previousMotion is 1 or 2 or 3) != (motion is 1 or 2 or 3);
            if (dwell || blockSpindle.HasValue && blockSpindle != spindleMode || blockCoolant.HasValue && blockCoolant != coolantMode
                || spindleMode != 5 && (laserSync || changedSpeed && (motionSettings?.LaserMode != true || !hasAxes)))
                planner?.Flush();
            if (values.ContainsKey('S')) spindleSpeed = newSpeed;
            spindleMode = blockSpindle ?? spindleMode;
            coolantMode = blockCoolant ?? coolantMode;
            motionStarted |= hasAxes || hasArc || explicitMotion is 0 or 1 or 2 or 3;
            if (dwell)
            {
                if (hasAxes || hasArc || explicitMotion is not null) throw Error(sourceLine, "G4 dwell cannot share a block with motion.");
                if (!values.TryGetValue('P', out var delay) || delay < 0 || delay > MaximumDwellSeconds)
                    throw Error(sourceLine, "G4 requires P seconds between 0 and 3276.75. Split longer dwells across multiple G4 commands.");
                AddTime(~segmentCount, planner is null ? delay : FirmwareDwellSeconds(delay));
            }
            else if (values.ContainsKey('P')) throw Error(sourceLine, "P is supported only with G4 dwell.");

            if (hasAxes || hasArc)
            {
                if (inches is null || absolute is null)
                    throw Error(sourceLine, "Declare units (G20/G21) and positioning (G90/G91) before the first move.");
                if (motion is null or 80) throw Error(sourceLine, "Specify G0, G1, G2 or G3 before axis movement.");
                if (motion != 0 && feed is null) throw Error(sourceLine, "Set an explicit positive F feed rate before cutting moves.");
                double scale = inches.Value ? 25.4 : 1;
                double Destination(char axis, double current) => values.TryGetValue(axis, out var value)
                    ? (absolute.Value ? 0 : current) + value * scale : current;
                var target = new AxisPosition(Destination('X', position.X), Destination('Y', position.Y), Destination('Z', position.Z));
                if (!ValidPosition(target)) throw Error(sourceLine, "Coordinates must stay within ±1,000,000 mm.");
                requiresStart |= startPosition is null;

                if (motion is 0 or 1)
                {
                    if (hasArc) throw Error(sourceLine, "I, J and R are only supported with G2/G3 arcs.");
                    double minutes = motion == 0 && rapidRates is not null
                        ? Math.Max(Math.Abs(target.X - position.X) / rapidRates.X,
                            Math.Max(Math.Abs(target.Y - position.Y) / rapidRates.Y, Math.Abs(target.Z - position.Z) / rapidRates.Z))
                        : Distance(position, target) / (motion == 0 ? RapidMillimetersPerMinute : feed!.Value);
                    AddSegment(target, motion == 0, minutes * 60);
                    planner?.Add(segments[segmentCount - 1].Start, target, motion == 0
                        ? rapidRates is null ? RapidMillimetersPerMinute : double.PositiveInfinity
                        : feed!.Value, segmentCount - 1, segmentCount);
                }
                else
                {
                    if (!values.ContainsKey('X') && !values.ContainsKey('Y'))
                        throw Error(sourceLine, "GRBL requires an X or Y endpoint on every G17 arc. For a full circle, repeat the starting X or Y in absolute mode, or use X0 in incremental mode.");
                    if (!knownX || !knownY)
                        throw Error(sourceLine, "The arc start is unknown. First position X and Y in G90, or supply a known starting work position.");
                    if (!hasArc) throw Error(sourceLine, "G2/G3 requires I/J center offsets or an R radius.");
                    var arcStart = position;
                    var arc = CalculateArc(position, target, values, scale, motion == 2, sourceLine);
                    // Bounds include the exact cardinal extrema, which may fall between preview segments.
                    for (int cardinal = 0; cardinal < 4; cardinal++)
                    {
                        double angle = cardinal * Math.PI / 2;
                        double offset = motion == 2 ? arc.StartAngle - angle : angle - arc.StartAngle;
                        offset = (offset % TwoPi + TwoPi) % TwoPi;
                        if (offset <= arc.Sweep + 1e-12)
                        {
                            var extreme = new AxisPosition(arc.CenterX + arc.Radius * Math.Cos(angle),
                                arc.CenterY + arc.Radius * Math.Sin(angle), arcStart.Z + (target.Z - arcStart.Z) * offset / arc.Sweep);
                            if (!ValidPosition(extreme)) throw Error(sourceLine, "Arc exceeds the ±1,000,000 mm coordinate limit.");
                            Include(extreme);
                        }
                    }
                    // At most 5 degrees per segment, tightened to a 0.1 mm chord error for larger radii.
                    var angleStep = Math.Min(Math.PI / 36, 2 * Math.Acos(Math.Clamp(1 - 0.1 / arc.Radius, -1, 1)));
                    var count = Math.Max(1, (int)Math.Ceiling(arc.Sweep / angleStep));
                    if (count > MaximumSegments - segmentCount)
                        throw Error(sourceLine, $"Arc exceeds the {MaximumSegments:N0} toolpath segment limit.");
                    // Time uses true helical arc length, independent of preview tessellation chord length.
                    double segmentDuration = Math.Sqrt(Math.Pow(arc.Radius * arc.Sweep, 2) + Math.Pow(target.Z - arcStart.Z, 2)) / feed!.Value * 60 / count;
                    int firstSegment = segmentCount;
                    for (int i = 1; i <= count; i++)
                    {
                        double progress = (double)i / count;
                        double angle = arc.StartAngle + (motion == 2 ? -1 : 1) * arc.Sweep * progress;
                        var end = i == count ? target : new AxisPosition(arc.CenterX + arc.Radius * Math.Cos(angle),
                            arc.CenterY + arc.Radius * Math.Sin(angle), arcStart.Z + (target.Z - arcStart.Z) * progress);
                        AddSegment(end, false, segmentDuration);
                    }
                    if (planner is not null)
                    {
                        // mc_arc uses the controller's $12 chord tolerance. Plan these chords and map
                        // each one onto the preview independently of the display's tessellation.
                        double tolerance = motionSettings!.ArcTolerance;
                        double divisor = Math.Sqrt(tolerance * (2 * arc.Radius - tolerance));
                        double chordCount = divisor > 0 ? Math.Max(1, Math.Floor(.5 * arc.Sweep * arc.Radius / divisor)) : 1;
                        if (chordCount > ushort.MaxValue)
                            throw Error(sourceLine, "Arc requires more chords than GRBL's 16-bit segment count. Split it into shorter arcs.");
                        var previous = arcStart;
                        double mappedStart = firstSegment;
                        for (int i = 1; i <= (int)chordCount; ++i)
                        {
                            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                            double fraction = i / chordCount;
                            double angle = arc.StartAngle + (motion == 2 ? -1 : 1) * arc.Sweep * fraction;
                            var next = i == (int)chordCount ? target : new AxisPosition(arc.CenterX + arc.Radius * Math.Cos(angle),
                                arc.CenterY + arc.Radius * Math.Sin(angle), arcStart.Z + (target.Z - arcStart.Z) * fraction);
                            double mappedEnd = firstSegment + fraction * count;
                            planner.Add(previous, next, feed.Value, mappedStart, mappedEnd);
                            previous = next;
                            mappedStart = mappedEnd;
                        }
                    }
                }
                if (absolute.Value)
                {
                    knownX |= values.ContainsKey('X');
                    knownY |= values.ContainsKey('Y');
                }
            }
            else if (explicitMotion is 2 or 3) throw Error(sourceLine, "G2/G3 requires an arc definition on the same line.");

            if (!double.IsFinite(seconds) || seconds > TimeSpan.MaxValue.TotalSeconds - 1)
                throw Error(sourceLine, "Estimated duration is too large.");
            // Most CAM lines are already canonical. Retain a slice of the immutable source instead of
            // allocating a second string for every command; normalized lines retain their exact wire text.
            if (geometry is null) lines.Append(Matches(canonical, raw) ? new GCodeLine(sourceLine, text, rawStart, rawLength) : new GCodeLine(sourceLine, canonical.ToString()));
            ended = endProgram;
        }
        cancellationToken.ThrowIfCancellationRequested();
        planner?.Flush();
        if (lines.Count == 0) throw new FormatException("The file contains no executable G-code.");
        var minimum = double.IsPositiveInfinity(minX) ? position : new AxisPosition(minX, minY, minZ);
        var maximum = double.IsNegativeInfinity(maxX) ? position : new AxisPosition(maxX, maxY, maxZ);
        return new GCodeProgram(Path.GetFileName(fileName), text, lines, segments, minimum, maximum,
            seconds, usedInches, requiresStart, selectedTool, requiresInitialToolSetup, previewIntervals, initialPosition, position, rapidRates, motionSettings, profiles);
    }

    private static bool Matches(StringBuilder canonical, ReadOnlySpan<char> source)
    {
        if (canonical.Length != source.Length) return false;
        for (int i = 0; i < source.Length; i++) if (canonical[i] != source[i]) return false;
        return true;
    }

    private static ReadOnlySpan<char> RemoveComments(ReadOnlySpan<char> raw, int sourceLine, StringBuilder result)
    {
        if (raw.IndexOfAny('(', ')', ';') < 0) return raw;
        result.Clear();
        bool comment = false;
        foreach (char ch in raw)
        {
            if (ch == ';' && !comment) break;
            if (ch == '(')
            {
                if (comment) throw Error(sourceLine, "Nested parentheses in comments are not supported.");
                comment = true;
            }
            else if (ch == ')')
            {
                if (!comment) throw Error(sourceLine, "Unexpected closing comment parenthesis.");
                comment = false;
            }
            else if (!comment) result.Append(ch);
        }
        if (comment) throw Error(sourceLine, "Unclosed parenthesis comment.");
        return result.ToString().AsSpan();
    }

    private readonly record struct Word(char Letter, int NumberStart, int NumberLength, double Value);

    private static void ReadWords(ReadOnlySpan<char> code, int sourceLine, List<Word> words)
    {
        words.Clear();
        int index = 0;
        while (index < code.Length)
        {
            if (char.IsWhiteSpace(code[index])) { index++; continue; }
            char letter = char.ToUpperInvariant(code[index++]);
            if (letter is < 'A' or > 'Z') throw Error(sourceLine, $"Unexpected character '{letter}'. Only plain G-code words are supported.");
            while (index < code.Length && char.IsWhiteSpace(code[index])) index++;
            int start = index;
            if (index < code.Length && code[index] is '+' or '-') index++;
            bool digit = false, dot = false;
            while (index < code.Length)
            {
                char ch = code[index];
                if (ch is >= '0' and <= '9') { digit = true; index++; }
                else if (ch == '.' && !dot) { dot = true; index++; }
                else break;
            }
            var number = code[start..index];
            if (!digit || !double.TryParse(number, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
                throw Error(sourceLine, $"{letter} requires a finite decimal number (scientific notation is not supported).");
            words.Add(new(letter, start, index - start, value));
        }
    }

    /// <summary>One reusable 26-slot word buffer replaces a dictionary and its backing allocations per block.</summary>
    private sealed class WordValues
    {
        private readonly double[] _values = new double[26];
        private uint _present;
        public void Clear() => _present = 0;
        public bool ContainsKey(char letter) => (_present & (1u << (letter - 'A'))) != 0;
        public bool TryAdd(char letter, double value)
        {
            uint bit = 1u << (letter - 'A');
            if ((_present & bit) != 0) return false;
            _present |= bit;
            _values[letter - 'A'] = value;
            return true;
        }
        public bool TryGetValue(char letter, out double value)
        {
            bool present = ContainsKey(letter);
            value = present ? _values[letter - 'A'] : 0;
            return present;
        }
        public double GetValueOrDefault(char letter) => ContainsKey(letter) ? _values[letter - 'A'] : 0;
    }

    private readonly record struct Arc(double CenterX, double CenterY, double Radius, double StartAngle, double Sweep);

    private static Arc CalculateArc(AxisPosition start, AxisPosition end, WordValues words, double scale,
        bool clockwise, int sourceLine)
    {
        bool radiusMode = words.TryGetValue('R', out double radiusWord);
        bool centerMode = words.ContainsKey('I') || words.ContainsKey('J');
        if (radiusMode && centerMode) throw Error(sourceLine, "An arc must use either R or I/J, not both.");
        double centerX, centerY, radius;
        if (radiusMode)
        {
            radius = Math.Abs(radiusWord * scale);
            double dx = end.X - start.X, dy = end.Y - start.Y;
            double chord = Math.Sqrt(dx * dx + dy * dy);
            if (radius <= 0 || radius > MaximumCoordinate || chord < 1e-9 || chord > 2 * radius)
                throw Error(sourceLine, "Invalid R arc radius or endpoints. Full circles require I/J.");
            // GRBL computes the centre from 4*r*r - dx*dx - dy*dy in single precision,
            // after applying work offsets. Near a diameter, rounding can change its sign.
            double coordinateScale = Math.Max(radius, Math.Max(Math.Max(Math.Abs(start.X), Math.Abs(start.Y)),
                Math.Max(Math.Abs(end.X), Math.Abs(end.Y))));
            if (2 * radius - chord <= Math.Max(0.0001, 8 * 1.1920929e-7 * coordinateScale))
                throw Error(sourceLine, "R arc is too close to a semicircle for reliable GRBL positioning. Use I/J center offsets.");
            double offset = Math.Sqrt(Math.Max(0, radius * radius - chord * chord / 4));
            centerX = (start.X + end.X) / 2 - dy / chord * offset;
            centerY = (start.Y + end.Y) / 2 + dx / chord * offset;
            double sweep = Sweep(start, end, centerX, centerY, clockwise);
            if ((radiusWord >= 0 && sweep > Math.PI + 1e-9) || (radiusWord < 0 && sweep < Math.PI - 1e-9))
            {
                centerX = (start.X + end.X) / 2 + dy / chord * offset;
                centerY = (start.Y + end.Y) / 2 - dx / chord * offset;
            }
        }
        else
        {
            centerX = start.X + words.GetValueOrDefault('I') * scale;
            centerY = start.Y + words.GetValueOrDefault('J') * scale;
            radius = Math.Sqrt(Math.Pow(start.X - centerX, 2) + Math.Pow(start.Y - centerY, 2));
            double endRadius = Math.Sqrt(Math.Pow(end.X - centerX, 2) + Math.Pow(end.Y - centerY, 2));
            double difference = Math.Abs(endRadius - radius);
            if (!centerMode || !double.IsFinite(radius) || radius <= 0 || radius > MaximumCoordinate ||
                (difference > 0.005 && (difference > 0.5 || difference > 0.001 * radius)))
                throw Error(sourceLine, "Invalid I/J arc: the center must have equal nonzero radii to the start and end.");
        }
        if (Math.Abs(centerX) > MaximumCoordinate || Math.Abs(centerY) > MaximumCoordinate)
            throw Error(sourceLine, "Arc center exceeds the coordinate limit.");
        return new(centerX, centerY, radius, Math.Atan2(start.Y - centerY, start.X - centerX),
            Sweep(start, end, centerX, centerY, clockwise));
    }

    private static double Sweep(AxisPosition start, AxisPosition end, double x, double y, bool clockwise)
    {
        double sx = start.X - x, sy = start.Y - y, ex = end.X - x, ey = end.Y - y;
        double angle = Math.Atan2(sx * ey - sy * ex, sx * ex + sy * ey);
        double result = clockwise ? -angle : angle;
        // GRBL 1.1 mc_arc treats a directed sweep within this tolerance of zero as a full turn.
        if (result <= 5e-7) result += TwoPi;
        return result;
    }

    private static bool ValidPosition(AxisPosition p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z)
        && Math.Abs(p.X) <= MaximumCoordinate && Math.Abs(p.Y) <= MaximumCoordinate && Math.Abs(p.Z) <= MaximumCoordinate;
    private static double Distance(AxisPosition a, AxisPosition b) => Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2) + Math.Pow(b.Z - a.Z, 2));
    private static FormatException Error(int sourceLine, string message) => new($"Line {sourceLine}: {message}");
}
