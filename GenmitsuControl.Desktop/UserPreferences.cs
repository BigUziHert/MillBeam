using System.Text.Json.Nodes;

namespace GenmitsuControl.Desktop;

/// <summary>
/// A jog distance or feed: an explicit menu preset, which pairs by position across units,
/// or an exact custom value. Millimeters is the physical value either way.
/// </summary>
internal sealed record JogInputPreference(int? Preset, double Millimeters);

/// <summary>Normal (not maximized) window bounds in device-independent pixels.</summary>
internal sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);

/// <summary>Touch-plate probe inputs in millimeters. The ranges match Core's ZProbeSettings validation.</summary>
internal sealed class ProbePreferences
{
    internal const double MinimumPlateThicknessMm = 0, MaximumPlateThicknessMm = 100;
    internal const double MinimumMaxTravelMm = 1, MaximumMaxTravelMm = 200, DefaultMaxTravelMm = 25;
    internal const double MinimumFeedMmPerMin = 1, MaximumFeedMmPerMin = 1000, DefaultFeedMmPerMin = 50;
    internal const double MinimumRetractMm = .5, MaximumRetractMm = 50, DefaultRetractMm = 5;

    /// <summary>Null until the operator enters one: a guessed thickness would silently offset work zero.</summary>
    public double? PlateThicknessMm { get; set; }
    public double MaxTravelMm { get; set; } = DefaultMaxTravelMm;
    public double FeedMmPerMin { get; set; } = DefaultFeedMmPerMin;
    public double RetractMm { get; set; } = DefaultRetractMm;
}

/// <summary>
/// Operator conveniences stored as the "ui" object of the settings.json shared with
/// <see cref="GraphicsPreferences"/>. Loading only prefills controls and inputs; nothing
/// saved here is ever sent to the controller without a new, explicit operator action.
/// </summary>
internal sealed class UserPreferences
{
    internal const string Key = "ui";
    internal const int SavedCommandCount = 50;
    internal const int MaximumCommandLength = 256;
    // These must match the jog menus built by MainWindow.UpdateUnitInputs, which
    // also guards against a mismatch before restoring an index.
    internal const int StepPresetCount = 7, FeedPresetCount = 6;
    internal const double MaximumStepMm = 100, MaximumFeedMmPerMin = 10000;
    internal const double MaximumWorkClearanceMm = 1000, DefaultWorkClearanceMm = 5;
    // Built-in jog defaults are selected presets: 1 mm / 500 mm/min in metric.
    internal static readonly JogInputPreference DefaultXyStep = new(0, 1), DefaultXyFeed = new(2, 500),
        DefaultZStep = new(0, 1), DefaultZFeed = new(2, 500);

    /// <summary>The last port that connected successfully, including the simulator entry.</summary>
    public string? Port { get; set; }
    public bool DisplayInches { get; set; }
    public JogInputPreference XyStep { get; set; } = DefaultXyStep;
    public JogInputPreference XyFeed { get; set; } = DefaultXyFeed;
    public JogInputPreference ZStep { get; set; } = DefaultZStep;
    public JogInputPreference ZFeed { get; set; } = DefaultZFeed;
    public double WorkClearanceMm { get; set; } = DefaultWorkClearanceMm;
    public bool ColorByZ { get; set; }
    public bool ReverseWheelZoom { get; set; }
    public bool ShowStatusReports { get; set; }
    public bool ConsoleExpanded { get; set; }
    public bool KeyboardJog { get; set; }
    public ProbePreferences Probe { get; set; } = new();
    /// <summary>Oldest first; at most <see cref="SavedCommandCount"/> entries are written.</summary>
    public IReadOnlyList<string> CommandHistory { get; set; } = Array.Empty<string>();
    public WindowPlacement? Window { get; set; }

    /// <summary>
    /// Why an existing settings file could not be read (locked, access denied …), or null. These
    /// are then only defaults, and <see cref="Save"/> refuses to replace the choices still on disk.
    /// </summary>
    internal string? ReadFailure { get; private init; }

    /// <summary>
    /// Never throws. A missing, unreadable or malformed file gives defaults, and an unreadable one
    /// also sets <see cref="ReadFailure"/>; a wrong type or out-of-range value resets only that
    /// field. Numbers use the ranges the UI accepts.
    /// </summary>
    internal static UserPreferences Load(string path)
    {
        JsonObject document;
        // ReadDocument already maps a missing or malformed file to an empty document, so any
        // failure here means the file exists and its saved choices are unknown.
        try { document = GraphicsPreferences.ReadDocument(path); }
        catch (Exception ex) { return new UserPreferences { ReadFailure = ex.Message }; }
        var preferences = new UserPreferences();
        try
        {
            if (Child(document, Key) is not { } ui) return preferences;
            preferences.Port = ValidPort(Text(ui, "port"));
            preferences.DisplayInches = Flag(ui, "displayInches");
            preferences.XyStep = ValidJog(ReadJog(ui, "xyStep"), StepPresetCount, MaximumStepMm, DefaultXyStep);
            preferences.XyFeed = ValidJog(ReadJog(ui, "xyFeed"), FeedPresetCount, MaximumFeedMmPerMin, DefaultXyFeed);
            preferences.ZStep = ValidJog(ReadJog(ui, "zStep"), StepPresetCount, MaximumStepMm, DefaultZStep);
            preferences.ZFeed = ValidJog(ReadJog(ui, "zFeed"), FeedPresetCount, MaximumFeedMmPerMin, DefaultZFeed);
            preferences.WorkClearanceMm = ValidClearance(Number(ui, "workClearanceMm"));
            preferences.ColorByZ = Flag(ui, "colorByZ");
            preferences.ReverseWheelZoom = Flag(ui, "reverseWheelZoom");
            preferences.ShowStatusReports = Flag(ui, "showStatusReports");
            preferences.ConsoleExpanded = Flag(ui, "consoleExpanded");
            preferences.KeyboardJog = Flag(ui, "keyboardJog");
            if (Child(ui, "probe") is { } probe)
                preferences.Probe = ValidProbe(Number(probe, "plateThicknessMm"), Number(probe, "maxTravelMm"),
                    Number(probe, "feedMmPerMin"), Number(probe, "retractMm"));
            if (ui["commandHistory"] is JsonArray history)
                preferences.CommandHistory = ValidHistory(history.Select(entry => entry is JsonValue value
                    && value.TryGetValue(out string? command) ? command : null));
            if (Child(ui, "window") is { } window && Number(window, "left") is double left && Number(window, "top") is double top
                && Number(window, "width") is double width && Number(window, "height") is double height)
                preferences.Window = ValidPlacement(new WindowPlacement(left, top, width, height, Flag(window, "maximized")));
        }
        // Preferences are a convenience: any unexpected file content keeps the fields
        // validated so far and defaults for the rest, rather than preventing startup.
        catch (Exception) { }
        return preferences;
    }

    /// <summary>
    /// Replaces only "ui" in the shared document, preserving every other key, and writes it
    /// atomically. Throws on IO failure; an unreadable existing file is never overwritten, nor is
    /// one that was unreadable when these preferences were loaded, even once it can be read again.
    /// </summary>
    internal void Save(string path)
    {
        if (ReadFailure is not null)
            throw new InvalidOperationException("The settings file could not be read at startup, so it is not overwritten this session.");
        var document = GraphicsPreferences.ReadDocument(path);
        document[Key] = ToJson();
        GraphicsPreferences.WriteDocument(path, document);
    }

    internal static bool IsStorableCommand(string? command) => command is { Length: > 0 and <= MaximumCommandLength }
        && command.Trim().Length == command.Length && !command.Any(char.IsControl);

    private JsonObject ToJson()
    {
        // Values are validated again on the way out, so a bad assignment from the UI can
        // never write NaN, an unknown preset or an oversized history to disk.
        static JsonObject Jog(JogInputPreference input) => new() { ["preset"] = input.Preset, ["mm"] = input.Millimeters };
        var probe = ValidProbe(Probe.PlateThicknessMm, Probe.MaxTravelMm, Probe.FeedMmPerMin, Probe.RetractMm);
        var window = ValidPlacement(Window);
        return new JsonObject
        {
            ["port"] = ValidPort(Port),
            ["displayInches"] = DisplayInches,
            ["xyStep"] = Jog(ValidJog(XyStep, StepPresetCount, MaximumStepMm, DefaultXyStep)),
            ["xyFeed"] = Jog(ValidJog(XyFeed, FeedPresetCount, MaximumFeedMmPerMin, DefaultXyFeed)),
            ["zStep"] = Jog(ValidJog(ZStep, StepPresetCount, MaximumStepMm, DefaultZStep)),
            ["zFeed"] = Jog(ValidJog(ZFeed, FeedPresetCount, MaximumFeedMmPerMin, DefaultZFeed)),
            ["workClearanceMm"] = ValidClearance(WorkClearanceMm),
            ["colorByZ"] = ColorByZ,
            ["reverseWheelZoom"] = ReverseWheelZoom,
            ["showStatusReports"] = ShowStatusReports,
            ["consoleExpanded"] = ConsoleExpanded,
            ["keyboardJog"] = KeyboardJog,
            ["probe"] = new JsonObject
            {
                ["plateThicknessMm"] = probe.PlateThicknessMm,
                ["maxTravelMm"] = probe.MaxTravelMm,
                ["feedMmPerMin"] = probe.FeedMmPerMin,
                ["retractMm"] = probe.RetractMm
            },
            ["commandHistory"] = new JsonArray(ValidHistory(CommandHistory).Select(command => (JsonNode?)command).ToArray()),
            ["window"] = window is null ? null : new JsonObject
            {
                ["left"] = window.Left, ["top"] = window.Top, ["width"] = window.Width,
                ["height"] = window.Height, ["maximized"] = window.Maximized
            }
        };
    }

    private static JsonObject? Child(JsonObject parent, string name)
    {
        if (parent[name] is not JsonObject child) return null;
        // Materialize now so duplicate keys reject this object instead of throwing later.
        try { _ = child.Count; }
        catch (ArgumentException) { return null; }
        return child;
    }

    private static string? Text(JsonObject parent, string name) =>
        parent[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static bool Flag(JsonObject parent, string name) =>
        parent[name] is JsonValue value && value.TryGetValue(out bool flag) && flag;

    private static double? Number(JsonObject parent, string name) =>
        parent[name] is JsonValue value && value.TryGetValue(out double number) && double.IsFinite(number) ? number : null;

    private static JogInputPreference? ReadJog(JsonObject parent, string name)
    {
        if (Child(parent, name) is not { } input) return null;
        double millimeters = Number(input, "mm") ?? double.NaN;
        return input["preset"] switch
        {
            null => new JogInputPreference(null, millimeters),
            JsonValue value when value.TryGetValue(out int preset) => new JogInputPreference(preset, millimeters),
            _ => null
        };
    }

    private static bool InRange(double value, double minimum, double maximum) =>
        double.IsFinite(value) && value >= minimum && value <= maximum;

    private static string? ValidPort(string? port) =>
        port is { Length: > 0 and <= 256 } && !port.Any(char.IsControl) ? port : null;

    private static JogInputPreference ValidJog(JogInputPreference? input, int presetCount, double maximum, JogInputPreference fallback)
    {
        if (input is null) return fallback;
        // The same bound ReadMillimeters applies to typed and converted values.
        bool physical = double.IsFinite(input.Millimeters) && input.Millimeters > 0 && input.Millimeters <= maximum + 1e-9;
        if (input.Preset is not int preset) return physical ? input : fallback;
        if (preset < 0 || preset >= presetCount) return fallback;
        // A preset restores its own menu value; the stored millimeters are informational.
        return physical ? input : input with { Millimeters = fallback.Millimeters };
    }

    // The same bound the Work button applies to the Clearance Z text.
    private static double ValidClearance(double? clearance) => clearance is double value && double.IsFinite(value)
        && value > 0 && value <= MaximumWorkClearanceMm ? value : DefaultWorkClearanceMm;

    private static ProbePreferences ValidProbe(double? plateThickness, double? maxTravel, double? feed, double? retract)
    {
        static double Valid(double? value, double minimum, double maximum, double fallback) =>
            value is double number && InRange(number, minimum, maximum) ? number : fallback;
        return new ProbePreferences
        {
            PlateThicknessMm = plateThickness is double thickness
                && InRange(thickness, ProbePreferences.MinimumPlateThicknessMm, ProbePreferences.MaximumPlateThicknessMm) ? thickness : null,
            MaxTravelMm = Valid(maxTravel, ProbePreferences.MinimumMaxTravelMm, ProbePreferences.MaximumMaxTravelMm, ProbePreferences.DefaultMaxTravelMm),
            FeedMmPerMin = Valid(feed, ProbePreferences.MinimumFeedMmPerMin, ProbePreferences.MaximumFeedMmPerMin, ProbePreferences.DefaultFeedMmPerMin),
            RetractMm = Valid(retract, ProbePreferences.MinimumRetractMm, ProbePreferences.MaximumRetractMm, ProbePreferences.DefaultRetractMm)
        };
    }

    private static string[] ValidHistory(IEnumerable<string?> commands)
    {
        var history = new List<string>();
        foreach (var command in commands)
            if (IsStorableCommand(command) && (history.Count == 0 || history[^1] != command))
                history.Add(command!);
        return history.TakeLast(SavedCommandCount).ToArray();
    }

    // Screen validation happens in MainWindow; this only rejects values no window can have.
    private static WindowPlacement? ValidPlacement(WindowPlacement? window) => window is not null
        && InRange(window.Left, -1e6, 1e6) && InRange(window.Top, -1e6, 1e6)
        && InRange(window.Width, 1, 1e5) && InRange(window.Height, 1, 1e5) ? window : null;
}
