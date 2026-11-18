namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathRenderWorker
{
    private sealed partial class PathRaster
    {
        internal void MergeRapidCoverage(PathRaster other, CancellationToken cancellation)
        {
            if (_rapids.Length != other._rapids.Length) throw new ArgumentException("Rapid raster sizes must match.", nameof(other));
            int index = 0, width = System.Numerics.Vector<byte>.Count;
            if (System.Numerics.Vector.IsHardwareAccelerated)
            {
                for (; index <= _rapids.Length - width; index += width)
                {
                    if ((index & 65535) == 0) cancellation.ThrowIfCancellationRequested();
                    var merged = System.Numerics.Vector.Max(new System.Numerics.Vector<byte>(_rapids, index),
                        new System.Numerics.Vector<byte>(other._rapids, index));
                    merged.CopyTo(_rapids, index);
                }
            }
            for (; index < _rapids.Length; index++)
            {
                if ((index & 65535) == 0) cancellation.ThrowIfCancellationRequested();
                if (other._rapids[index] > _rapids[index]) _rapids[index] = other._rapids[index];
            }
            SegmentCount += other.SegmentCount;
            cancellation.ThrowIfCancellationRequested();
        }
    }
}
