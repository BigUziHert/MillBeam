namespace GenmitsuControl.Core;

/// <summary>
/// Operator-readable GRBL 1.1 error, alarm and state descriptions. The raw code
/// always stays in the text: it is what GRBL documentation and forums use.
/// </summary>
public static class GrblCodes
{
    // GRBL 1.1 doc/csv/error_codes_en_US.csv. Codes 18 and 19 are unassigned.
    private static readonly Dictionary<int, string> Errors = new()
    {
        [1] = "Expected command letter: G-code words consist of a letter and a value. Letter was not found.",
        [2] = "Missing the expected G-code word value or numeric value format is not valid.",
        [3] = "'$' system command was not recognized or supported.",
        [4] = "Negative value received for an expected positive value.",
        [5] = "Homing cycle failure. Homing is not enabled via settings.",
        [6] = "Minimum step pulse time must be greater than 3 microseconds.",
        [7] = "An EEPROM read failed. Auto-restoring affected EEPROM to default values.",
        [8] = "'$' command cannot be used unless Grbl is Idle. Ensures smooth operation during a job.",
        [9] = "G-code locked out during alarm or jog state.",
        [10] = "Soft limits cannot be enabled without homing also enabled.",
        [11] = "Max characters per line exceeded. Received command line was not executed.",
        [12] = "'$' setting value would cause the step rate to exceed the maximum supported (30 kHz).",
        [13] = "Safety door detected as opened and door state initiated.",
        [14] = "Build info or startup line exceeded EEPROM line length limit. Line not stored.",
        [15] = "Jog target exceeds machine travel. Jog command has been ignored.",
        [16] = "Jog command has no '=' or contains prohibited g-code.",
        [17] = "Laser mode requires PWM output.",
        [20] = "Unsupported or invalid g-code command found in block.",
        [21] = "More than one g-code command from same modal group found in block.",
        [22] = "Feed rate has not yet been set or is undefined.",
        [23] = "G-code command in block requires an integer value.",
        [24] = "More than one g-code command that requires axis words found in block.",
        [25] = "Repeated g-code word found in block.",
        [26] = "No axis words found in block for g-code command or current modal state which requires them.",
        [27] = "Line number value is invalid.",
        [28] = "G-code command is missing a required value word.",
        [29] = "G59.x work coordinate systems are not supported.",
        [30] = "G53 only allowed with G0 and G1 motion modes.",
        [31] = "Axis words found in block when no command or current modal state uses them.",
        [32] = "G2 and G3 arcs require at least one in-plane axis word.",
        [33] = "Motion command target is invalid.",
        [34] = "Arc radius value is invalid.",
        [35] = "G2 and G3 arcs require at least one in-plane offset word.",
        [36] = "Unused value words found in block.",
        [37] = "G43.1 dynamic tool length offset is not assigned to configured tool length axis.",
        [38] = "Tool number greater than max supported value.",
    };

    // GRBL 1.1 doc/csv/alarm_codes_en_US.csv, with the position consequence stated first.
    private static readonly Dictionary<int, string> Alarms = new()
    {
        [1] = "Hard limit triggered. Machine position is likely lost due to the sudden halt; re-homing is highly recommended.",
        [2] = "Soft limit: the G-code motion target exceeds machine travel. Machine position was retained; the alarm may be safely unlocked.",
        [3] = "Reset while in motion. Machine position is likely lost due to the sudden halt; re-homing is highly recommended.",
        [4] = "Probe fail: the probe was already triggered before the probe cycle started, so it was not in the expected initial state.",
        [5] = "Probe fail: the probe did not contact the workpiece within the programmed travel.",
        [6] = "Homing fail: the active homing cycle was reset.",
        [7] = "Homing fail: the safety door was opened during the homing cycle.",
        [8] = "Homing fail: pull-off travel failed to clear the limit switch. Try increasing the pull-off setting or check wiring.",
        [9] = "Homing fail: could not find the limit switch within the search distance. Try increasing max travel, decreasing pull-off distance, or check wiring.",
    };

    private static readonly Dictionary<string, string> States = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Idle"] = "Idle: ready for commands.",
        ["Run"] = "Running G-code motion.",
        ["Jog"] = "Jogging.",
        ["Home"] = "Homing cycle in progress.",
        ["Alarm"] = "Alarm: motion and G-code are locked out. Inspect the machine, then home or unlock.",
        ["Check"] = "Check mode: G-code is parsed and checked, but no motion is executed.",
        ["Sleep"] = "Sleep mode: motors are disabled. Reset the controller to wake it.",
        ["Hold:0"] = "Hold complete. Ready to resume.",
        ["Hold:1"] = "Hold in progress. Reset will throw an alarm.",
        ["Door:0"] = "Door closed. Ready to resume.",
        ["Door:1"] = "Machine stopped. Door still ajar. Can't resume until closed.",
        ["Door:2"] = "Door opened. Hold (or parking retract) in progress.",
        ["Door:3"] = "Door closed and resuming. Restoring from park, if applicable.",
    };

    /// <summary>GRBL 1.1 error description for codes 1–17 and 20–38; null for any other code.</summary>
    public static string? DescribeError(int code) => Errors.GetValueOrDefault(code);

    /// <summary>GRBL 1.1 alarm description for codes 1–9; null for any other code.</summary>
    public static string? DescribeAlarm(int code) => Alarms.GetValueOrDefault(code);

    /// <summary>Description of a GRBL 1.1 state as reported in a status report (for example "Hold:0"); null when unknown.</summary>
    public static string? DescribeState(string? state) => state is null ? null : States.GetValueOrDefault(state.Trim());

    /// <summary>
    /// Returns "error:N (description)" or "ALARM:N (description)" for an exact
    /// error/ALARM line (case-insensitive), keeping the original text. Any other
    /// line, including an unknown code, is returned unchanged.
    /// </summary>
    public static string Annotate(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        int colon = line.IndexOf(':');
        // Cheap rejection first: this runs for every received line, including status reports.
        // "error" and "ALARM" are both five letters; at most nine digits cannot overflow.
        if (colon != 5 || line.Length == colon + 1 || line.Length > colon + 10) return line;
        string kind = line[..colon];
        bool error = kind.Equals("error", StringComparison.OrdinalIgnoreCase);
        if (!error && !kind.Equals("ALARM", StringComparison.OrdinalIgnoreCase)) return line;
        int code = 0;
        foreach (char digit in line.AsSpan(colon + 1))
        {
            if (digit is < '0' or > '9') return line;
            code = code * 10 + (digit - '0');
        }
        string? description = error ? DescribeError(code) : DescribeAlarm(code);
        return description is null ? line : $"{line} ({description})";
    }
}
