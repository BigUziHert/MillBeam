using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathGpuRenderer
{
    internal const int MinimumGpuRapids = 1, MaximumGpuRapids = 262_144;
    internal static bool SharesCutSurface(int segmentCount) => segmentCount < 65_536;
    internal const long MaximumRapidKnownBytes = 64L * 1024 * 1024;
    internal bool UsesCutSurface { get; private init; }
    internal bool IsRapidLayer { get; }
    internal double MaximumSourceLength { get; }
    internal long VertexBytes => SegmentCount * 128L;
    // Set only by the deterministic regression suite, on the owning dispatcher.
    internal static Action? AfterFirstPairedDrawForChecks { get; set; }

    internal sealed record PreparedRapidGeometry(Vector3D Origin, float[] Vertices,
        double CoordinateError, double Radius, double MaximumSourceLength)
    {
        internal int Count => Vertices.Length / 6;
    }

    internal static bool TryGetRapidBufferBudget(int count, int width, int height,
        int previousWidth, int previousHeight, bool includeStaging, out long bytes, bool sharedSurface = false)
    {
        bytes = 0;
        int maxDimension = sharedSurface ? 16_384 : 4_096;
        if (count is < MinimumGpuRapids or > MaximumGpuRapids || width < 1 || width > maxDimension
            || height < 1 || height > maxDimension || (!sharedSurface && (long)width * height > 4_194_304)
            || previousWidth < 0 || previousHeight < 0 || previousWidth > 16384 || previousHeight > 16384) return false;
        long surface = (long)width * height * 4;
        long oldSurface = width == previousWidth && height == previousHeight ? 0 : (long)previousWidth * previousHeight * 4;
        // Known allocations: immutable quad vertices, one optional compact upload,
        // index/source-block tables, target plus one WPF surface reserve, and the old
        // target during native resize. Opaque driver/device allocations are additional.
        bytes = count * 128L + (includeStaging ? count * 24L : 0)
            + ((count + 511L) / 512) * 32
            + (sharedSurface ? 0 : 16_384L * 6 * sizeof(ushort) + surface * 2 + oldSurface);
        return bytes <= MaximumRapidKnownBytes;
    }

    internal static PreparedRapidGeometry? PrepareRapidGeometry(ToolpathGpuRapid[] segments,
        CancellationToken token, int width = 1, int height = 1, bool sharedSurface = false)
    {
        token.ThrowIfCancellationRequested();
        if (!TryGetRapidBufferBudget(segments.Length, width, height, 0, 0, true, out _, sharedSurface)) return null;
        var minimum = new Vector3D(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
        var maximum = new Vector3D(double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity);
        double maximumLength = 0;
        for (int index = 0; index < segments.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            var segment = segments[index];
            // Interactive dashes restart at segment boundaries. The settled CPU layer
            // preserves the exact accumulated dash phase across each connected stroke.
            Bound(segment.Start); Bound(segment.End);
            maximumLength = Math.Max(maximumLength, (segment.End - segment.Start).Length);
        }
        if (!double.IsFinite(maximumLength)) return null;
        var origin = minimum + (maximum - minimum) * .5;
        var vertices = new float[checked(segments.Length * 6)];
        int at = 0; double error = 0, radius = 0;
        for (int index = 0; index < segments.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            Add(segments[index].Start); Add(segments[index].End);
        }
        token.ThrowIfCancellationRequested();
        return new(origin, vertices, error, radius, maximumLength);
        void Bound(Vector3D point)
        {
            minimum = new(Math.Min(minimum.X, point.X), Math.Min(minimum.Y, point.Y), Math.Min(minimum.Z, point.Z));
            maximum = new(Math.Max(maximum.X, point.X), Math.Max(maximum.Y, point.Y), Math.Max(maximum.Z, point.Z));
        }
        void Add(Vector3D point)
        {
            var relative = point - origin;
            float x = (float)relative.X, y = (float)relative.Y, z = (float)relative.Z;
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                throw new NotSupportedException("Rapid coordinates exceed GPU precision.");
            vertices[at++] = x; vertices[at++] = y; vertices[at++] = z;
            error = Math.Max(error, Math.Abs(x - relative.X) + Math.Abs(y - relative.Y) + Math.Abs(z - relative.Z));
            radius = Math.Max(radius, Math.Abs(relative.X) + Math.Abs(relative.Y) + Math.Abs(relative.Z));
        }
    }

    internal static async Task<ToolpathGpuRenderer> CreateRapidAsync(IntPtr window, PreparedRapidGeometry geometry,
        ToolpathRenderWorker.FocusIndex focusIndex, CancellationToken token, ToolpathGpuRenderer? cuts = null)
    {
        token.ThrowIfCancellationRequested();
        // Dense overlapping travel retains maximum-coverage blending in its own
        // surface. Ordinary jobs avoid a second device, surface and compositor copy.
        bool shared = cuts is not null && SharesCutSurface(geometry.Count);
        IntPtr pointer;
        Check(shared ? MillBeamGpu_CreateSharedRapid(cuts!._handle, out pointer) : MillBeamGpu_CreateRapid(window, out pointer));
        var handle = new GpuHandle(pointer, Dispatcher.CurrentDispatcher);
        try
        {
            token.ThrowIfCancellationRequested();
            await UploadAsync(handle, geometry.Vertices, geometry.Count, token);
            return new(handle, geometry.Origin, geometry.Count, geometry.CoordinateError, geometry.Radius,
                [], focusIndex, rapidLayer: true, geometry.MaximumSourceLength) { UsesCutSurface = shared };
        }
        catch { handle.Dispose(); throw; }
    }

    internal bool CanRenderRapids(ToolpathCamera camera, double dpiX, double dpiY, out long bytes)
    {
        bytes = 0;
        double width = Math.Round(camera.Width * dpiX), height = Math.Round(camera.Height * dpiY);
        double error = ProjectionError(camera), length = MaximumSourceLength * camera.Scale;
        return IsRapidLayer && camera.Scale > 0 && dpiX > 0 && dpiY > 0
            && double.IsFinite(width) && double.IsFinite(height) && width is >= 1 and <= 16_384
            && height is >= 1 and <= 16_384 && double.IsFinite(error) && error <= .05
            && double.IsFinite(length) && length <= 32_768
            && TryGetRapidBufferBudget(SegmentCount, (int)width, (int)height, _width, _height, false, out bytes, UsesCutSurface);
    }

    internal static bool RenderPair(ToolpathGpuRenderer cuts, ToolpathGpuRenderer rapids,
        ToolpathCamera camera, double dpiX, double dpiY, out bool rapidBusy, bool briefCompositorWait = false)
    {
        cuts._owner.VerifyAccess(); rapids._owner.VerifyAccess();
        rapidBusy = false;
        if (!rapids.CanRenderRapids(camera, dpiX, dpiY, out _))
            throw new NotSupportedException("Rapid camera exceeds the independent precision or memory budget.");
        // At most one short wait per pair. The second layer stays nonblocking.
        bool cutsReady = cuts.Image.TryLock(new Duration(TimeSpan.FromMilliseconds(briefCompositorWait ? 1 : 0)));
        try
        {
            if (!cutsReady) return false;
            if (rapids.UsesCutSurface)
            {
                try
                {
                    cuts.RenderLocked(camera, dpiX, dpiY);
                    float scale = rapids.SetProjection(camera, cuts._width, cuts._height);
                    Check(MillBeamGpu_RenderRapidUnderCuts(rapids._handle, cuts._handle, rapids._right, rapids._up, scale));
                    cuts.CommitLocked();
                    return true;
                }
                catch { cuts.DetachLocked(); throw; }
            }
            bool rapidsReady = rapids.Image.TryLock(new Duration(TimeSpan.Zero));
            try
            {
                if (!rapidsReady) { rapidBusy = true; return false; }
                try
                {
                    cuts.RenderLocked(camera, dpiX, dpiY);
                    AfterFirstPairedDrawForChecks?.Invoke();
                    rapids.RenderLocked(camera, dpiX, dpiY);
                    cuts.CommitLocked(); rapids.CommitLocked();
                    return true;
                }
                catch
                {
                    // The first native surface may already have changed. Abandon both
                    // before unlocking so the caller can fall back without mixed cameras.
                    try { cuts.DetachLocked(); } finally { rapids.DetachLocked(); }
                    throw;
                }
            }
            finally { rapids.Image.Unlock(); }
        }
        finally { cuts.Image.Unlock(); }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MillBeamGpu_CreateSharedRapid(GpuHandle cuts, out IntPtr context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MillBeamGpu_RenderRapidUnderCuts(GpuHandle rapid, GpuHandle cuts, float[] right, float[] up, float pixelScale);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MillBeamGpu_CreateRapid(IntPtr window, out IntPtr context);
}
