using GenmitsuControl.Core;

namespace GenmitsuControl.Tests;

internal static class GCodeTests
{
    public static Task RunAsync()
    {
        CommentsModalLinesAndSourceNumbers();
        InchAndIncrementalCoordinates();
        ArcsAndHelices();
        DurationAndStartingPosition();
        FeedTimedPreviewWithDwells();
        SingleToolCamFiles();
        LargeCamFiles();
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

        var helix = Parse("G21G90\nG3 I-10 Z4 F600", new(10, 0, 0));
        Position(helix.Segments[^1].End, 10, 0, 4);
        Check(helix.Segments.Count >= 72 && helix.Segments.All(s => s.End.Z >= s.Start.Z), "Helical full circle was not interpolated.");
        Near(helix.EstimatedDuration.TotalSeconds, Math.Sqrt(Math.Pow(20 * Math.PI, 2) + 16) / 10, 0.00001);

        var exactBounds = Parse("G21G90\nG3I-9J-4F600", new(9, 4, 0));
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
        Check(program.SourceText == source && !program.RequiresStartPosition, "Source text or anchored preview metadata was lost.");

        var noMotion = Parse("G21G90G17G94G54G40G49G80\nM5\nG4P1\nM30");
        Check(!noMotion.HasMotion && noMotion.Segments.Count == 0, "Non-motion program reported motion.");
        Near(noMotion.EstimatedDuration.TotalSeconds, 1, 0.00001);
        var fresh = GCodeParser.Parse(program.SourceText, program.Name, new(0, 0, 0));
        Position(fresh.Segments[^1].End, 10, 10, 0);
    }

    private static void RejectUnsupportedAndMalformedFiles()
    {
        string[] commands =
        [
            "G53G0X10", "G55", "G10L20P1X0", "G92X0", "G43.1Z1", "G18", "G19", "G93", "G90.1", "G28", "G81X1Y1Z-2R1",
            "T1M6", "M0", "M1", "M7", "$H", "$J=G91X1F100", "#1=20", "G1X[1+2]", "G1X1*27", "/G1X1", "G1A10", "G2X1Y1K1",
            "T-1", "T256", "T1.5", "T1T1", "T1\nT2", "G0X1\nT1",
            "G1X1X2F100", "G90G91", "G0G1X1F100", "M3M5S100", "G20G21", "G1X1F0", "F-1", "S-1", "M3", "M4",
            "G1X1", "G1X1FNaN", "G1X1e3F100", "G1X1.2.3F100", "G1XF100", "(unclosed", "(nested(comment))", ")",
            "G4", "G4P-1", "G4P86401", "G4P1G1X1F100", "P1", "G0I1", "G2X1Y1F100", "G2",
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
        try { Parse(new string(' ', GCodeParser.MaximumFileCharacters + 1)); throw new Exception("Oversized file accepted."); }
        catch (FormatException) { }
        // Large-radius circles have enough subdivisions to trigger the geometry cap well below the source-line limit.
        Reject("G21G90\nG0X100000Y0\n" + string.Concat(Enumerable.Repeat("G3I-100000F100\n", 300)), 70, new(0, 0, 0), requireExactLine: false);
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

        var helix = Parse("G21G90\nG3I-10Z4F600\nG4P10", new(10, 0, 0));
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
        Check(program.Lines.Count == 17 && program.Lines[4] == new GCodeLine(5, "T1"), "Supported T metadata must remain in the transmitted file.");
        Check(program.Segments.Count == 9 && program.EstimatedDuration > TimeSpan.Zero, "CAM moves or estimate missing.");
        Position(program.Segments[^1].End, -.8492 * 25.4, .0777 * 25.4, .6 * 25.4);
        Position(program.GetPreviewPosition(program.EstimatedDuration), -.8492 * 25.4, .0777 * 25.4, .6 * 25.4);
        Check(Parse("T0\nG21G90\nG0X1\nT0").ToolNumber == 0, "Repeated same-tool metadata should be harmless.");
        Check(Parse("T255\nG21G90\nG0X1").ToolNumber == 255, "Maximum GRBL tool number was rejected.");
        Reject("T1\nG21G90\nG0X1\nT2", 4);
        Reject("T1\nG21G90\nG0X1\nT1M6", 4);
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
    }

    private static GCodeProgram Parse(string text, AxisPosition? start = null) => GCodeParser.Parse(text, "sample.nc", start);
    private static void Reject(string text, int line, AxisPosition? start = null, bool requireExactLine = true)
    {
        try { Parse(text, start); }
        catch (FormatException error)
        {
            Check(error.Message.StartsWith(requireExactLine ? $"Line {line}:" : "Line ", StringComparison.Ordinal), $"Wrong source line in error: {error.Message}");
            return;
        }
        throw new Exception($"Unsafe or invalid G-code was accepted: {text}");
    }
    private static void Position(AxisPosition p, double x, double y, double z) { Near(p.X, x); Near(p.Y, y); Near(p.Z, z); }
    private static void Near(double actual, double expected, double tolerance = 0.000001) => Check(Math.Abs(actual - expected) <= tolerance, $"Expected {expected}, received {actual}.");
    private static double Distance(ToolpathSegment s) => Math.Sqrt(Math.Pow(s.End.X - s.Start.X, 2) + Math.Pow(s.End.Y - s.Start.Y, 2) + Math.Pow(s.End.Z - s.Start.Z, 2));
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
