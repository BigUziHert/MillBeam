using System.Windows;
using System.Windows.Media.Media3D;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    /// <summary>Deterministic camera checks for the standalone performance/UI harness.</summary>
    internal IReadOnlyList<string> ValidateCameraOrbit()
    {
        var checks = new List<string>();
        double savedHeading = _orbitHeading, savedPitch = _orbitPitch, savedRoll = _orbitRoll;
        var savedCenter = _center;
        var savedPan = _pan;
        double savedZoom = _zoom, savedScale = _scale, savedFitScale = _fitScale;
        bool savedFitNeeded = _fitNeeded, savedInteractive = _interactiveRender;
        bool savedDetailTimerEnabled = _detailTimer.IsEnabled;
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Camera check failed: " + description);
            checks.Add(description);
        }
        bool IsUprightBasis()
        {
            var vectors = new[] { _cameraDirection, _cameraRight, _cameraUp };
            return vectors.All(v => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z)
                    && Math.Abs(v.Length - 1) < 1e-10)
                && Math.Abs(Vector3D.DotProduct(_cameraDirection, _cameraRight)) < 1e-10
                && Math.Abs(Vector3D.DotProduct(_cameraDirection, _cameraUp)) < 1e-10
                && Math.Abs(Vector3D.DotProduct(_cameraRight, _cameraUp)) < 1e-10
                && (_cameraUp.Z >= -1e-10 || Math.Abs(_orbitRoll) > 1e-10);
        }
        void ArrangeInspection(double zoom = 20)
        {
            SetCameraDirection(new Vector3D(1, -1, 1));
            _center = new AxisPosition(12, -7, 4);
            _pan = default;
            _zoom = zoom;
            _fitScale = 2;
            _fitNeeded = false;
            UpdateScale();
        }
        AxisPosition OffsetFromCenter(double right, double up)
        {
            var offset = _cameraRight * right + _cameraUp * up;
            return new AxisPosition(_center.X + offset.X, _center.Y + offset.Y, _center.Z + offset.Z);
        }
        AxisPosition PanDetailToCenter()
        {
            var focus = OffsetFromCenter(35, -22);
            PanInteractive(-35 * _scale, -22 * _scale);
            return focus;
        }
        bool IsCentered(AxisPosition point)
        {
            UpdateScale();
            return (CurrentCamera().Project(point) - new Point(ActualWidth / 2, ActualHeight / 2)).Length < 1e-8;
        }
        try
        {
            SetCameraDirection(new Vector3D(1, -1, 1));
            var initialDirection = _cameraDirection;
            var initialUp = _cameraUp;
            OrbitCamera(0.43, -0.17);
            OrbitCamera(-0.43, 0.17);
            Check((_cameraDirection - initialDirection).Length < 1e-10 && (_cameraUp - initialUp).Length < 1e-10,
                "mixed drag and its reverse restore the original orientation without roll");

            const double yaw = 0.4;
            var beforeYaw = _cameraDirection;
            OrbitCamera(yaw, 0);
            var expectedYaw = new Vector3D(beforeYaw.X * Math.Cos(yaw) + beforeYaw.Y * Math.Sin(yaw),
                -beforeYaw.X * Math.Sin(yaw) + beforeYaw.Y * Math.Cos(yaw), beforeYaw.Z);
            Check((_cameraDirection - expectedYaw).Length < 1e-10,
                "horizontal orbit is a rotation about world Z with unchanged elevation");

            bool alwaysUpright = true;
            for (int i = 0; i < 2500; i++)
            {
                OrbitCamera(Math.Sin(i * 0.17) * 0.021, Math.Cos(i * 0.23) * 0.012);
                alwaysUpright &= IsUprightBasis() && Math.Abs(_orbitRoll) < 1e-10;
            }
            Check(alwaysUpright, "repeated mixed dragging stays finite, orthonormal and upright");

            foreach (int pole in new[] { -1, 1 })
            {
                SetCameraDirection(new Vector3D(1, -1, 1));
                double heading = _orbitHeading;
                OrbitCamera(0, pole * 10_000);
                var atPole = _cameraDirection;
                var upAtPole = _cameraUp;
                OrbitCamera(0, pole * 10_000);
                Check(Math.Abs(_orbitPitch - pole * Math.PI / 2) < 1e-12 && _orbitHeading == heading
                    && (_cameraDirection - atPole).Length < 1e-10 && (_cameraUp - upAtPole).Length < 1e-10,
                    (pole > 0 ? "top" : "bottom") + " pole clamps oversized pitch without changing heading or flipping");
                OrbitCamera(0, -pole * 0.08);
                Check(Math.Abs(_orbitPitch - pole * (Math.PI / 2 - 0.08)) < 1e-10
                    && _orbitHeading == heading && _cameraUp.Z > 0 && IsUprightBasis(),
                    (pole > 0 ? "top" : "bottom") + " pole releases smoothly when pitch is reversed");

                SetCameraDirection(new Vector3D(0, 0, pole));
                OrbitCamera(0.7, 0);
                double poleHeading = _orbitHeading;
                OrbitCamera(0, -pole * 0.12);
                Check(Math.Abs(poleHeading + 0.7) < 1e-10 && _orbitHeading == poleHeading && IsUprightBasis(),
                    (pole > 0 ? "top" : "bottom") + " snapped view retains its heading when dragging away from the pole");
            }

            SetCameraDirection(new Vector3D(0, -1, 0));
            var beforeRoll = _cameraDirection;
            RollCamera(Math.PI / 2);
            OrbitCamera(0.1, 0.2);
            Check(Math.Abs(_orbitRoll - Math.PI / 2) < 1e-10 && IsUprightBasis(),
                "intentional quarter-turn roll is preserved by constrained orbit");
            SetCameraDirection(beforeRoll);
            Check(_orbitRoll == 0 && (_cameraUp - new Vector3D(0, 0, 1)).Length < 1e-10,
                "selecting an upright cube view clears the intentional roll");

            foreach (var direction in new[] { new Vector3D(0, 0, 1), new Vector3D(0, 0, -1) })
            {
                SetCameraDirection(direction);
                SelectAdjacentView(_cameraRight, -Math.PI / 2);
                Check(Math.Abs(Vector3D.DotProduct(direction, _cameraDirection)) < 1e-10 && IsUprightBasis(),
                    (direction.Z > 0 ? "top" : "bottom") + " cube arrow selects a perpendicular upright face");
            }

            ArrangeInspection(17);
            RollCamera(Math.PI / 2);
            PanInteractive(183, -97);
            var beforeRecenter = CurrentCamera();
            var points = new[]
            {
                new AxisPosition(12, -7, 4), new AxisPosition(-120, 64, 8),
                new AxisPosition(200, -100, 45), new AxisPosition(0, 0, -32)
            };
            RecenterOnViewport();
            var afterRecenter = CurrentCamera();
            Check(_pan.Length < 1e-10 && points.All(point =>
                    (beforeRecenter.Project(point) - afterRecenter.Project(point)).Length < 1e-8),
                "rebasing a rolled, panned close view preserves every projected point without a jump");

            ArrangeInspection();
            var inspectedPoint = PanDetailToCenter();
            Check(IsCentered(inspectedPoint), "off-center detail can be panned to the viewport center");
            ZoomInteractive(1.15);
            Check(Math.Abs(_zoom - 23) < 1e-10 && IsCentered(inspectedPoint),
                "zoom keeps the panned inspection detail at the viewport center");
            OrbitCamera(0.37, -0.18);
            Check(IsCentered(inspectedPoint), "orbit after close zoom keeps the inspection focus centered");

            ArrangeInspection(25);
            inspectedPoint = PanDetailToCenter();
            OrbitCamera(0.37, -0.18);
            Check(IsCentered(inspectedPoint), "orbit directly after panning at maximum zoom uses the visible focus");
            OrbitCamera(-0.37, 0.18);
            Check(IsCentered(inspectedPoint) && IsUprightBasis(),
                "reversing a maximum-zoom orbit preserves the inspection focus and upright basis");

            ArrangeInspection(25);
            inspectedPoint = PanDetailToCenter();
            RollCamera(Math.PI / 2);
            Check(IsCentered(inspectedPoint), "intentional roll keeps a freshly panned detail centered");

            ArrangeInspection(25);
            inspectedPoint = PanDetailToCenter();
            SelectAdjacentView(_cameraRight, -Math.PI / 2);
            Check(IsCentered(inspectedPoint), "adjacent-view rotation keeps a freshly panned detail centered");

            ArrangeInspection(10);
            PanInteractive(600, -240);
            ZoomInteractive(1.15);
            // No render or UpdateScale occurs between these input events. The
            // second pan is measured at the desired 23 px/unit, not the old 20.
            PanInteractive(230, -115);
            inspectedPoint = OffsetFromCenter(-10, -5);
            ZoomInteractive(1.15);
            Check(Math.Abs(_zoom - 13.225) < 1e-10 && IsCentered(inspectedPoint),
                "consecutive zoom and pan events use the current scale before rendering");

            var expectedFitCenter = _program is { HasMotion: true } program
                ? new AxisPosition((program.Min.X + program.Max.X) / 2,
                    (program.Min.Y + program.Max.Y) / 2, (program.Min.Z + program.Max.Z) / 2)
                : new AxisPosition(0, 0, 0);
            PanInteractive(160, -80);
            Fit();
            Check(_center == expectedFitCenter && _pan.Length < 1e-10 && _zoom == 1 && _fitNeeded,
                "Fit restores the whole-job center, clears pan and zoom, and requests a fresh fit scale");
            return checks;
        }
        finally
        {
            _orbitHeading = savedHeading;
            _orbitPitch = savedPitch;
            _orbitRoll = savedRoll;
            _center = savedCenter;
            _pan = savedPan;
            _zoom = savedZoom;
            _scale = savedScale;
            _fitScale = savedFitScale;
            _fitNeeded = savedFitNeeded;
            _interactiveRender = savedInteractive;
            _detailTimer.Stop();
            if (savedDetailTimerEnabled) _detailTimer.Start();
            ApplyOrbitOrientation();
        }
    }
}
