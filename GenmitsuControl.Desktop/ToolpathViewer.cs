using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

/// <summary>
/// An orthographic 3D toolpath viewport. All model positions are millimetres, in work
/// coordinates. This shows commanded motion, not simulated material removal.
/// </summary>
public sealed class ToolpathViewer : FrameworkElement
{
    private const int MaximumDrawnSegments = 200_000;
    private static readonly Brush BackgroundBrush = Brush("#F3F9FF");
    private static readonly Brush InkBrush = Brush("#193853");
    private static readonly Brush MutedBrush = Brush("#6C859A");
    private static readonly Brush CutBrush = Brush("#008CAD");
    private static readonly Brush RapidBrush = Brush("#A5B8C7");
    private static readonly Brush PreviewBrush = Brush("#F5A623");
    private static readonly Brush LiveBrush = Brush("#125CD8");
    private static readonly Brush[] AxisBrushes = { Brush("#CE626C"), Brush("#3E9F7C"), Brush("#5584CC") };
    private static readonly Pen GridPen = Pen("#DCE7EF", 0.7);
    private static readonly Pen ZeroGridPen = Pen("#C3D5E2", 1);
    private static readonly Pen CutPen = FrozenPen(CutBrush, 1.6);
    private static readonly Pen RapidPen = FrozenPen(RapidBrush, 1, DashStyles.Dash);
    private static readonly Typeface TextTypeface = new("Segoe UI");

    public static readonly DependencyProperty ShowRapidsProperty = DependencyProperty.Register(
        nameof(ShowRapids), typeof(bool), typeof(ToolpathViewer),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayInchesProperty = DependencyProperty.Register(
        nameof(DisplayInches), typeof(bool), typeof(ToolpathViewer),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool ShowRapids
    {
        get => (bool)GetValue(ShowRapidsProperty);
        set => SetValue(ShowRapidsProperty, value);
    }

    public bool DisplayInches
    {
        get => (bool)GetValue(DisplayInchesProperty);
        set => SetValue(DisplayInchesProperty, value);
    }

    private GCodeProgram? _program;
    private AxisPosition _center = new(0, 0, 0);
    private AxisPosition? _toolPosition;
    private AxisPosition? _previewPosition;
    private double[] _cumulativeLengths = Array.Empty<double>();
    private double _azimuth = -Math.PI / 4;
    private double _elevation = Math.PI / 5;
    private double _zoom = 1;
    private double _scale = 1;
    private double _fitScale = 1;
    private bool _fitNeeded = true;
    private Vector _pan;
    private Point? _dragStart;
    private bool _panning;
    private bool _geometryDirty = true;
    private int _segmentStride = 1;
    private StreamGeometry? _cutGeometry;
    private StreamGeometry? _rapidGeometry;

    public ToolpathViewer()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        MinWidth = 120;
        MinHeight = 150;
        ToolTip = "Drag to orbit · Mouse wheel to zoom · Right or middle drag to pan · Double-click to fit";
    }

    public void SetProgram(GCodeProgram? program)
    {
        _program = program;
        _toolPosition = null;
        _previewPosition = null;
        _cumulativeLengths = new double[(program?.Segments.Count ?? 0) + 1];
        if (program is not null)
        {
            for (int index = 0; index < program.Segments.Count; index++)
            {
                var segment = program.Segments[index];
                var x = segment.End.X - segment.Start.X;
                var y = segment.End.Y - segment.Start.Y;
                var z = segment.End.Z - segment.Start.Z;
                _cumulativeLengths[index + 1] = _cumulativeLengths[index] + Math.Sqrt(x * x + y * y + z * z);
            }
        }
        SetProgress(0);
        Fit();
    }

    public void SetView(string view)
    {
        switch (view.ToUpperInvariant())
        {
            case "TOP": _azimuth = 0; _elevation = Math.PI / 2; break;
            case "FRONT": _azimuth = 0; _elevation = 0; break;
            default: _azimuth = -Math.PI / 4; _elevation = Math.PI / 5; break;
        }
        Fit();
    }

    public void Fit()
    {
        _center = _program is { HasMotion: true } program
            ? new AxisPosition((program.Min.X + program.Max.X) / 2, (program.Min.Y + program.Max.Y) / 2,
                (program.Min.Z + program.Max.Z) / 2)
            : new AxisPosition(0, 0, 0);
        _zoom = 1;
        _pan = default;
        _fitNeeded = true;
        InvalidateGeometry();
    }

    /// <summary>Places the preview marker by travelled path length, not predicted machine time.</summary>
    public void SetProgress(double fraction)
    {
        if (_program is null || _program.Segments.Count == 0)
        {
            _previewPosition = null;
            InvalidateVisual();
            return;
        }

        fraction = double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) : 0;
        var distance = fraction * _cumulativeLengths[^1];
        var index = Array.BinarySearch(_cumulativeLengths, distance);
        if (index < 0) index = ~index - 1;
        index = Math.Clamp(index, 0, _program.Segments.Count - 1);
        var segment = _program.Segments[index];
        var length = _cumulativeLengths[index + 1] - _cumulativeLengths[index];
        var t = length > 0 ? Math.Clamp((distance - _cumulativeLengths[index]) / length, 0, 1) : 0;
        _previewPosition = new AxisPosition(
            segment.Start.X + (segment.End.X - segment.Start.X) * t,
            segment.Start.Y + (segment.End.Y - segment.Start.Y) * t,
            segment.Start.Z + (segment.End.Z - segment.Start.Z) * t);
        InvalidateVisual();
    }

    /// <summary>Pass a current work-coordinate position, or null to show the preview marker.</summary>
    public void SetToolPosition(AxisPosition? position)
    {
        if (position is not null && (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(position.Z)))
            position = null;
        if (Equals(_toolPosition, position)) return;
        _toolPosition = position;
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _fitNeeded = true;
        InvalidateGeometry();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 1 || ActualHeight < 1) return;
        dc.DrawRectangle(BackgroundBrush, null, new Rect(RenderSize));
        UpdateScale();
        DrawGrid(dc);

        if (_program is { HasMotion: true })
        {
            if (_geometryDirty) RebuildGeometry();
            if (ShowRapids && _rapidGeometry is not null) dc.DrawGeometry(null, RapidPen, _rapidGeometry);
            if (_cutGeometry is not null) dc.DrawGeometry(null, CutPen, _cutGeometry);
            DrawMarker(dc);
        }
        else
        {
            DrawEmptyState(dc);
        }

        DrawOrientation(dc);
        DrawText(dc, $"Work coordinates · {(DisplayInches ? "in" : "mm")}", 12, 16, 13, MutedBrush);
        if (_segmentStride > 1 && _program is { HasMotion: true })
            DrawText(dc, $"Large-file preview · every {_segmentStride}th move shown", 11, 16, ActualHeight - 27, MutedBrush);
    }

    private void RebuildGeometry()
    {
        var cuts = new StreamGeometry();
        var rapids = new StreamGeometry();
        using (var cutContext = cuts.Open())
        using (var rapidContext = rapids.Open())
        {
            if (_program is not null)
            {
                _segmentStride = Math.Max(1, (int)Math.Ceiling(_program.Segments.Count / (double)MaximumDrawnSegments));
                for (int index = 0; index < _program.Segments.Count; index += _segmentStride)
                {
                    var segment = _program.Segments[index];
                    var context = segment.Rapid ? rapidContext : cutContext;
                    context.BeginFigure(Project(segment.Start), false, false);
                    context.LineTo(Project(segment.End), true, false);
                }
            }
        }
        cuts.Freeze();
        rapids.Freeze();
        _cutGeometry = cuts;
        _rapidGeometry = rapids;
        _geometryDirty = false;
    }

    private void UpdateScale()
    {
        if (!_fitNeeded)
        {
            _scale = _fitScale * _zoom;
            return;
        }
        if (_program is not { HasMotion: true } program)
        {
            _fitScale = Math.Min(ActualWidth, ActualHeight) / 180;
            _scale = _fitScale * _zoom;
            _fitNeeded = false;
            return;
        }

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (double x in new[] { program.Min.X, program.Max.X })
        foreach (double y in new[] { program.Min.Y, program.Max.Y })
        foreach (double z in new[] { program.Min.Z, program.Max.Z })
        {
            var point = Rotate(x - _center.X, y - _center.Y, z - _center.Z);
            minX = Math.Min(minX, point.X); maxX = Math.Max(maxX, point.X);
            minY = Math.Min(minY, point.Y); maxY = Math.Max(maxY, point.Y);
        }
        _fitScale = Math.Min(Math.Max(40, ActualWidth - 100) / Math.Max(10, maxX - minX),
            Math.Max(40, ActualHeight - 120) / Math.Max(10, maxY - minY));
        _scale = _fitScale * _zoom;
        _fitNeeded = false;
    }

    private void DrawGrid(DrawingContext dc)
    {
        var program = _program is { HasMotion: true } ? _program : null;
        var span = program is null ? 120 : Math.Max(10, Math.Max(program.Max.X - program.Min.X, program.Max.Y - program.Min.Y));
        var spacing = NiceStep(span / (DisplayInches ? 25.4 : 1) / 10) * (DisplayInches ? 25.4 : 1);
        var floor = program is null ? 0 : Math.Min(0, program.Min.Z);
        var minX = Math.Floor(((program?.Min.X ?? -60) - span * 0.18) / spacing) * spacing;
        var maxX = Math.Ceiling(((program?.Max.X ?? 60) + span * 0.18) / spacing) * spacing;
        var minY = Math.Floor(((program?.Min.Y ?? -60) - span * 0.18) / spacing) * spacing;
        var maxY = Math.Ceiling(((program?.Max.Y ?? 60) + span * 0.18) / spacing) * spacing;
        for (int i = 0; i < 60; i++)
        {
            var x = minX + i * spacing;
            if (x > maxX + spacing * 0.01) break;
            dc.DrawLine(Math.Abs(x) < spacing * 0.01 ? ZeroGridPen : GridPen,
                Project(new AxisPosition(x, minY, floor)), Project(new AxisPosition(x, maxY, floor)));
        }
        for (int i = 0; i < 60; i++)
        {
            var y = minY + i * spacing;
            if (y > maxY + spacing * 0.01) break;
            dc.DrawLine(Math.Abs(y) < spacing * 0.01 ? ZeroGridPen : GridPen,
                Project(new AxisPosition(minX, y, floor)), Project(new AxisPosition(maxX, y, floor)));
        }
    }

    private void DrawMarker(DrawingContext dc)
    {
        var position = _toolPosition ?? _previewPosition;
        if (position is null) return;
        var point = Project(position);
        if (point.X < -12 || point.Y < -12 || point.X > ActualWidth + 12 || point.Y > ActualHeight + 12) return;
        var brush = _toolPosition is null ? PreviewBrush : LiveBrush;
        dc.DrawEllipse(Brushes.White, FrozenPen(brush, 2), point, 6, 6);
        dc.DrawEllipse(brush, null, point, 2.5, 2.5);
        dc.DrawLine(FrozenPen(brush, 1.5), new Point(point.X, point.Y - 12), new Point(point.X, point.Y - 7));
        dc.DrawLine(FrozenPen(brush, 1.5), new Point(point.X + 7, point.Y), new Point(point.X + 12, point.Y));
        var label = _toolPosition is null ? "PREVIEW" : "LIVE TOOL";
        var size = MeasureText(label, 10, brush);
        double x = Math.Clamp(point.X + 13, 8, Math.Max(8, ActualWidth - size.Width - 8));
        double y = Math.Clamp(point.Y - 22, 38, Math.Max(38, ActualHeight - 24));
        dc.DrawRoundedRectangle(Brushes.White, null, new Rect(x - 4, y - 2, size.Width + 8, size.Height + 4), 3, 3);
        dc.DrawText(size, new Point(x, y));
    }

    private void DrawEmptyState(DrawingContext dc)
    {
        var title = MeasureText("Your project, in 3D", 21, InkBrush);
        var detail = MeasureText("Import G-code to inspect the toolpath.", 13, MutedBrush);
        var center = new Point(ActualWidth / 2, ActualHeight / 2 - 10);
        var cardWidth = Math.Min(ActualWidth - 24, Math.Max(title.Width, detail.Width) + 44);
        dc.DrawRoundedRectangle(BackgroundBrush, null, new Rect(center.X - cardWidth / 2, center.Y - 26, cardWidth, 88), 10, 10);
        dc.DrawText(title, new Point(center.X - title.Width / 2, center.Y - 16));
        dc.DrawText(detail, new Point(center.X - detail.Width / 2, center.Y + 18));
    }

    private void DrawOrientation(DrawingContext dc)
    {
        var origin = new Point(ActualWidth - 49, ActualHeight - 49);
        var vectors = new[] { Rotate(27, 0, 0), Rotate(0, 27, 0), Rotate(0, 0, 27) };
        var labels = new[] { "X", "Y", "Z" };
        dc.DrawEllipse(Brushes.White, null, origin, 37, 37);
        for (int i = 0; i < vectors.Length; i++)
        {
            var endpoint = new Point(origin.X + vectors[i].X, origin.Y + vectors[i].Y);
            if ((endpoint - origin).Length < 3)
            {
                dc.DrawEllipse(AxisBrushes[i], null, origin, 3, 3);
                continue;
            }
            dc.DrawLine(FrozenPen(AxisBrushes[i], 1.8), origin, endpoint);
            var label = MeasureText(labels[i], 10, AxisBrushes[i]);
            dc.DrawText(label, new Point(endpoint.X - label.Width / 2, endpoint.Y - label.Height / 2));
        }
    }

    private Point Project(AxisPosition position)
    {
        var p = Rotate(position.X - _center.X, position.Y - _center.Y, position.Z - _center.Z);
        return new Point(ActualWidth / 2 + _pan.X + p.X * _scale, ActualHeight / 2 + _pan.Y + p.Y * _scale);
    }

    private Point Rotate(double x, double y, double z)
    {
        var horizontal = x * Math.Cos(_azimuth) - y * Math.Sin(_azimuth);
        var depth = x * Math.Sin(_azimuth) + y * Math.Cos(_azimuth);
        return new Point(horizontal, -depth * Math.Sin(_elevation) - z * Math.Cos(_elevation));
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Middle or MouseButton.Right)) return;
        Focus();
        if (e.ClickCount == 2 && e.ChangedButton == MouseButton.Left)
        {
            Fit();
            e.Handled = true;
            return;
        }
        _dragStart = e.GetPosition(this);
        _panning = e.ChangedButton != MouseButton.Left;
        Cursor = _panning ? Cursors.ScrollAll : Cursors.SizeAll;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragStart is not Point previous || !IsMouseCaptured) return;
        var current = e.GetPosition(this);
        var delta = current - previous;
        _dragStart = current;
        if (_panning) _pan += delta;
        else
        {
            _azimuth += delta.X * 0.009;
            _elevation = Math.Clamp(_elevation + delta.Y * 0.009, -Math.PI / 2, Math.PI / 2);
        }
        InvalidateGeometry();
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragStart is null) return;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragStart = null;
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        _zoom = Math.Clamp(_zoom * Math.Pow(1.15, e.Delta / 120d), 0.12, 25);
        InvalidateGeometry();
        e.Handled = true;
    }

    private void InvalidateGeometry()
    {
        _geometryDirty = true;
        InvalidateVisual();
    }

    private static double NiceStep(double value)
    {
        var power = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(value, 0.000001))));
        var fraction = value / power;
        return (fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10) * power;
    }

    private FormattedText MeasureText(string text, double size, Brush brush) => new(text, CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight, TextTypeface, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void DrawText(DrawingContext dc, string text, double size, double x, double y, Brush brush) =>
        dc.DrawText(MeasureText(text, size, brush), new Point(x, y));

    private static Brush Brush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private static Pen Pen(string color, double width) => FrozenPen(Brush(color), width);

    private static Pen FrozenPen(Brush brush, double width, DashStyle? dash = null)
    {
        var pen = new Pen(brush, width);
        if (dash is not null) pen.DashStyle = dash;
        pen.Freeze();
        return pen;
    }
}
