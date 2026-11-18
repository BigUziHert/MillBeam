using GenmitsuControl.Core;

namespace GenmitsuControl.Tests;

internal static class GCodeTests
{
    public static Task RunAsync()
    {
        CommentsModalLinesAndSourceNumbers();
        CommandSlicesAndLineBoundaries();
        InchAndIncrementalCoordinates();
        ArcsAndHelices();
        DurationAndStartingPosition();
        GrblMotionTiming();
        FeedTimedPreviewWithDwells();
        SingleToolCamFiles();
        InitialManualToolSetup();
        LargeCamFiles();
        CancelledParsing();
        RejectUnsupportedAndMalformedFiles();
        ValidateLimitsAndImmutability();
        return Task.CompletedTask;
    }

    private static void CommentsModalLinesAndSourceNumbers()
    {
        var program = Parse("%\n(Example)\nN10 g21 g90 g17 g94 g54\nN20 G0 X10 Y20 Z5 ; approach\nG1 Z-1 F120\nX20 Y30\nM5\nM30\n%\n");
        Check(program.Name == "sample.nc", "Filename was not retained.");
        Check(program.Lines.Count == 6 && program.Lines[0] == new GCodeLine(3, "G21G90G17G94G54"), "Comments and N words were not stripped with source numbers retained.");
        Check(program.Segments.Count == 3 && program.Segments[0].Rapid && !program.Segments[1].Rapid, "Linear modal motion was not parsed.");
        Position(program.Segments[^1].End, 20, 30, -1);
        Position(program.Min, 0, 0, -1);
        Position(program.Max, 20, 30, 5);
        Check(program.RequiresStartPosition && program.HasMotion, "Assumed starting position was not flagged.");
    }

    private static void InchAndIncrementalCoordinates()
    {
        var program = Parse("G20 G90\nG0 X1 Y2 Z.5\nG91\nG1 X-.5 Y1 Z-.25 F10\nG21\nX1\n", new AxisPosition(0, 0, 0));
        Check(program.UsesInches && !program.RequiresStartPosition, "Inch/start-position metadata incorrect.");
        Position(program.Segments[0].End, 25.4, 50.8, 12.7);
        Position(program.Segments[1].End, 12.7, 76.2, 6.35);
        Position(program.Segments[2].End, 13.7, 76.2, 6.35);
        // Switching units without an F word must preserve the already-converted feed rate.
        double expected = Distance(program.Segments[0]) / 1000 * 60 + Distance(program.Segments[1]) / 254 * 60 + 1.0 / 254 * 60;
        Near(program.EstimatedDuration.TotalSeconds, expected, 0.00001);
    }

    private static void ArcsAndHelices()
    {
        var ccw = Parse("G21G90\nG0 X10Y0Z0\nG3X0Y10I-10J0F600", new(0, 0, 0));
        Position(ccw.Segments[^1].End, 0, 10, 0);
        Check(ccw.Segments.Count >= 19 && ccw.Segments.Skip(1).All(s => !s.Rapid && s.SourceLine == 3), "Arc tessellation/source mapping missing.");
        Check(ccw.Segments.Skip(1).All(s => s.End.X >= -1e-8 && s.End.Y >= -1e-8), "Counterclockwise arc takes wrong quadrant.");
        Near(ccw.EstimatedDuration.TotalSeconds, 0.6 + Math.PI / 2, 0.00001);

        var clockwise = Parse("G21G90\nG2X0Y-10I-10F600", new(10, 0, 0));
        Check(clockwise.Segments.All(s => s.End.X >= -1e-8 && s.End.Y <= 1e-8), "Clockwise arc takes wrong quadrant.");

        Reject("G21G90\nG0X10Y0\nG3 I-10 Z4 F600", 3);
        Reject("G21G90\nG0X10Y0\nG2 I5 F600", 3);
        Reject("G21G90\nG0X10Y0\nG2X10I5F600\nI5J0", 4);
        Reject("G21G90\nG0X0Y0\nG2X6Y8R5F600", 3);
        var nearCircle = Parse("G21G90\nG3X100Y.00001I-100F600", new(100, 0, 0));
        Check(nearCircle.Min.X < -99.99 && nearCircle.Max.Y > 99.99, "GRBL angular tolerance must produce a full turn.");
        var helix = Parse("G21G90\nG3 X10 I-10 Z4 F600", new(10, 0, 0));
        Position(helix.Segments[^1].End, 10, 0, 4);
        Check(helix.Segments.Count >= 72 && helix.Segments.All(s => s.End.Z >= s.Start.Z), "Helical full circle was not interpolated.");
        Near(helix.EstimatedDuration.TotalSeconds, Math.Sqrt(Math.Pow(20 * Math.PI, 2) + 16) / 10, 0.00001);

        var exactBounds = Parse("G21G90\nG3Y4I-9J-4F600", new(9, 4, 0));
        double exactRadius = Math.Sqrt(97);
        Position(exactBounds.Min, -exactRadius, -exactRadius, 0);
        Position(exactBounds.Max, exactRadius, exactRadius, 0);

        var shortRadius = Parse("G21G90\nG3X0Y10R10F600", new(10, 0, 0));
        var longRadius = Parse("G21G90\nG3X0Y10R-10F600", new(10, 0, 0));
        Near(shortRadius.EstimatedDuration.TotalSeconds, Math.PI / 2, 0.00001);
        Near(longRadius.EstimatedDuration.TotalSeconds, 3 * Math.PI / 2, 0.00001);
        Check(longRadius.Segments.Count > shortRadius.Segments.Count * 2, "Negative R must select the long arc.");

        var anchored = Parse("G21G90\nG0Z5\nG0X10Y0\nG3X0Y10I-10F600");
        Position(anchored.Segments[^1].End, 0, 10, 5);
    }

    private static void DurationAndStartingPosition()
    {
        const string source = "G21G91\nG0X10\nG1Y10F600\nG4P2.5\nS1000M3\nM5M9\nM2";
        var program = Parse(source, new(100, 200, 10));
        Position(program.Segments[0].Start, 100, 200, 10);
        Position(program.Segments[^1].End, 110, 210, 10);
        Near(program.EstimatedDuration.TotalSeconds, 4.1, 0.00001);
        var rapid = GCodeParser.Parse("G21G90\nG0X60Y60Z10", "rapid.nc", rapidRates: new(6000, 3000, 100));
        Near(rapid.EstimatedDuration.TotalSeconds, 6, 0.00001);
        Position(rapid.GetPreviewPosition(TimeSpan.FromSeconds(3)), 30, 30, 5);
        Check(program.SourceText == source && !program.RequiresStartPosition, "Source text or anchored preview metadata was lost.");

        var noMotion = Parse("G21G90G17G94G54G40G49G80\nM5\nG4P1\nM30");
        Check(!noMotion.HasMotion && noMotion.Segments.Count == 0, "Non-motion program reported motion.");
        Near(noMotion.EstimatedDuration.TotalSeconds, 1, 0.00001);
        var fresh = GCodeParser.Parse(program.SourceText, program.Name, new(0, 0, 0));
        Position(fresh.Segments[^1].End, 10, 10, 0);
    }

    private static void GrblMotionTiming()
    {
        var rates = new AxisPosition(6000, 6000, 60);
        var settings = new GrblMotionSettings(new(10, 10, 2), .01, .002, true);
        GCodeProgram Timed(string commands) => GCodeParser.Parse("G21G90\n" + commands, "timing.nc",
            new(0, 0, 0), rapidRates: rates, motionSettings: settings);

        // 10 mm/s maximum feed and 10 mm/s² acceleration over 30 mm. Each ramp
        // takes 1 s and covers 5 mm, with 2 s of cruising between the ramps.
        var line = Timed("G1X30F600");
        Near(line.EstimatedDuration.TotalSeconds, 4, .00001);
        Position(line.GetPreviewPosition(TimeSpan.FromSeconds(.5)), 1.25, 0, 0);
        Position(line.GetPreviewPosition(TimeSpan.FromSeconds(2)), 15, 0, 0);
        Position(line.GetPreviewPosition(TimeSpan.FromSeconds(3.5)), 28.75, 0, 0);
        Near(Timed("G0Z2").EstimatedDuration.TotalSeconds, 2.5, .00001);
        Near(Timed("G1Z2F3000").EstimatedDuration.TotalSeconds, 2.5, .00001);
        Near(Timed("G1X1F0.05").EstimatedDuration.TotalSeconds, 60 + 1d / 600, .00001);
        Near(Timed("G91G1X30F600\nX-30").EstimatedDuration.TotalSeconds, 8, .00001);
        Near(Timed("G91G1X30F600\nG4P2\nX30").EstimatedDuration.TotalSeconds, 10, .00001);
        Near(Timed("G91G1X30F600\nG4P0\nX30").EstimatedDuration.TotalSeconds, 8, .00001);
        Near(Timed("G4P0.021").EstimatedDuration.TotalSeconds, .05, .00001);
        Near(Timed("G4P3276.75").EstimatedDuration.TotalSeconds, 3276.75, .00001);
        var boundary = Timed("G91G1X30F600\nM8\nX30");
        Near(boundary.EstimatedDuration.TotalSeconds, 8, .00001);
        var corner = Timed("G1X30F600\nY30");
        double cornerSpeed = Math.Sqrt(10 * Math.Sqrt(2) * .01 * Math.Sqrt(.5) / (1 - Math.Sqrt(.5)));
        Near(corner.EstimatedDuration.TotalSeconds, 8 - (2 * cornerSpeed - cornerSpeed * cornerSpeed / 10) / 10, .00001);
        var many = Timed("G91 M4 S1\nG1F60\n" + string.Join('\n', Enumerable.Repeat("X0.1S1", 1000)));
        Near(many.EstimatedDuration.TotalSeconds, 100.1, .00001);
        var dwell = Timed("G1X30F600\nG4P2\nX60");
        Position(dwell.GetPreviewPosition(TimeSpan.FromSeconds(5)), 30, 0, 0);
        var arc = Timed("G1X10F600\nG4P0\nG3X-10Y0I-10F600");
        var linear = Timed("G1X10F600");
        var midpoint = arc.GetPreviewPosition((arc.EstimatedDuration + linear.EstimatedDuration) / 2);
        Check(Math.Abs(midpoint.X) < .02 && Math.Abs(midpoint.Y - 10) < .02,
            "Controller arc chord timing must map continuously onto the preview.");
        var offline = GCodeParser.Parse(line.SourceText, line.Name);
        var retimed = GCodeParser.Retime(offline, rates, settings);
        Near(retimed.EstimatedDuration.TotalSeconds, 4, .00001);
        Check(ReferenceEquals(offline.Lines, retimed.Lines) && ReferenceEquals(offline.Segments, retimed.Segments)
            && retimed.RequiresStartPosition && retimed.MotionSettings == settings,
            "Refreshing controller timing must reuse the validated geometry and preserve the assumed start.");
    }

    private static void RejectUnsupportedAndMalformedFiles()
    {
        string[] commands =
        [
            "G53G0X10", "G55", "G10L20P1X0", "G92X0", "G43.1Z1", "G18", "G19", "G93", "G90.1", "G28", "G81X1Y1Z-2R1",
            "M0", "M1", "M7", "$H", "$J=G91X1F100", "#1=20", "G1X[1+2]", "G1X1*27", "/G1X1", "G1A10", "G2X1Y1K1",
            "T-1", "T256", "T1.5", "T1T1", "T1\nT2", "G0X1\nT1",
            "G1X1X2F100", "G90G91", "G0G1X1F100", "M3M5S100", "G20G21", "G1X1F0", "F-1", "S-1", "M3", "M4",
            "G1X1", "G1X1FNaN", "G1X1e3F100", "G1X1.2.3F100", "G1XF100", "(unclosed", "(nested(comment))", ")",
            "G4", "G4P-1", "G4P3276.751", "G4P86401", "G4P1G1X1F100", "P1", "G0I1", "G2X1Y1F100", "G2",
            "G2X10Y10R1F100", "G2I0J0F100", "G2X10Y10I1J0F100", "G2X1Y1I1R2F100", "G2R1F100", "G0X1000001",
            "N-1G0X1", "N1.5G0X1", "G1X1 F100 Q1", "G80X1", "M99", "G0X1\nG49", "M30\nG0X1"
        ];
        foreach (string command in commands) Reject("G21G90\n" + command, command.Contains('\n') ? 3 : 2, new(0, 0, 0));
        Reject("G0X1", 1);
        Reject("G21\nG0X1", 2);
        Reject("G90\nG0X1", 2);
        Reject("F100\nG21G90G1X1", 1);
        Reject("G21G91\nG2X1Y1I1F100", 2);
        Reject("G21G90\nG0Z5\nG3X0Y10I-10F600", 3);
        try { Parse("(empty)\n%\n"); throw new Exception("Empty file was accepted."); }
        catch (FormatException) { }
        try { Parse("G21G90", new(double.NaN, 0, 0)); throw new Exception("Nonfinite start was accepted."); }
        catch (ArgumentOutOfRangeException) { }
    }

    private static void ValidateLimitsAndImmutability()
    {
        var immutable = Parse("G21G90\nG0X1", new(0, 0, 0));
        try { ((IList<GCodeLine>)immutable.Lines)[0] = new(1, "$H"); throw new Exception("Validated program commands were mutable."); }
        catch (NotSupportedException) { }
        try { ((IList<ToolpathSegment>)immutable.Segments).Clear(); throw new Exception("Validated geometry was mutable."); }
        catch (NotSupportedException) { }
        Reject("G21G90\nG0X" + new string('0', 80), 2);
        Reject("G21G90\n(" + new string('a', 4096) + ")", 2);
        Reject("G21G90\n" + new string('\n', GCodeParser.MaximumSourceLines), GCodeParser.MaximumSourceLines + 1);
        // Full 128 MiB/5-million-segment allocation limits are exercised by RunLargeFileRegression,
        // so the normal suite does not need hundreds of megabytes just to validate a rejection.
    }

    private static void CommandSlicesAndLineBoundaries()
    {
        const string source = "(header)\r\nG21G90\rG0X1\nN20 g1 X2 F60 ; cut\r\nG4P2\nM30";
        var program = Parse(source);
        var expected = new[] { new GCodeLine(2, "G21G90"), new GCodeLine(3, "G0X1"), new GCodeLine(4, "G1X2F60"),
            new GCodeLine(5, "G4P2"), new GCodeLine(6, "M30") };
        Check(program.SourceText == source && program.Lines.SequenceEqual(expected), "Source slices changed line boundaries or normalized commands.");
        for (int i = 0; i < expected.Length; i++)
            Check(program.Lines[i] == expected[i] && program.Lines[i].GetHashCode() == expected[i].GetHashCode(),
                "Command equality/hash must use source line and wire text, not source storage identity.");
        Check(program.Lines[1] != new GCodeLine(4, "G0X1") && program.Lines[1] != new GCodeLine(3, "G0X2"),
            "Command equality ignored source line or command content.");
        Check(((IList<GCodeLine>)program.Lines).IndexOf(expected[2]) == 2, "Read-only command lookup lost value equality.");
        var copy = new GCodeLine[program.Lines.Count + 1];
        ((IList<GCodeLine>)program.Lines).CopyTo(copy, 1);
        Check(copy.Skip(1).SequenceEqual(expected), "Read-only command copying lost entries.");
        var reparsed = GCodeParser.Parse(source, "sample.nc", new(100, 200, 300));
        Check(reparsed.Lines.SequenceEqual(program.Lines), "Reparse command slices differ from import commands.");
    }

    private static void CancelledParsing()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            GCodeParser.Parse("G21G90\nG0X1", "cancel.nc", cancellationToken: cancellation.Token);
            throw new Exception("A canceled import was parsed and returned as a usable program.");
        }
        catch (OperationCanceledException error)
        {
            Check(error.CancellationToken == cancellation.Token, "Parsing lost the caller's cancellation token.");
        }
    }

    private static void FeedTimedPreviewWithDwells()
    {
        // Two equal-length cuts must take different times; a dwell must keep the marker stationary.
        var program = Parse("G21G90\nG0X10\nG1X20F60\nG4P120\nG1X30F120\nG4P30", new(0, 0, 0));
        Near(program.EstimatedDuration.TotalSeconds, 165.6, 0.000001);
        Position(program.GetPreviewPosition(TimeSpan.FromSeconds(-1)), 0, 0, 0);
        Position(program.GetPreviewPosition(TimeSpan.FromSeconds(.3)), 5, 0, 0);
        Position(program.GetPreviewPosition(TimeSpan.FromSeconds(5.6)), 15, 0, 0);
        Position(program.GetPreviewPosition(TimeSpan.FromSeconds(10.6)), 20, 0, 0);
        Position(program.GetPreviewPosition(TimeSpan.FromSeconds(70.6)), 20, 0, 0);
        Position(program.GetPreviewPosition(TimeSpan.FromSeconds(130.6)), 20, 0, 0);
        Position(program.GetPreviewPosition(TimeSpan.FromSeconds(133.1)), 25, 0, 0);
        Position(program.GetPreviewPosition(TimeSpan.FromSeconds(155.6)), 30, 0, 0);
        Position(program.GetPreviewPosition(TimeSpan.MaxValue), 30, 0, 0);

        var helix = Parse("G21G90\nG3X10I-10Z4F600\nG4P10", new(10, 0, 0));
        double arcSeconds = Math.Sqrt(400 * Math.PI * Math.PI + 16) / 10;
        Position(helix.GetPreviewPosition(TimeSpan.FromSeconds(arcSeconds / 2)), -10, 0, 2);
        Position(helix.GetPreviewPosition(TimeSpan.FromSeconds(arcSeconds + 5)), 10, 0, 4);
        Position(helix.GetPreviewPosition(helix.EstimatedDuration), 10, 0, 4);

        var inches = Parse("G20G91\nG1X1F1\nG21\nX25.4", new(0, 0, 0));
        Position(inches.GetPreviewPosition(TimeSpan.FromSeconds(90)), 38.1, 0, 0);
        var stationary = Parse("G21G90\nG0X7\nG4P0\nM5", new(7, 8, 9));
        Position(stationary.GetPreviewPosition(TimeSpan.Zero), 7, 8, 9);
        Position(stationary.GetPreviewPosition(TimeSpan.FromSeconds(1)), 7, 8, 9);
        var dwellOnly = Parse("G4P2", new(7, 8, 9));
        Position(dwellOnly.GetPreviewPosition(TimeSpan.FromSeconds(1)), 7, 8, 9);
    }

    private static void SingleToolCamFiles()
    {
        // Representative inch CAM header and modal contour from the reported Butterfly file.
        const string source = "G90G94\nG17\nG20\nM9\nT1\nS18000M3\nG54\nM9\nG0X-0.852Y0.0659\nZ0.6\n" +
            "G1Z0.2F70\nZ0.1125F35\nX-0.8517Y0.0668Z0.1078\nX-0.8509Y0.0693Z0.1038\n" +
            "X-0.85Y0.0731Z0.1011\nX-0.8492Y0.0777Z0.1\nZ0.6\n";
        var program = Parse(source);
        Check(program.ToolNumber == 1 && program.UsesInches, "Single-tool CAM metadata was not retained.");
        Check(!program.RequiresInitialToolSetup, "T metadata alone must not become an M6 setup request.");
        Check(program.Lines.Count == 17 && program.Lines[4] == new GCodeLine(5, "T1"), "Supported T metadata must remain in the transmitted file.");
        Check(program.Segments.Count == 9 && program.EstimatedDuration > TimeSpan.Zero, "CAM moves or estimate missing.");
        Position(program.Segments[^1].End, -.8492 * 25.4, .0777 * 25.4, .6 * 25.4);
        Position(program.GetPreviewPosition(program.EstimatedDuration), -.8492 * 25.4, .0777 * 25.4, .6 * 25.4);
        Check(Parse("T0\nG21G90\nG0X1\nT0").ToolNumber == 0, "Repeated same-tool metadata should be harmless.");
        Check(Parse("T255\nG21G90\nG0X1").ToolNumber == 255, "Maximum GRBL tool number was rejected.");
        Reject("T1\nG21G90\nG0X1\nT2", 4);
        Reject("T1\nG21G90\nG0X1\nT1M6", 4);
    }

    private static void InitialManualToolSetup()
    {
        // Representative Fusion header from Moe Fitter Tag, including original line 12's initial T1M6.
        const string source = "G90G94\nG17\nG20\n(CAM comment)\n(CAM comment)\n(CAM comment)\n(CAM comment)\n\n" +
            "(TOOL/MILL,0.0625,0,0.5,0)\n(STOCK/BLOCK,11,5,0.5125,0,0,0)\nM9\nT1M6\nS18000M3\nG54\nM9\n" +
            "G0X-3.1881Y-0.5221\nZ0.6\nG1Z0.2F70\nZ0.1\nX-3.1968Y-0.5246Z0.0997F35\nZ0.6\n";
        var program = Parse(source);
        Check(program.RequiresInitialToolSetup && program.ToolNumber == 1, "Initial manual tool setup metadata is missing.");
        Check(program.SourceText == source, "Normalizing M6 must preserve the complete original source.");
        Check(program.Lines.Count == 14 && program.Lines.Single(line => line.SourceLine == 12).Command == "T1",
            "Initial T1M6 must retain T1 at its original source line.");
        Check(program.Lines.All(line => !line.Command.Contains("M6", StringComparison.Ordinal)), "M6 must never be transmitted to GRBL.");
        Check(program.Segments.Count == 6 && program.Segments[0].SourceLine == 16 && program.Segments[^1].SourceLine == 21,
            "Manual setup changed the toolpath or source mapping.");
        Position(program.Segments[^1].End, -3.1968 * 25.4, -.5246 * 25.4, .6 * 25.4);

        var reparsed = GCodeParser.Parse(program.SourceText, program.Name, new(10, 20, 30));
        Check(reparsed.RequiresInitialToolSetup && reparsed.ToolNumber == 1 && reparsed.SourceText == source &&
            reparsed.Lines.SequenceEqual(program.Lines), "Run-time reparse lost the manual setup requirement or normalization.");
        Position(reparsed.Segments[0].Start, 10, 20, 30);

        var separate = Parse("N10T2\nN20M6 (install selected tool)\nG21G90\nG0X1");
        Check(separate.RequiresInitialToolSetup && separate.ToolNumber == 2 && separate.Lines.SequenceEqual(new[]
        {
            new GCodeLine(1, "T2"), new GCodeLine(3, "G21G90"), new GCodeLine(4, "G0X1")
        }), "Standalone initial M6 must be validated then omitted without renumbering later commands.");
        var reversed = Parse("n10 m06 t2\nG21G90\nG0X1");
        Check(reversed.RequiresInitialToolSetup && reversed.ToolNumber == 2 && reversed.Lines[0] == new GCodeLine(1, "T2"),
            "Initial setup must be independent of T/M6 word order, casing and leading zeroes.");
        var setupOnly = Parse("T2\nM6");
        Check(setupOnly.RequiresInitialToolSetup && !setupOnly.HasMotion && setupOnly.Lines.Count == 1,
            "An empty normalized M6 block must still record setup metadata without inventing movement.");

        Reject("M6\nT1", 1, messageContains: "requires a T tool number");
        Reject("T1M6\nM6", 2, messageContains: "Only one initial M6");
        Reject("T1M6\nT2", 2, messageContains: "Multiple tools");
        Reject("T1\nM6T2", 2, messageContains: "Multiple tools");
        Reject("T1M6M6", 1, messageContains: "Conflicting M codes");
        Reject("T1\nG21G90\nG0X0\nM6", 4, messageContains: "before motion");
        Reject("T1\nG0\nM6", 3, messageContains: "before motion");
        Reject("T1\nS100M3\nM5\nM6", 4, messageContains: "before motion");
        Reject("T1\nS0M4\nM5\nM6", 4, messageContains: "before motion");
        Reject("T1\nM8\nM9\nM6", 4, messageContains: "before motion");
        Reject("T1\nM30\nM6", 3, messageContains: "Commands after M2/M30");
        // No motion, dwell, output, program-end or modal side effect may hide inside a normalized setup block.
        foreach (string command in new[]
        {
            "M6G0", "G0X1M6", "M6X1", "M6G1X1F100", "G2I1M6", "M6G4P1", "M6P1",
            "M6M3S100", "S100M4M6", "M8M6", "M6M5", "M9M6", "M6M2", "M30M6",
            "M6G21", "G54M6", "M6G49", "M6G80", "M6F100", "S0M6"
        }) Reject("T1\nG21G90\n" + command, 3, messageContains: "can share a block only with T and N");
    }

    private static void LargeCamFiles()
    {
        // Generated locally so the regression covers the 298k-line import without depending on a Desktop file.
        const int moves = 300_000;
        var source = "G21G91\nT1\nG1F60\n" + string.Concat(Enumerable.Repeat("X.001\n", moves));
        var program = Parse(source, new(0, 0, 0));
        Check(program.Lines.Count == moves + 3 && program.Segments.Count == moves, "Large CAM file was truncated or rejected.");
        Near(program.EstimatedDuration.TotalSeconds, 300, .00001);
        Position(program.GetPreviewPosition(TimeSpan.FromSeconds(150)), 150, 0, 0);
        Position(program.GetPreviewPosition(TimeSpan.MaxValue), 300, 0, 0);
        Check(program.Lines[^1].SourceLine == moves + 3, "Large file lost original source-line mapping.");
        foreach (int index in new[] { 4095, 4096, 8191, 8192, moves - 1 })
        {
            Check(program.Lines[index + 3] == new GCodeLine(index + 4, "X.001"), "Chunked command storage lost a boundary entry.");
            Near(program.Segments[index].End.X, (index + 1) * .001, .00001);
        }
        var overnight = Parse("G21G90\nG1X432F.6", new(0, 0, 0));
        Near(overnight.EstimatedDuration.TotalHours, 12, .000001);
        Position(overnight.GetPreviewPosition(TimeSpan.FromHours(6)), 216, 0, 0);
    }

    /// <summary>Opt-in stress regression for the benchmark harness; intentionally excluded from the routine suite.</summary>
    public static void RunLargeFileRegression(int moves = 2_000_000)
    {
        var source = CreateSyntheticLongJob(moves);
        var program = Parse(source, new(0, 0, 0));
        Check(program.Lines.Count == moves + 3 && program.Segments.Count == moves, "Multi-million-line file was truncated.");
        Check(program.Lines[^1] == new GCodeLine(moves + 3, "X.0078125"), "The last executable command or source line was lost.");
        Near(program.EstimatedDuration.TotalSeconds, TimeSpan.FromHours(12).TotalSeconds, .01);
        Position(program.Min, 0, 0, 0);
        Position(program.Max, moves / 128.0, 0, 0);
        Near(program.GetPreviewPosition(TimeSpan.FromHours(6)).X, moves / 256.0, .01);
        Position(program.GetPreviewPosition(program.EstimatedDuration), moves / 128.0, 0, 0);
        // Validation must still inspect every command, including unsupported operations beyond the old cap.
        Reject(source + "G55\n", moves + 4, new(0, 0, 0));
        try { Parse(new string(' ', GCodeParser.MaximumFileCharacters + 1)); throw new Exception("Oversized file accepted."); }
        catch (FormatException) { }
        // Expanding arcs must respect the geometry cap even when the input text remains small.
        Reject("G21G90\nG0X100000Y0\n" + string.Concat(Enumerable.Repeat("G3Y0I-100000F100\n", 3000)),
            1, new(0, 0, 0), requireExactLine: false, messageContains: "segment limit");
    }

    public static string CreateSyntheticLongJob(int moves)
    {
        if (moves < 1 || moves > GCodeParser.MaximumSourceLines - 3) throw new ArgumentOutOfRangeException(nameof(moves));
        string feed = (moves / 128.0 / 720).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        string header = $"G21G91\nT1\nG1F{feed}\n";
        const string row = "X.0078125\n";
        return string.Create(header.Length + moves * row.Length, (header, moves), static (destination, state) =>
        {
            state.header.AsSpan().CopyTo(destination);
            int offset = state.header.Length;
            for (int i = 0; i < state.moves; i++, offset += row.Length) row.AsSpan().CopyTo(destination[offset..]);
        });
    }

    private static GCodeProgram Parse(string text, AxisPosition? start = null) => GCodeParser.Parse(text, "sample.nc", start);
    private static void Reject(string text, int line, AxisPosition? start = null, bool requireExactLine = true, string? messageContains = null)
    {
        try { Parse(text, start); }
        catch (FormatException error)
        {
            Check(error.Message.StartsWith(requireExactLine ? $"Line {line}:" : "Line ", StringComparison.Ordinal), $"Wrong source line in error: {error.Message}");
            if (messageContains is not null)
                Check(error.Message.Contains(messageContains, StringComparison.Ordinal), $"Expected error containing '{messageContains}', received '{error.Message}'.");
            return;
        }
        throw new Exception($"Unsafe or invalid G-code was accepted: {text}");
    }
    private static void Position(AxisPosition p, double x, double y, double z) { Near(p.X, x); Near(p.Y, y); Near(p.Z, z); }
    private static void Near(double actual, double expected, double tolerance = 0.000001) => Check(Math.Abs(actual - expected) <= tolerance, $"Expected {expected}, received {actual}.");
    private static double Distance(ToolpathSegment s) => Math.Sqrt(Math.Pow(s.End.X - s.Start.X, 2) + Math.Pow(s.End.Y - s.Start.Y, 2) + Math.Pow(s.End.Z - s.Start.Z, 2));
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
