using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using GenmitsuControl.Core;
using Microsoft.Win32.SafeHandles;

namespace GenmitsuControl.Desktop;

internal readonly record struct ToolpathGpuRapid(Vector3D Start, Vector3D End, bool StartsStroke);

/// <summary>Retains source segments on the GPU; a camera update changes only shader constants.</summary>
internal sealed partial class ToolpathGpuRenderer : IDisposable
{
    private const string Library = "MillBeam.ViewerGpu.dll";
    // Resolve using the assembly's P/Invoke search policy, including single-file extraction.
    private static readonly Lazy<string?> LibraryProbe = new(ProbeLibrary);
    internal static string? LibraryFailure => LibraryProbe.Value;
    private static string? ProbeLibrary()
    {
        try
        {
            var library = NativeLibrary.Load(Library, typeof(ToolpathGpuRenderer).Assembly, null);
            try
            {
                foreach (var method in typeof(ToolpathGpuRenderer).GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic))
                {
                    var imports = method.GetCustomAttributes(typeof(DllImportAttribute), false);
                    if (imports.Length == 1 && imports[0] is DllImportAttribute import && import.Value == Library)
                        NativeLibrary.GetExport(library, import.EntryPoint ?? method.Name);
                }
            }
            finally { NativeLibrary.Free(library); }
            return null;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return error.Message; }
    }

    private readonly GpuHandle _handle;
    private readonly Dispatcher _owner;
    private readonly float[] _right = new float[4], _up = new float[4];
    private int _width, _height;
    private D3DImage? _image;
    internal D3DImage Image
    {
        get { _owner.VerifyAccess(); return _image ??= new D3DImage(); }
    }
    internal Vector3D Origin { get; }
    internal int SegmentCount { get; }
    internal double CoordinateError { get; }
    internal double Radius { get; }
    internal ToolpathGpuRapid[] Rapids { get; }
    internal ToolpathRenderWorker.FocusIndex FocusIndex { get; }
    internal bool HasFrame { get; private set; }
    private bool _colorByZ;
    internal string? DepthColorFailure { get; private set; }
    internal bool ColorByZ
    {
        get => _colorByZ;
        set
        {
            if (_colorByZ == value) return;
            _colorByZ = value;
            _projectedCamera = null;
        }
    }
    private float[]? _groupDepth;
    private readonly float[] _depthAxes = new float[4];
    private double _minCutZ, _heightScale;
    internal double GpuMilliseconds
    {
        get { _owner.VerifyAccess(); return MillBeamGpu_GetLastGpuMilliseconds(_handle); }
    }

    private ToolpathGpuRenderer(GpuHandle handle, Vector3D origin, int count, double error, double radius,
        ToolpathGpuRapid[] rapids, ToolpathRenderWorker.FocusIndex focusIndex, bool rapidLayer = false, double maximumSourceLength = 0)
    {
        _handle = handle; _owner = Dispatcher.CurrentDispatcher; Origin = origin; SegmentCount = count;
        CoordinateError = error; Radius = radius; Rapids = rapids; FocusIndex = focusIndex;
        IsRapidLayer = rapidLayer; MaximumSourceLength = maximumSourceLength;
    }

    // One origin per native index-buffer batch. Panning or zooming changes only
    // its screen translation, computed in double before supplying shader constants.
    private const int CutsPerGroup = 16_384;
    internal readonly record struct CutGroup(Vector3D Center, Vector3D HalfSpan, Vector3D StorageError);
    internal sealed record CutLevel(int First, int Count, double Tolerance, CutGroup[] Groups);
    internal sealed record PreparedGeometry(Vector3D Origin, int CutCount, float[] Vertices,
        CutLevel[] Levels, ToolpathGpuRapid[] Rapids, ToolpathRenderWorker.FocusIndex FocusIndex);
    private CutLevel[] _levels = Array.Empty<CutLevel>();
    private float[] _groupProjection = Array.Empty<float>();
    private ToolpathCamera? _projectedCamera;
    private int _selectedLevel;
    private double _cutProjectionError;
    private double _projectionMargin = 4;
    internal int PublishedCutCount { get; private set; }
    internal int SelectedCutCount => _levels.Length == 0 ? SegmentCount : _levels[_selectedLevel].Count;

    // This phase owns no native resources and may be cancelled or abandoned on a worker.
    internal static PreparedGeometry PrepareGeometry(GCodeProgram program, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var origin = new Vector3D(program.Min.X + (program.Max.X - program.Min.X) / 2,
            program.Min.Y + (program.Max.Y - program.Min.Y) / 2, program.Min.Z + (program.Max.Z - program.Min.Z) / 2);
        int cuts = 0;
        var rapids = new List<ToolpathGpuRapid>();
        bool previousRapid = false;
        Vector3D previousEnd = default;
        int visited = 0;
        var focusIndex = new ToolpathRenderWorker.FocusIndexBuilder(program, token);
        foreach (var segment in program.Segments)
        {
            if ((visited++ & 4095) == 0) token.ThrowIfCancellationRequested();
            focusIndex.AddSegment(segment);
            var start = new Vector3D(segment.Start.X, segment.Start.Y, segment.Start.Z);
            var end = new Vector3D(segment.End.X, segment.End.Y, segment.End.Z);
            if (segment.Rapid) rapids.Add(new(start, end, !previousRapid || start != previousEnd)); else cuts++;
            previousRapid = segment.Rapid; previousEnd = end;
        }
        var simplified = PrepareSimplifiedCutLevels(program, cuts, token);
        int total = checked(cuts + simplified.Sum(level => level.Endpoints.Length / 2));
        var vertices = new float[checked(total * 6)];
        var groups = new List<CutGroup>();
        var levels = new List<CutLevel>();
        var staging = new Vector3D[Math.Min(total, CutsPerGroup) * 2];
        int output = 0, used = 0, first = 0;
        void Flush()
        {
            if (used == 0) return;
            var min = staging[0];
            var max = min;
            for (int i = 1; i < used; i++)
            {
                var point = staging[i];
                min = new(Math.Min(min.X, point.X), Math.Min(min.Y, point.Y), Math.Min(min.Z, point.Z));
                max = new(Math.Max(max.X, point.X), Math.Max(max.Y, point.Y), Math.Max(max.Z, point.Z));
            }
            var center = min + (max - min) / 2;
            var halfSpan = (max - min) / 2;
            Vector3D error = default;
            for (int i = 0; i < used; i++)
            {
                var point = staging[i] - center;
                float x = (float)point.X, y = (float)point.Y, z = (float)point.Z;
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                    throw new NotSupportedException("Toolpath coordinates exceed GPU precision.");
                error = new(Math.Max(error.X, Math.Abs(point.X - x)), Math.Max(error.Y, Math.Abs(point.Y - y)),
                    Math.Max(error.Z, Math.Abs(point.Z - z)));
                vertices[output++] = x; vertices[output++] = y; vertices[output++] = z;
            }
            groups.Add(new(center, halfSpan, error));
            used = 0;
            token.ThrowIfCancellationRequested();
        }
        void Add(Vector3D point)
        {
            staging[used++] = point;
            if (used == staging.Length) Flush();
        }
        void FinishLevel(double tolerance)
        {
            Flush();
            levels.Add(new(first, output / 6 - first, tolerance, groups.ToArray()));
            first = output / 6;
            groups.Clear();
        }
        visited = 0;
        foreach (var segment in program.Segments)
        {
            if ((visited++ & 4095) == 0) token.ThrowIfCancellationRequested();
            if (segment.Rapid) continue;
            Add(new(segment.Start.X, segment.Start.Y, segment.Start.Z));
            Add(new(segment.End.X, segment.End.Y, segment.End.Z));
        }
        FinishLevel(0);
        foreach (var level in simplified)
        {
            foreach (var point in level.Endpoints) Add(point);
            FinishLevel(level.Tolerance);
        }
        return new PreparedGeometry(origin, cuts, vertices, levels.ToArray(), rapids.ToArray(), focusIndex.Complete());
    }

    internal static List<(double Tolerance, Vector3D[] Endpoints)> PrepareSimplifiedCutLevels(
        GCodeProgram program, int cuts, CancellationToken token)
    {
        var simplified = new List<(double Tolerance, Vector3D[] Endpoints)>();
        if (cuts >= 100_000)
        {
            double extent = (new Vector3D(program.Max.X, program.Max.Y, program.Max.Z)
                - new Vector3D(program.Min.X, program.Min.Y, program.Min.Z)).Length;
            int budget = Math.Min(80_000, cuts / 12);
            foreach (double divisor in new[] { 4_096d, 32_768d, 262_144d })
            {
                double tolerance = extent / divisor;
                var pairs = ToolpathRenderWorker.TrySimplifyGpuCuts(program, tolerance, budget, token);
                if (pairs == null) break;
                // If two levels have the same count, keep the finer bound. A denser
                // level is retained only when it buys a distinct scale range.
                if (simplified.Count > 0 && pairs.Length == simplified[^1].Endpoints.Length)
                    simplified.RemoveAt(simplified.Count - 1);
                simplified.Add((tolerance, pairs));
            }
        }
        return simplified;
    }

    // Create/release the D3D9Ex device on its HWND thread. No D3DImage uses the
    // device during upload. D3DCREATE_MULTITHREADED allows the worker to fill the
    // buffer, and the owner awaits that worker before disposing on cancellation.
    internal static async Task<ToolpathGpuRenderer> CreateAsync(IntPtr window, PreparedGeometry geometry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Check(MillBeamGpu_Create(window, out var pointer));
        var handle = new GpuHandle(pointer, Dispatcher.CurrentDispatcher);
        try
        {
            var levels = geometry.Levels;
            try
            {
                await UploadAsync(handle, geometry.Vertices, geometry.Vertices.Length / 6, token);
            }
            catch (COMException error) when (levels.Length > 1 &&
                (error.HResult == unchecked((int)0x8876017C) || error.HResult == unchecked((int)0x8007000E)))
            {
                // D3DERR_OUTOFVIDEOMEMORY / E_OUTOFMEMORY: the full source comes first.
                // Drop optional detail levels if their additional allocation does not fit.
                await UploadAsync(handle, geometry.Vertices, geometry.CutCount, token);
                levels = new[] { geometry.Levels[0] };
            }
            return new ToolpathGpuRenderer(handle, geometry.Origin, geometry.CutCount,
                0, 0, geometry.Rapids, geometry.FocusIndex)
            {
                _levels = levels,
                _groupProjection = new float[geometry.Levels[0].Groups.Length * 3]
            };
        }
        catch { handle.Dispose(); throw; }
    }

    private static async Task UploadAsync(GpuHandle handle, float[] vertices, int count, CancellationToken token)
    {
        await Task.Run(() => Check(MillBeamGpu_UploadCuts(handle, vertices, count)), token);
        token.ThrowIfCancellationRequested();
    }

    // A conservative bound includes both stored-coordinate and float shader arithmetic error.
    // Very large offscreen translations retain the double-precision CPU rendering path.
    internal double ProjectionError(ToolpathCamera camera, double dpiX = 1, double dpiY = 1)
    {
        if (_levels.Length != 0)
        {
            double pixelScale = Math.Min(Math.Round(camera.Width * dpiX) / camera.Width,
                Math.Round(camera.Height * dpiY) / camera.Height);
            double margin = 1 + 3 / Math.Min(1, pixelScale);
            if (_projectedCamera != camera || margin != _projectionMargin)
            {
                _projectionMargin = margin;
                UpdateCutProjection(camera);
            }
            return _cutProjectionError;
        }
        var shift = Origin - camera.Center;
        double offset = Math.Abs(camera.Width / 2 + camera.PanX) + Math.Abs(camera.Height / 2 + camera.PanY)
            + (Math.Abs(shift.X) + Math.Abs(shift.Y) + Math.Abs(shift.Z)) * camera.Scale;
        return CoordinateError * camera.Scale + (Radius * camera.Scale + offset) * 0.0000005;
    }

    private void UpdateCutProjection(ToolpathCamera camera)
    {
        _projectedCamera = camera;
        _selectedLevel = 0;
        // A subpixel Z ripple may still span the entire visible color ramp.
        for (int i = 1; !ColorByZ && i < _levels.Length; i++)
        {
            if (_levels[i].Tolerance * camera.Scale <= .025) { _selectedLevel = i; break; }
        }
        _cutProjectionError = ProjectGroups(_levels[_selectedLevel], camera);
        if (_selectedLevel != 0 && _cutProjectionError > .05)
        {
            _selectedLevel = 0;
            _cutProjectionError = ProjectGroups(_levels[0], camera);
        }
    }

    private double ProjectGroups(CutLevel level, ToolpathCamera camera)
    {
        double geometryError = level.Tolerance * camera.Scale;
        double maxError = geometryError;
        bool anyVisible = false;
        for (int i = 0; i < level.Groups.Length; i++)
        {
            var group = level.Groups[i];
            var shift = group.Center - camera.Center;
            double x = camera.Width / 2 + camera.PanX + Vector3D.DotProduct(shift, camera.Right) * camera.Scale;
            double y = camera.Height / 2 + camera.PanY - Vector3D.DotProduct(shift, camera.Up) * camera.Scale;
            double Span(Vector3D extent, Vector3D axis) => (extent.X * Math.Abs(axis.X)
                + extent.Y * Math.Abs(axis.Y) + extent.Z * Math.Abs(axis.Z)) * camera.Scale;
            double rx = Span(group.HalfSpan, camera.Right), ry = Span(group.HalfSpan, camera.Up);
            double errorX = Span(group.StorageError, camera.Right) + (rx + Math.Abs(x)) * 5e-7;
            double errorY = Span(group.StorageError, camera.Up) + (ry + Math.Abs(y)) * 5e-7;
            double margin = _projectionMargin + errorX + errorY;
            bool outside = x + rx < -margin || y + ry < -margin
                || x - rx > camera.Width + margin || y - ry > camera.Height + margin;
            bool inside = x - rx >= 0 && x + rx <= camera.Width && y - ry >= 0 && y + ry <= camera.Height;
            _groupProjection[i * 3] = (float)x;
            _groupProjection[i * 3 + 1] = (float)y;
            _groupProjection[i * 3 + 2] = outside ? -1 : inside ? 1 : 0;
            if (outside) continue;
            anyVisible = true;
            maxError = Math.Max(maxError, geometryError + Math.Sqrt(errorX * errorX + errorY * errorY));
        }
        // Avoid handing enormous translations to a float projection, even for a blank view.
        double blankError = (Math.Abs(camera.PanX) + Math.Abs(camera.PanY)
            + (Origin - camera.Center).Length * camera.Scale) * 5e-7;
        return anyVisible ? maxError : Math.Max(maxError, blankError);
    }

    internal bool Render(ToolpathCamera camera, double dpiX, double dpiY, bool briefCompositorWait = false)
    {
        _owner.VerifyAccess();
        bool available = Image.TryLock(new Duration(TimeSpan.FromMilliseconds(briefCompositorWait ? 1 : 0)));
        try
        {
            // WPF increments D3DImage's lock count even when TryLock times out.
            // Balance every attempt; otherwise one busy compositor leaves it locked forever.
            if (!available) return false;
            RenderLocked(camera, dpiX, dpiY);
            CommitLocked();
            return true;
        }
        finally { Image.Unlock(); }
    }

    private void RenderLocked(ToolpathCamera camera, double dpiX, double dpiY)
    {
        int width = checked((int)Math.Round(camera.Width * dpiX));
        int height = checked((int)Math.Round(camera.Height * dpiY));
        if (width < 1 || height < 1 || width > 16384 || height > 16384)
            throw new NotSupportedException("Viewport exceeds GPU surface dimensions.");
        if (width != _width || height != _height)
        {
            DetachLocked();
            Check(MillBeamGpu_Resize(_handle, width, height));
            _width = width; _height = height;
        }
        float pixelScale = SetProjection(camera, width, height);
        if (_levels.Length == 0)
        {
            Check(MillBeamGpu_Render(_handle, _right, _up, pixelScale));
            return;
        }
        ProjectionError(camera, dpiX, dpiY);
        var level = _levels[_selectedLevel];
        if (ColorByZ && level.Count > 0)
        {
            RenderDepth(camera, level, pixelScale, width, height);
            return;
        }
        Check(MillBeamGpu_RenderCuts(_handle, _right, _up, pixelScale, _groupProjection, width / camera.Width,
            height / camera.Height, level.First, level.Count, CutsPerGroup));
    }

    private void RenderDepth(ToolpathCamera camera, CutLevel level, float pixelScale, int width, int height)
    {
        if (_groupDepth is null)
        {
            var groups = _levels[0].Groups;
            _minCutZ = groups.Min(group => group.Center.Z - group.HalfSpan.Z);
            var maxZ = groups.Max(group => group.Center.Z + group.HalfSpan.Z);
            _heightScale = maxZ > _minCutZ ? 1 / (maxZ - _minCutZ) : 0;
            _groupDepth = new float[2 * groups.Length];
        }
        // Use the visible groups' extent along the camera axis. A shallow Z
        // separation remains resolvable when cuts are far apart in XY.
        Vector3D forward = Vector3D.CrossProduct(camera.Right, camera.Up);
        double near = double.NegativeInfinity, far = double.PositiveInfinity;
        for (int i = 0; i < level.Groups.Length; i++)
        {
            if (_groupProjection[3 * i + 2] < 0) continue;
            var group = level.Groups[i];
            double center = Vector3D.DotProduct(group.Center - Origin, forward);
            double span = Math.Abs(forward.X) * group.HalfSpan.X + Math.Abs(forward.Y) * group.HalfSpan.Y
                + Math.Abs(forward.Z) * group.HalfSpan.Z;
            far = Math.Min(far, center - span);
            near = Math.Max(near, center + span);
        }
        double depthScale = near > far ? .98 / (near - far) : 0;
        double middle = depthScale > 0 ? far + (near - far) / 2 : 0;
        Vector3D direction = forward * depthScale;
        _depthAxes[0] = (float)direction.X;
        _depthAxes[1] = (float)direction.Y;
        _depthAxes[2] = (float)direction.Z;
        _depthAxes[3] = (float)_heightScale;
        for (int i = 0; i < level.Groups.Length; i++)
        {
            var center = level.Groups[i].Center;
            _groupDepth[2 * i] = (float)(.5 + (Vector3D.DotProduct(center - Origin, forward) - middle) * depthScale);
            _groupDepth[2 * i + 1] = _heightScale == 0 ? 1 : (float)((center.Z - _minCutZ) * _heightScale);
        }
        try
        {
            Check(MillBeamGpu_RenderDepthCuts(_handle, _right, _up, pixelScale, _groupProjection, width / camera.Width,
                height / camera.Height, level.First, level.Count, CutsPerGroup, _depthAxes, _groupDepth));
        }
        catch (COMException error) when (!ToolpathViewer.IsDeviceError(error))
        {
            DepthColorFailure = error.Message;
            throw;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MillBeamGpu_RenderDepthCuts(GpuHandle handle, float[] right, float[] up, float pixelScale,
        float[] offsets, double sx, double sy, int first, int count, int groupSize, float[] axes, float[] depth);

    private float SetProjection(ToolpathCamera camera, int width, int height)
    {
        double sx = width / camera.Width, sy = height / camera.Height;
        var shift = Origin - camera.Center;
        _right[0] = (float)(camera.Right.X * camera.Scale * sx);
        _right[1] = (float)(camera.Right.Y * camera.Scale * sx);
        _right[2] = (float)(camera.Right.Z * camera.Scale * sx);
        _right[3] = (float)((camera.Width / 2 + camera.PanX + Vector3D.DotProduct(shift, camera.Right) * camera.Scale) * sx);
        _up[0] = (float)(-camera.Up.X * camera.Scale * sy);
        _up[1] = (float)(-camera.Up.Y * camera.Scale * sy);
        _up[2] = (float)(-camera.Up.Z * camera.Scale * sy);
        _up[3] = (float)((camera.Height / 2 + camera.PanY - Vector3D.DotProduct(shift, camera.Up) * camera.Scale) * sy);
        return (float)Math.Min(sx, sy);
    }

    private void CommitLocked()
    {
        Image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, MillBeamGpu_GetSurface(_handle), true);
        Image.AddDirtyRect(new Int32Rect(0, 0, _width, _height));
        PublishedCutCount = SelectedCutCount;
        HasFrame = true;
    }

    private void DetachLocked()
    {
        Image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero);
        HasFrame = false;
    }

    public void Dispose()
    {
        _owner.VerifyAccess();
        if (_image is { } image)
        {
            // WPF owns its own COM reference until it drops the old drawing.
            // If its compositor is stalled, retire our reference without waiting.
            bool available = image.TryLock(new Duration(TimeSpan.Zero));
            try { if (available) image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero); }
            finally { image.Unlock(); }
        }
        _handle.Dispose();
    }

    private static void Check(int result)
    {
        if (result >= 0) return;
        string? message = Marshal.PtrToStringAnsi(MillBeamGpu_GetLastError(IntPtr.Zero));
        throw new COMException(message ?? $"Direct3D error 0x{result:X8}", result);
    }

    private sealed class GpuHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly Dispatcher _owner;
        public GpuHandle(IntPtr pointer, Dispatcher owner) : base(true) { _owner = owner; SetHandle(pointer); }
        protected override bool ReleaseHandle()
        {
            if (_owner.CheckAccess()) MillBeamGpu_Destroy(handle);
            else if (!_owner.HasShutdownStarted && !_owner.HasShutdownFinished)
            {
                // Finalization must never block waiting for a UI message pump. Capture only
                // the pointer; the dispatcher owns its eventual release, not this SafeHandle.
                IntPtr pointer = handle;
                try { _owner.BeginInvoke(DispatcherPriority.Send, new Action(() => MillBeamGpu_Destroy(pointer))); }
                catch (InvalidOperationException) when (_owner.HasShutdownStarted || _owner.HasShutdownFinished) { }
            }
            // After dispatcher shutdown the owning thread cannot safely release D3D. Normal
            // paths dispose explicitly; any abandoned shutdown resource is reclaimed by the OS
            // at process exit instead of calling Direct3D from the finalizer thread.
            return true;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr MillBeamGpu_GetLastError(IntPtr context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int MillBeamGpu_Create(IntPtr window, out IntPtr context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int MillBeamGpu_UploadCuts(GpuHandle context, float[] vertices, int count);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int MillBeamGpu_Resize(GpuHandle context, int width, int height);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int MillBeamGpu_Render(GpuHandle context, float[] right, float[] up, float pixelScale);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int MillBeamGpu_RenderCuts(GpuHandle context,
        float[] right, float[] up, float pixelScale, float[] offsets, double sx, double sy, int first, int count, int groupSize);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr MillBeamGpu_GetSurface(GpuHandle context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern double MillBeamGpu_GetLastGpuMilliseconds(GpuHandle context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void MillBeamGpu_Destroy(IntPtr context);
}
