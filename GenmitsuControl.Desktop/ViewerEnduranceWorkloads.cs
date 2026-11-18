using System.Globalization;
using System.Text;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>Reproducible, offline preview fixtures. Never send these synthetic paths to a machine.</summary>
internal static class ViewerEnduranceWorkloads
{
    internal static readonly string[] Names = ["corrugated-raster", "interleaved-weave", "stacked-helices"];

    internal static string Create(int kind, int moves, int seed)
    {
        if (kind is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(kind));
        if (moves is < 10_000 or > 2_000_000) throw new ArgumentOutOfRangeException(nameof(moves));
        var body = new StringBuilder(moves * (kind == 2 ? 1 : 34));
        double cutLength = 0;
        var previous = new AxisPosition(0, 0, 0);
        double phase = (uint)seed % 10000 / 10000d * Math.PI * 2;
        void Line(double x, double y, double z, bool rapid)
        {
            // Distance must use the same decimal endpoints that will be parsed.
            x = Math.Round(x, 4); y = Math.Round(y, 4); z = Math.Round(z, 4);
            var next = new AxisPosition(x, y, z);
            if (!rapid) cutLength += Math.Sqrt(Math.Pow(x - previous.X, 2)
                + Math.Pow(y - previous.Y, 2) + Math.Pow(z - previous.Z, 2));
            body.Append(CultureInfo.InvariantCulture, $"G{(rapid ? 0 : 1)}X{x:0.####}Y{y:0.####}Z{z:0.####}\n");
            previous = next;
        }
        if (kind == 0)
        {
            // Tiny adjacent cuts, many rows, and rapidly varying relief depths.
            for (int i = 0; i < moves; i++)
            {
                int row = i / 4000, column = i % 4000;
                double x = (row % 2 == 0 ? column : 3999 - column) * .04;
                double y = row * .008;
                Line(x, y, -3 - .65 * Math.Sin(x * 2.1 + phase) * Math.Cos(y * 3.7)
                    - .2 * Math.Sin(x * 9.3 + y * 2.7), false);
            }
        }
        else if (kind == 1)
        {
            // Self intersections, overlapping depths, sharp changes and 12.5% rapids.
            for (int i = 0; i < moves; i++)
            {
                double t = i * .013;
                Line(90 * Math.Sin(t * 1.7 + phase), 75 * Math.Sin(t * 2.3 + .5),
                    -12 + 8 * Math.Sin(t * .31), i % 8 == 0);
            }
        }
        else
        {
            // Full G2/G3 helices expand a small file into millions of overlapping segments.
            int estimatedSegments = 0, ring = 0;
            while (estimatedSegments < moves)
            {
                double radius = ring / 200 % 2 == 0 ? 20 : 250;
                double z = -30 + ring % 600 * .05;
                Line(radius, 0, z, true);
                double endZ = Math.Round(z + .025, 4);
                body.Append(CultureInfo.InvariantCulture,
                    $"G{(ring % 2 == 0 ? 2 : 3)}X{radius:0.####}Y0Z{endZ:0.####}I{-radius:0.####}J0\n");
                cutLength += Math.Sqrt(Math.Pow(radius * Math.PI * 2, 2) + .025 * .025);
                previous = new AxisPosition(radius, 0, endZ);
                double step = Math.Min(Math.PI / 36, 2 * Math.Acos(1 - .1 / radius));
                estimatedSegments += 1 + (int)Math.Ceiling(Math.PI * 2 / step);
                ring++;
            }
        }
        // The 26-hour target leaves rounding headroom and excludes all rapid time.
        double feed = Math.Max(.000001, Math.Floor(cutLength / (26 * 60) * 1_000_000) / 1_000_000);
        string header = string.Create(CultureInfo.InvariantCulture,
            $"(OFFLINE VIEWER STRESS FIXTURE - DO NOT MACHINE)\nG21G90G17G94G54\nF{feed:0.######}\n");
        var source = header + body;
        if (source.Length > GCodeParser.MaximumFileCharacters)
            throw new InvalidOperationException("Generated workload exceeds the parser text limit.");
        return source;
    }
}
