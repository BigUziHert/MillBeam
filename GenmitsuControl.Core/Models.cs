namespace GenmitsuControl.Core;

public interface IGrblTransport : IAsyncDisposable
{
    event Action<string>? LineReceived;
    event Action<Exception>? Faulted;
    bool IsOpen { get; }
    Task OpenAsync(CancellationToken ct = default);
    Task WriteAsync(byte[] data, CancellationToken ct = default);
    Task CloseAsync();
}

/// <summary>All application coordinates and distances are millimetres.</summary>
public sealed record AxisPosition(double X, double Y, double Z)
{
    public bool IsZero(double tolerance = 0.001) => Math.Abs(X) <= tolerance && Math.Abs(Y) <= tolerance && Math.Abs(Z) <= tolerance;
}

public sealed record ControllerSnapshot(
    bool Connected,
    bool Busy,
    bool IsIdle,
    string State,
    string Mode,
    string Message,
    AxisPosition? MachinePosition,
    AxisPosition? WorkPosition,
    AxisPosition? G54Offset,
    IReadOnlyDictionary<int, double> Settings,
    string ActiveCoordinateSystem,
    bool ReportInches,
    bool CanMutate,
    DateTimeOffset? LastStatusUtc,
    bool ModeVerified)
{
    /// <summary>The app has cancelled a jog and retained its destination for explicit resume.</summary>
    public bool IsJogPaused { get; init; }
    public bool JogPausing { get; init; }
    public bool CanPauseJog { get; init; }
    public bool CanResumeJog { get; init; }
    /// <summary>A hold-to-jog stream is active, from its start until its motion has stopped and Idle is confirmed.</summary>
    public bool IsContinuousJogging { get; init; }

    /// <summary>Current feed from the latest fresh status report (FS/F field), in mm/min; null when unknown or not reported.</summary>
    public double? LiveFeedRate { get; init; }
    /// <summary>Current spindle speed or laser power S value from the latest fresh FS field (raw S units); null when unknown or not reported.</summary>
    public double? LiveSpindleSpeed { get; init; }
    /// <summary>Active input pins from the latest fresh status, in XYZPDHRS order; "" when none are active; null when unknown.</summary>
    public string? InputPins { get; init; }
    /// <summary>Last reported feed override percentage (GRBL Ov field, retained between reports); null until reported.</summary>
    public int? FeedOverride { get; init; }
    /// <summary>Last reported rapid override percentage (100, 50 or 25 on GRBL); null until reported.</summary>
    public int? RapidOverride { get; init; }
    /// <summary>Last reported spindle/laser override percentage; null until reported.</summary>
    public int? SpindleOverride { get; init; }
    /// <summary>Last reported accessory state: S = spindle CW, C = spindle CCW, F = flood, M = mist; "" when none; null until reported.</summary>
    public string? Accessories { get; init; }
}

/// <summary>GRBL 1.1 real-time override commands (bytes 0x90–0x97 and 0x99–0x9D).</summary>
public enum GrblOverride
{
    FeedReset, FeedPlus10, FeedMinus10, FeedPlus1, FeedMinus1,
    RapidFull, RapidHalf, RapidQuarter,
    SpindleReset, SpindlePlus10, SpindleMinus10, SpindlePlus1, SpindleMinus1
}

public sealed class GrblCommandException : InvalidOperationException
{
    public string Command { get; }
    /// <summary>The controller's reply exactly as received, for example "error:20".</summary>
    public string Response { get; }
    public GrblCommandException(string command, string response) : base($"Controller rejected '{command}': {GrblCodes.Annotate(response)}")
    {
        Command = command;
        Response = response;
    }
}
