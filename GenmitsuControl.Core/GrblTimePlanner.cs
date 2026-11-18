namespace GenmitsuControl.Core;

/// <summary>GRBL settings used to estimate a continuously supplied job at 100% override.</summary>
public sealed record GrblMotionSettings(AxisPosition Acceleration, double JunctionDeviation, double ArcTolerance, bool LaserMode);

// A block maps distance along one firmware chord onto the corresponding preview segments. Linear
// travel uses one preview segment; firmware and preview may use different arc subdivisions.
internal readonly record struct MotionProfile(double PreviewStart, double PreviewEnd, double Length,
    double Entry, double Peak, double Acceleration, double DecelStart)
{
    public double SegmentAt(double t)
    {
        double rampTime = (Peak - Entry) / Acceleration;
        double ramp = Math.Min(t, rampTime);
        double braking = Math.Max(0, t - DecelStart);
        double distance = Entry * ramp + .5 * Acceleration * ramp * ramp
            + Peak * Math.Max(0, t - rampTime) - .5 * Acceleration * braking * braking;
        return PreviewStart + (PreviewEnd - PreviewStart) * Math.Clamp(distance / Length, 0, 1);
    }
}

internal sealed class GrblTimePlanner(GrblMotionSettings settings, AxisPosition? maxRates, Action<MotionProfile, double> publish)
{
    // Stock GRBL 1.1 has 15 usable planner blocks. The estimator assumes a continuously full
    // buffer. See gnea/grbl v1.1h planner.c (plan_buffer_line and planner_recalculate).
    private readonly Block[] _blocks = new Block[15];
    private int _head, _count;
    private double _entrySquared;
    private Direction _lastDirection;
    private double _lastSpeed;

    private readonly record struct Direction(double X, double Y, double Z)
    {
        public double Magnitude => Math.Sqrt(X * X + Y * Y + Z * Z);
        public Direction Divide(double amount) => new(X / amount, Y / amount, Z / amount);
        public double AxisLimit(AxisPosition limits) => Math.Min(
            X == 0 ? double.PositiveInfinity : limits.X / Math.Abs(X), Math.Min(
            Y == 0 ? double.PositiveInfinity : limits.Y / Math.Abs(Y),
            Z == 0 ? double.PositiveInfinity : limits.Z / Math.Abs(Z)));
    }

    private readonly record struct Block(double Start, double End, double Length, double Nominal,
        double Acceleration, double JunctionSquared);
    private ref Block At(int offset) => ref _blocks[(_head + offset) % _blocks.Length];

    public void Add(AxisPosition start, AxisPosition end, double programmedFeed, double previewStart, double previewEnd)
    {
        var delta = new Direction(end.X - start.X, end.Y - start.Y, end.Z - start.Z);
        double length = delta.Magnitude;
        if (length == 0) return;
        var direction = delta.Divide(length);
        double axisRate = maxRates is null ? double.PositiveInfinity : direction.AxisLimit(maxRates);
        double speed = Math.Max(1, Math.Min(programmedFeed, axisRate)) / 60; // Stock MINIMUM_FEED_RATE is 1 mm/min.
        double acceleration = direction.AxisLimit(settings.Acceleration);
        double maxEntry = Math.Min(_lastSpeed, speed);
        double maxEntrySquared = maxEntry * maxEntry;
        double dot = direction.X * _lastDirection.X + direction.Y * _lastDirection.Y + direction.Z * _lastDirection.Z;
        if (dot < -.999999) maxEntrySquared = 0;
        else if (dot <= .999999 && maxEntry > 0)
        {
            var difference = new Direction(direction.X - _lastDirection.X, direction.Y - _lastDirection.Y, direction.Z - _lastDirection.Z);
            double cornerAcceleration = difference.Divide(difference.Magnitude).AxisLimit(settings.Acceleration);
            double sine = Math.Sqrt(.5 * (1 + dot));
            maxEntrySquared = Math.Min(maxEntrySquared, cornerAcceleration * settings.JunctionDeviation * sine / (1 - sine));
        }
        At(_count++) = new(previewStart, previewEnd, length, speed, acceleration, maxEntrySquared);
        _lastSpeed = speed;
        _lastDirection = direction;
        if (_count == _blocks.Length) EmitFirst();
    }

    public void Flush()
    {
        while (_count > 0) EmitFirst();
        _entrySquared = _lastSpeed = 0;
        _lastDirection = default;
    }

    private void EmitFirst()
    {
        // Reverse lookahead limits entry by the distance available to brake. The forward
        // pass needs only the retiring block: its exit becomes the next block's entry.
        double exitSquared = 0;
        for (int i = _count - 1; i >= 1; --i)
        {
            ref var ahead = ref At(i);
            exitSquared = Math.Min(ahead.JunctionSquared, exitSquared + 2 * ahead.Acceleration * ahead.Length);
        }
        ref var block = ref At(0);
        double a = block.Acceleration;
        exitSquared = Math.Min(exitSquared, _entrySquared + 2 * a * block.Length);
        double entry = Math.Sqrt(_entrySquared), exit = Math.Sqrt(exitSquared);
        double peak = Math.Min(block.Nominal, Math.Sqrt(a * block.Length + .5 * (_entrySquared + exitSquared)));
        double rampUp = (peak - entry) / a, rampDown = (peak - exit) / a;
        double plateau = Math.Max(0, block.Length - .5 * ((peak + entry) * rampUp + (peak + exit) * rampDown)) / peak;
        publish(new(block.Start, block.End, block.Length, entry, peak, a, rampUp + plateau), rampUp + plateau + rampDown);
        _entrySquared = exitSquared;
        _head = (_head + 1) % _blocks.Length;
        --_count;
    }
}
