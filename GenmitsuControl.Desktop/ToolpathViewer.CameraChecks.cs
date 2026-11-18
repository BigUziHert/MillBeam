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
        var savedOrientation = _orbitOrientation;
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
        bool IsValidBasis()
        {
            var vectors = new[] { _cameraDirection, _cameraRight, _cameraUp };
            return vectors.All(v => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z)
                    && Math.Abs(v.Length - 1) < 1e-10)
                && Math.Abs(Vector3D.DotProduct(_cameraDirection, _cameraRight)) < 1e-10
                && Math.Abs(Vector3D.DotProduct(_cameraDirection, _cameraUp)) < 1e-10
                && Math.Abs(Vector3D.DotProduct(_cameraRight, _cameraUp)) < 1e-10
                && (Vector3D.CrossProduct(_cameraRight, _cameraUp) - _cameraDirection).Length < 1e-10;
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
            var beforeYawRight = _cameraRight;
            OrbitCamera(yaw, 0);
            var expectedYaw = beforeYaw * Math.Cos(yaw) - beforeYawRight * Math.Sin(yaw);
            Check((_cameraDirection - expectedYaw).Length < 1e-10,
                "horizontal orbit follows the displayed up axis");

            bool alwaysValid = true;
            for (int i = 0; i < 2500; i++)
            {
                OrbitCamera(Math.Sin(i * 0.17) * 0.021, Math.Cos(i * 0.23) * 0.012);
                alwaysValid &= IsValidBasis();
            }
            Check(alwaysValid, "repeated mixed dragging stays finite, orthonormal and right-handed");

            foreach (int pole in new[] { -1, 1 })
            {
                SetCameraDirection(new Vector3D(0, -1, 0));
                const double step = 0.04;
                OrbitCamera(0, pole * (Math.PI / 2 - step));
                var beforePole = _cameraDirection;
                var beforePoleUp = _cameraUp;
                var beforePoleRight = _cameraRight;
                OrbitCamera(0, pole * step);
                var atPole = _cameraDirection;
                var upAtPole = _cameraUp;
                OrbitCamera(0, pole * step);
                double expectedStepDegrees = step * 180 / Math.PI;
                Check(Math.Abs(atPole.Z - pole) < 1e-12 && _cameraDirection.Y > 0 && _cameraUp.Z < 0
                    && Math.Abs(Vector3D.AngleBetween(beforePole, atPole) - expectedStepDegrees) < 1e-9
                    && Math.Abs(Vector3D.AngleBetween(atPole, _cameraDirection) - expectedStepDegrees) < 1e-9
                    && Math.Abs(Vector3D.AngleBetween(beforePoleUp, upAtPole) - expectedStepDegrees) < 1e-9
                    && Math.Abs(Vector3D.AngleBetween(upAtPole, _cameraUp) - expectedStepDegrees) < 1e-9
                    && (_cameraRight - beforePoleRight).Length < 1e-10
                    && IsValidBasis(),
                    (pole > 0 ? "top" : "bottom") + " pole crosses smoothly toward the back with no clamp or orientation snap");
                OrbitCamera(0, -pole * 2 * step);
                Check((_cameraDirection - beforePole).Length < 1e-10
                    && (_cameraUp - beforePoleUp).Length < 1e-10 && IsValidBasis(),
                    (pole > 0 ? "top" : "bottom") + " pole crossing reverses to the original orientation");

                SetCameraDirection(new Vector3D(0, 0, pole));
                var snappedDirection = _cameraDirection;
                OrbitCamera(0.7, 0);
                var sidewaysDirection = _cameraDirection;
                var sidewaysUp = _cameraUp;
                OrbitCamera(0, pole * 0.12);
                var expectedDirection = sidewaysDirection * Math.Cos(0.12) + sidewaysUp * Math.Sin(pole * 0.12);
                Check(Math.Abs(Vector3D.AngleBetween(snappedDirection, sidewaysDirection) - 0.7 * 180 / Math.PI) < 1e-9
                    && sidewaysDirection.X < 0 && (_cameraDirection - expectedDirection).Length < 1e-10
                    && IsValidBasis(),
                    (pole > 0 ? "top" : "bottom") + " snapped view tilts sideways at full input speed and continues vertically without a snap");
            }

            SetCameraDirection(new Vector3D(0, -1, 0));
            var beforeRoll = _cameraDirection;
            var beforeRollUp = _cameraUp;
            RollCamera(Math.PI / 2);
            Check((_cameraRight - beforeRollUp).Length < 1e-10 && (_cameraDirection - beforeRoll).Length < 1e-10,
                "intentional quarter-turn roll rotates the displayed right axis into its previous up axis");
            var rolledDirection = _cameraDirection;
            var rolledUp = _cameraUp;
            OrbitCamera(0, Math.PI / 2 + 0.2);
            Check((_cameraDirection - (rolledDirection * Math.Cos(Math.PI / 2 + .2)
                    + rolledUp * Math.Sin(Math.PI / 2 + .2))).Length < 1e-10 && IsValidBasis(),
                "orbit uses the intentionally rolled screen axes without a pole snap");
            SetCameraDirection(beforeRoll);
            Check((_cameraUp - new Vector3D(0, 0, 1)).Length < 1e-10,
                "selecting an upright cube view clears the intentional roll");

            foreach (var direction in new[] { new Vector3D(0, 0, 1), new Vector3D(0, 0, -1) })
            {
                SetCameraDirection(direction);
                SelectAdjacentView(_cameraRight, -Math.PI / 2);
                Check(Math.Abs(Vector3D.DotProduct(direction, _cameraDirection)) < 1e-10 && IsValidBasis()
                    && _cameraUp.Z >= -1e-10,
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
            Check(IsCentered(inspectedPoint) && IsValidBasis(),
                "reversing a maximum-zoom orbit preserves the inspection focus and camera basis");

            foreach (int direction in new[] { -1, 1 })
            {
                ArrangeInspection(25);
                inspectedPoint = PanDetailToCenter();
                RecenterOnViewport();
                var turnCenter = _center;
                var turnDirection = _cameraDirection;
                var turnRight = _cameraRight;
                var turnUp = _cameraUp;
                bool smoothAndCentered = true;
                for (int i = 0; i < 720; i++)
                {
                    var previousDirection = _cameraDirection;
                    var previousUp = _cameraUp;
                    OrbitCamera(0, direction * Math.PI / 180);
                    smoothAndCentered &= IsCentered(inspectedPoint) && _center == turnCenter && IsValidBasis()
                        && Math.Abs(Vector3D.AngleBetween(previousDirection, _cameraDirection) - 1) < 1e-8
                        && Math.Abs(Vector3D.AngleBetween(previousUp, _cameraUp) - 1) < 1e-8;
                }
                Check(smoothAndCentered && (_cameraDirection - turnDirection).Length < 1e-10
                    && (_cameraRight - turnRight).Length < 1e-10 && (_cameraUp - turnUp).Length < 1e-10,
                    (direction > 0 ? "forward" : "backward")
                    + " two complete 360-degree turns stay smooth and centered at maximum zoom and restore the camera");
            }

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

            foreach (bool inverted in new[] { false, true })
            {
                ArrangeInspection(8);
                if (inverted)
                {
                    OrbitCamera(0.3, Math.PI);
                    RollCamera(Math.PI / 2);
                }
                PanInteractive(37, -29);
                var cursorDetail = OffsetFromCenter(3, -2);
                var cursor = CurrentCamera().Project(cursorDetail);
                ZoomInteractive(1.75, cursor);
                bool anchoredIn = (CurrentCamera().Project(cursorDetail) - cursor).Length < 1e-8
                    && Math.Abs(_zoom - 14) < 1e-10;
                ZoomInteractive(1 / 1.75, cursor);
                Check(anchoredIn && (CurrentCamera().Project(cursorDetail) - cursor).Length < 1e-8
                    && Math.Abs(_zoom - 8) < 1e-10 && IsValidBasis(),
                    (inverted ? "rolled upside-down" : "oblique panned")
                    + " cursor zoom keeps an off-center world detail under the mouse in both directions");
            }

            ArrangeInspection(10);
            var firstDetail = OffsetFromCenter(-4, 3);
            var firstCursor = CurrentCamera().Project(firstDetail);
            // Wheel events may arrive faster than the renderer. Do not update
            // scale or render between them: each event must use the desired view.
            for (int i = 0; i < 35; i++) ZoomInteractive(1.01, firstCursor);
            bool burstAnchored = (CurrentCamera().Project(firstDetail) - firstCursor).Length < 1e-8
                && _zoom > 14;
            for (int i = 0; i < 35; i++) ZoomInteractive(1 / 1.01, firstCursor);
            Check(burstAnchored && (CurrentCamera().Project(firstDetail) - firstCursor).Length < 1e-8
                && Math.Abs(_zoom - 10) < 1e-10,
                "rapid cursor zoom events keep the same detail fixed without waiting for a render");

            ZoomInteractive(1.15, firstCursor);
            var secondDetail = OffsetFromCenter(5, -4);
            var secondCursor = CurrentCamera().Project(secondDetail);
            ZoomInteractive(1.15, secondCursor);
            Check((CurrentCamera().Project(secondDetail) - secondCursor).Length < 1e-8
                && (CurrentCamera().Project(firstDetail) - firstCursor).Length > 1,
                "moving the mouse between wheel events immediately changes the anchored detail");

            var zoomedViewportCenter = _center;
            OrbitCamera(0.37, -0.18);
            Check(IsCentered(zoomedViewportCenter) && _center == zoomedViewportCenter && _pan.Length < 1e-10,
                "orbit after cursor zoom rotates about the new viewport center without a pan jump");

            foreach (var bound in new[] { .000005, 10000d })
            {
                ArrangeInspection(bound);
                var limited = CurrentCamera();
                ZoomInteractive(bound < 1 ? .99 : 1.01, new Point(15, 23));
                Check(limited == CurrentCamera(), "an overshooting wheel event preserves the camera and anchor");
            }

            // Reference measurements from Fusion's live orthographic camera, including
            // a coalesced three-notch event (which differs from three separate events).
            foreach (var wheel in new (int Delta, double Extent)[] { (120, 1.1), (-120, .9), (360, 1.3), (60, 1.05), (2400, 3), (-1080, .1) })
            {
                ArrangeInspection(4);
                var detail = OffsetFromCenter(4, -3);
                var cursor = CurrentCamera().Project(detail);
                double beforeScale = _scale;
                ZoomWheel(wheel.Delta, cursor);
                Check(Math.Abs(beforeScale / _scale - wheel.Extent) < 1e-12
                    && (CurrentCamera().Project(detail) - cursor).Length < 1e-8,
                    $"Fusion wheel delta {wheel.Delta} preserves its {(wheel.Delta == 60 ? "interpolated" : "measured")} extent ratio and cursor anchor");
            }
            var beforeInvalidWheel = CurrentCamera();
            ZoomWheel(-1200, new Point(30, 40));
            ZoomWheel(int.MinValue, new Point(30, 40));
            Check(CurrentCamera() == beforeInvalidWheel,
                "wheel events that would invert the camera extent are ignored without moving the anchor");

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
            _orbitOrientation = savedOrientation;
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
