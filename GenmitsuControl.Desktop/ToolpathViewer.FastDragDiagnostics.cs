using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    internal double FastDragPublishedAngularErrorDegrees()
    {
        if (_pathCamera is not { } published) return 180;
        var desired = _orbitOrientation;
        var publishedDirection = Vector3D.CrossProduct(published.Right, published.Up);
        double trace = Vector3D.DotProduct(desired.Right, published.Right)
            + Vector3D.DotProduct(desired.Up, published.Up)
            + Vector3D.DotProduct(desired.Direction, publishedDirection);
        return Math.Acos(Math.Clamp((trace - 1) / 2, -1, 1)) * 180 / Math.PI;
    }
}
