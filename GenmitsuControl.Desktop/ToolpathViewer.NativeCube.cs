using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    internal readonly record struct CubeState(string? Hover, bool AreaHovered, bool Dragging);
    private CubeState CurrentCubeState => new(_cubeHover, _cubeAreaHovered, _cubeDragging);

    // Six textured faces with normal/hover colors and visible/hidden labels,
    // then two icon states per control. Each 64-DIP square has a filtering gutter.
    internal sealed class CubeAtlas
    {
        internal const int TilesAcross = 8, TilePixels = 132, ContentPixels = 128, Gutter = 2;
        internal const int Width = TilesAcross * TilePixels, Height = 5 * TilePixels, WhiteTile = 38;
        internal readonly byte[] Pixels = new byte[Width * Height * 4];
        private static readonly Lazy<Task<CubeAtlas>> Shared = new(() =>
        {
            var ready = new TaskCompletionSource<CubeAtlas>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { ready.SetResult(new CubeAtlas()); }
                catch (Exception error) { ready.SetException(error); }
            }) { Name = "MillBeam view cube artwork", IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return ready.Task;
        });
        internal static Task<CubeAtlas> Load() => Shared.Value;
        internal static int FaceTile(int face, bool label, bool hover) => face * 4 + (label ? 2 : 0) + (hover ? 1 : 0);
        internal static int IconTile(int button, bool active) => 24 + button * 2 + (active ? 1 : 0);

        private CubeAtlas()
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                void Center(int tile)
                {
                    dc.PushTransform(new TranslateTransform((tile % TilesAcross * TilePixels + Gutter) / 2.0 + 32,
                        (tile / TilesAcross * TilePixels + Gutter) / 2.0 + 32));
                }
                for (int f = 0; f < CubeFaces.Count; f++)
                {
                    var face = CubeFaces[f];
                    var label = CreateTextDrawing(new(face.Name, 13, InkBrush, FontWeights.SemiBold, 2, CultureInfo.CurrentCulture, true));
                    var fill = face.Normal.Z > 0 ? CubeTopBrush : face.Normal.X != 0 ? CubeSideBrush : CubeFrontBrush;
                    for (int variation = 0; variation < 4; variation++)
                    {
                        Center(f * 4 + variation);
                        dc.DrawRectangle((variation & 1) != 0 ? CubeHoverBrush : fill, null, new Rect(-32.5, -32.5, 65, 65));
                        if ((variation & 2) != 0) dc.DrawDrawing(label.Drawing);
                        dc.Pop();
                    }
                }
                for (int i = 0; i < CubeButtons.Length; i++)
                for (int active = 0; active <= 1; active++)
                {
                    Center(IconTile(i, active != 0));
                    var name = CubeButtons[i].Name;
                    DrawCubeControl(dc, name, new Point(), active != 0 ? name : null);
                    dc.Pop();
                }
                Center(WhiteTile);
                dc.DrawRectangle(Brushes.White, null, new Rect(-2, -2, 4, 4));
                dc.Pop();
            }
            var bitmap = new RenderTargetBitmap(Width, Height, 192, 192, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.CopyPixels(Pixels, Width * 4, 0);
            for (int i = 0; i < Pixels.Length; i += 4) (Pixels[i], Pixels[i + 2]) = (Pixels[i + 2], Pixels[i]);
        }
    }

    // This packet belongs to one native render thread. Pan/zoom reuse it. Orbit and
    // resize rebuild it only after the presenter chooses the camera for this draw.
    internal sealed class NativeCubeMesh
    {
        internal float[] Vertices { get; } = new float[((3 * 9 + 7) * 6 + 9 * 18) * 8];
        internal int Count { get; private set; }
        private (Vector3D Right, Vector3D Up, double Width, double Height, int PixelsX, int PixelsY, CubeState State)? _last;
        private static readonly double[] Divisions = [0, .16, .84, 1];

        internal bool Update(ToolpathCamera camera, CubeState state, int pixelWidth = 0, int pixelHeight = 0)
        {
            var key = (camera.Right, camera.Up, camera.Width, camera.Height, pixelWidth, pixelHeight, state);
            if (_last == key) return false;
            _last = key;
            Count = 0;
            var bounds = CubeBoundsFor(camera.Width);
            var direction = Vector3D.CrossProduct(camera.Right, camera.Up);
            float opacity = state.AreaHovered || state.Dragging ? 1 : .45f;
            var pose = new CubePose(OrientationOf(camera), bounds, 1, 1);
            double sx = pixelWidth > 0 ? pixelWidth / camera.Width : 1, sy = pixelHeight > 0 ? pixelHeight / camera.Height : 1;
            double edgeWidth = CubeEdgePen.Thickness;
            var edgeColor = ((SolidColorBrush)CubeEdgePen.Brush).Color;
            Vector3D? highlighted = state.AreaHovered && state.Hover is { } name && !CubeButtons.Any(b => b.Name == name)
                ? ViewDirection(name) : null;
            for (int f = 0; f < CubeFaces.Count; f++)
            {
                var face = CubeFaces[f];
                double facing = Vector3D.DotProduct(face.Normal, direction);
                if (facing <= .00001) continue;
                var (across, up) = CubeLabelAxes(face.Name);
                bool divide = highlighted is { } selected && Vector3D.DotProduct(selected, face.Normal) == 1;
                int cells = divide ? 3 : 1;
                for (int x = 0; x < cells; x++)
                for (int y = 0; y < cells; y++)
                {
                    double u0 = divide ? Divisions[x] : 0, u1 = divide ? Divisions[x + 1] : 1;
                    double v0 = divide ? Divisions[y] : 0, v1 = divide ? Divisions[y + 1] : 1;
                    bool hover = divide && highlighted == face.Normal + across * (x - 1) - up * (y - 1);
                    Point Project(double u, double v)
                    {
                        var vertex = face.Normal + across * (2 * u - 1) + up * (1 - 2 * v);
                        return pose.Project(vertex);
                    }
                    Quad(CubeAtlas.FaceTile(f, facing > .18, hover), Project(u0, v0), Project(u1, v0),
                        Project(u1, v1), Project(u0, v1), u0, v0, u1, v1);
                }
            }
            // WPF strokes these edges after projection, at a constant .8 DIP. A
            // painted texture border disappears when its face approaches edge-on.
            ulong visited = 0;
            foreach (var face in CubeFaces)
            {
                if (Vector3D.DotProduct(face.Normal, direction) <= .00001) continue;
                for (int i = 0; i < 4; i++)
                {
                    var a = face.Vertices[i];
                    var b = face.Vertices[(i + 1) % 4];
                    int ai = CornerId(a), bi = CornerId(b);
                    ulong bit = 1UL << (Math.Min(ai, bi) * 8 + Math.Max(ai, bi));
                    if ((visited & bit) != 0) continue;
                    visited |= bit;
                    Stroke(pose.Project(a), pose.Project(b));
                }
            }
            if (state.AreaHovered)
            {
                bool headOn = Math.Max(Math.Abs(direction.X), Math.Max(Math.Abs(direction.Y), Math.Abs(direction.Z))) > 1 - 1e-8;
                for (int i = 0; i < (headOn ? CubeButtons.Length : 1); i++)
                {
                    var (button, rect) = CubeButtons[i];
                    var icon = new Rect(bounds.X + rect.X + rect.Width / 2 - 32, bounds.Y + rect.Y + rect.Height / 2 - 32, 64, 64);
                    Quad(CubeAtlas.IconTile(i, state.Hover == button), icon.TopLeft, icon.TopRight, icon.BottomRight, icon.BottomLeft, 0, 0, 1, 1);
                }
            }
            return true;

            static int CornerId(Vector3D v) => (v.X > 0 ? 1 : 0) | (v.Y > 0 ? 2 : 0) | (v.Z > 0 ? 4 : 0);

            void Stroke(Point a, Point b)
            {
                Vector delta = b - a;
                double dx = delta.X * sx, dy = delta.Y * sy, length = Math.Sqrt(dx * dx + dy * dy);
                if (length < .001) return;
                // Integrating a constant-width stroke over a physical pixel gives
                // a trapezoid, including subpixel-wide strokes under a Viewbox.
                double thickness = edgeWidth * delta.Length * sx * sy / length;
                double outer = (1 + thickness) / 2, inner = Math.Abs(1 - thickness) / 2;
                float coverage = (float)Math.Min(1, thickness) * opacity;
                var normal = new Vector(-dy / (length * sx), dx / (length * sy));
                Band(-outer, -inner, 0, coverage);
                Band(-inner, inner, coverage, coverage);
                Band(inner, outer, coverage, 0);

                void Band(double lo, double hi, float lowAlpha, float highAlpha)
                {
                    var al = a + normal * lo; var bl = b + normal * lo;
                    var ah = a + normal * hi; var bh = b + normal * hi;
                    EdgeVertex(al, lowAlpha); EdgeVertex(bl, lowAlpha); EdgeVertex(bh, highAlpha);
                    EdgeVertex(al, lowAlpha); EdgeVertex(bh, highAlpha); EdgeVertex(ah, highAlpha);
                }
                void EdgeVertex(Point p, float alpha)
                {
                    Vertex(p, CubeAtlas.WhiteTile, .5, .5, edgeColor.R / 255f * alpha, edgeColor.G / 255f * alpha, edgeColor.B / 255f * alpha, alpha);
                }
            }
            void Quad(int tile, Point a, Point b, Point c, Point d, double u0, double v0, double u1, double v1)
            {
                FaceVertex(a, u0, v0); FaceVertex(b, u1, v0); FaceVertex(c, u1, v1);
                FaceVertex(a, u0, v0); FaceVertex(c, u1, v1); FaceVertex(d, u0, v1);
                void FaceVertex(Point p, double u, double v) => Vertex(p, tile, u, v, opacity, opacity, opacity, opacity);
            }
            void Vertex(Point p, int tile, double u, double v, float red, float green, float blue, float alpha)
            {
                int n = Count++ * 8;
                Vertices[n] = (float)(2 * p.X / camera.Width - 1);
                Vertices[n + 1] = (float)(1 - 2 * p.Y / camera.Height);
                Vertices[n + 2] = (float)((tile % CubeAtlas.TilesAcross * CubeAtlas.TilePixels + CubeAtlas.Gutter + CubeAtlas.ContentPixels * u) / CubeAtlas.Width);
                Vertices[n + 3] = (float)((tile / CubeAtlas.TilesAcross * CubeAtlas.TilePixels + CubeAtlas.Gutter + CubeAtlas.ContentPixels * v) / CubeAtlas.Height);
                Vertices[n + 4] = red; Vertices[n + 5] = green; Vertices[n + 6] = blue; Vertices[n + 7] = alpha;
            }
        }
    }
}
