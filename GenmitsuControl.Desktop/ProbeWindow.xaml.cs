using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>
/// Collects touch-plate probe settings in display units and shows the live probe input.
/// It never commands the controller: it closes before anything moves, and MainWindow then
/// runs the probe with Software Stop reachable.
/// </summary>
public partial class ProbeWindow : Window
{
    private const double MillimetersPerInch = 25.4;
    // Declared before any brush field: static initializers run in source order.
    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.Ordinal);
    private static readonly SolidColorBrush ErrorText = Frozen("#9B2E3C");

    /// <summary>
    /// One numeric input. Bounds are the Core limits in millimetres; the displayed bounds
    /// are rounded inward, so every value the message offers is also accepted.
    /// </summary>
    private sealed class Field
    {
        internal required TextBox Input { get; init; }
        internal required string Name { get; init; }
        internal required string Unit { get; init; }
        internal required double Scale { get; init; }
        internal required double Minimum { get; init; }
        internal required double Maximum { get; init; }
        internal double? Saved { get; init; }
        internal string SavedText { get; init; } = "";
        /// <summary>Shown, not as an error, while the field is still empty.</summary>
        internal string? EmptyPrompt { get; init; }
        internal double DisplayMinimum => Math.Ceiling(Minimum / Scale * 1e4) / 1e4;
        internal double DisplayMaximum => Math.Floor(Maximum / Scale * 1e4) / 1e4;
    }

    private readonly Func<ControllerSnapshot?> _readSnapshot;
    private readonly DispatcherTimer _inputTimer;
    private readonly Field[] _fields;
    private readonly Field _thickness;

    /// <summary>The accepted settings in millimetres; null after Cancel, Esc or closing the window.</summary>
    internal ZProbeSettings? Settings { get; private set; }
    /// <summary>The probe input as last shown: true = triggered, false = not triggered, null = unknown.</summary>
    internal bool? ProbeTriggered { get; private set; }

    internal ProbeWindow(ProbePreferences saved, bool displayInches, Func<ControllerSnapshot?> readSnapshot)
    {
        ArgumentNullException.ThrowIfNull(saved);
        _readSnapshot = readSnapshot ?? throw new ArgumentNullException(nameof(readSnapshot));
        InitializeComponent();
        double scale = displayInches ? MillimetersPerInch : 1;
        string length = displayInches ? "in" : "mm", spoken = displayInches ? "inches" : "millimeters";
        Field Create(TextBox input, Label label, string caption, string name, bool feed, double minimum, double maximum, double? value,
            string? emptyPrompt = null)
        {
            string unit = feed ? length + "/min" : length;
            label.Content = $"{caption} ({unit})";
            AutomationProperties.SetName(input, $"{name} in {spoken}{(feed ? " per minute" : "")}");
            // An untouched field keeps its exact saved millimetres rather than re-reading
            // a rounded inch display, like the jog inputs' canonical values.
            string text = value is double mm ? Format(mm / scale) : "";
            input.Text = text;
            return new Field { Input = input, Name = name, Unit = unit, Scale = scale, Minimum = minimum, Maximum = maximum,
                Saved = value, SavedText = text, EmptyPrompt = emptyPrompt };
        }
        // The thickness stays empty until the operator enters one: a guessed value would
        // silently offset work zero by the difference.
        _thickness = Create(PlateThicknessInput, PlateThicknessLabel, "_Plate thickness", "Plate thickness", false,
            ProbePreferences.MinimumPlateThicknessMm, ProbePreferences.MaximumPlateThicknessMm, saved.PlateThicknessMm,
            "Enter the measured plate thickness to enable Start probe.");
        _fields = new[]
        {
            _thickness,
            Create(MaxTravelInput, MaxTravelLabel, "Max probe _travel", "Max probe travel", false,
                ProbePreferences.MinimumMaxTravelMm, ProbePreferences.MaximumMaxTravelMm, saved.MaxTravelMm),
            Create(ProbeFeedInput, ProbeFeedLabel, "Probe _feed", "Probe feed", true,
                ProbePreferences.MinimumFeedMmPerMin, ProbePreferences.MaximumFeedMmPerMin, saved.FeedMmPerMin),
            Create(RetractInput, RetractLabel, "_Retract", "Retract", false,
                ProbePreferences.MinimumRetractMm, ProbePreferences.MaximumRetractMm, saved.RetractMm)
        };
        // Attached after prefilling, so validation starts from the complete set of inputs.
        foreach (var field in _fields) field.Input.TextChanged += (_, _) => Validate();
        Validate();
        RefreshProbeInput();
        // The controller polls status every ~400 ms; read the latest snapshot twice as often.
        _inputTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _inputTimer.Tick += (_, _) => RefreshProbeInput();
        Loaded += (_, _) =>
        {
            _inputTimer.Start();
            // Focus the first input that still needs a value.
            var first = _fields.FirstOrDefault(field => !TryRead(field, out _, out _)) ?? _thickness;
            first.Input.Focus();
            first.Input.SelectAll();
        };
    }

    /// <summary>
    /// Validates every field. On success records <see cref="Settings"/> and closes the dialog;
    /// otherwise shows the first problem, focuses that field and returns false. Used by
    /// Start probe and by the smoke test, which shows this dialog without a nested loop.
    /// </summary>
    internal bool TryAccept()
    {
        if (!TryReadSettings(out var settings, out var problem, out var field))
        {
            ShowMessage(problem, error: true);
            field.Input.Focus();
            field.Input.SelectAll();
            return false;
        }
        Settings = settings;
        Close();
        return true;
    }

    private void Start_Click(object sender, RoutedEventArgs e) => TryAccept();
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && !e.Handled) { e.Handled = true; Close(); }
    }

    protected override void OnClosed(EventArgs e)
    {
        _inputTimer.Stop();
        base.OnClosed(e);
    }

    private void Validate()
    {
        bool valid = TryReadSettings(out var settings, out var problem, out var field);
        StartProbeButton.IsEnabled = valid;
        if (valid)
        {
            var travel = _fields[1];
            ShowMessage($"Moves down at most {Format(settings!.MaxTravel / travel.Scale)} {travel.Unit} at "
                + $"{Format(settings.FeedRate / travel.Scale)} {_fields[2].Unit}, then retracts up to {Format(settings.Retract / travel.Scale)} {travel.Unit}.", error: false);
        }
        // An empty thickness is the expected starting point, not a mistake.
        else ShowMessage(problem, error: field.EmptyPrompt is null || field.Input.Text.Trim().Length > 0);
    }

    private bool TryReadSettings(out ZProbeSettings? settings, out string problem, out Field field)
    {
        settings = null;
        var values = new double[_fields.Length];
        for (int i = 0; i < _fields.Length; i++)
        {
            field = _fields[i];
            if (!TryRead(field, out values[i], out problem)) return false;
        }
        field = _thickness;
        problem = "";
        settings = new ZProbeSettings(values[0], values[1], values[2], values[3]);
        return true;
    }

    private static bool TryRead(Field field, out double millimeters, out string problem)
    {
        millimeters = double.NaN;
        string text = field.Input.Text.Trim();
        string range = $"{field.Name} must be between {Format(field.DisplayMinimum)} and {Format(field.DisplayMaximum)} {field.Unit}.";
        if (field.Saved is double saved && text == field.SavedText)
        {
            millimeters = saved;
            problem = range;
            return saved >= field.Minimum && saved <= field.Maximum;
        }
        if (text.Length == 0)
        {
            problem = field.EmptyPrompt ?? $"Enter the {field.Name.ToLowerInvariant()}.";
            return false;
        }
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) &&
            !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            problem = $"{field.Name} must be a number.";
            return false;
        }
        problem = range;
        // Comparisons written this way also reject NaN; the millimetre check is Core's own limit.
        if (!(value >= field.DisplayMinimum && value <= field.DisplayMaximum)) return false;
        millimeters = value * field.Scale;
        return millimeters >= field.Minimum && millimeters <= field.Maximum;
    }

    private void ShowMessage(string text, bool error)
    {
        ProbeValidationText.Text = text;
        ProbeValidationText.Foreground = error ? ErrorText : (Brush)FindResource("Muted");
    }

    private void RefreshProbeInput()
    {
        var snapshot = _readSnapshot();
        bool connected = snapshot?.Connected == true;
        // Null while disconnected or while status is stale: an old pin state is not shown as live.
        string? pins = connected ? snapshot!.InputPins : null;
        ProbeTriggered = pins is null ? null : pins.Contains('P');
        (string text, string detail, string background, string border, string dot) = ProbeTriggered switch
        {
            true => ("Probe input: TRIGGERED", "Circuit closed. Separate the plate from the bit: probing is refused while triggered.",
                "#D5F8ED", "#A4ECDD", "#00CCA7"),
            false => ("Probe input: not triggered", "To test the wiring, touch the plate to the bit: this should change to TRIGGERED.",
                "#EEF2F9", "#DAE3F1", "#A5ADC2"),
            null => ("Probe input: unknown", connected ? "Waiting for a fresh status report from the controller."
                : "Connect the controller to read the probe input.", "#FFF3D8", "#E8CB83", "#E6B943")
        };
        if (ProbeInputText.Text == text && ProbeInputDetail.Text == detail) return;
        ProbeInputText.Text = text;
        ProbeInputDetail.Text = detail;
        ProbeInputBorder.Background = Frozen(background);
        ProbeInputBorder.BorderBrush = Frozen(border);
        ProbeInputDot.Fill = Frozen(dot);
    }

    private static string Format(double value) => value.ToString("0.####", CultureInfo.CurrentCulture);

    private static SolidColorBrush Frozen(string hex)
    {
        if (BrushCache.TryGetValue(hex, out var brush)) return brush;
        brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        BrushCache.Add(hex, brush);
        return brush;
    }
}
