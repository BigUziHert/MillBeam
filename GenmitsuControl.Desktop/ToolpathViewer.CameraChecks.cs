using System.Windows.Media.Media3D;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    /// <summary>Deterministic camera checks for the standalone performance/UI harness.</summary>
    internal IReadOnlyList<string> ValidateCameraOrbit()
    {
        var checks = new List<string>();
        double savedHeading = _orbitHeading, savedPitch = _orbitPitch, savedRoll = _orbitRoll;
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
            return checks;
        }
        finally
        {
            _orbitHeading = savedHeading;
            _orbitPitch = savedPitch;
            _orbitRoll = savedRoll;
            ApplyOrbitOrientation();
        }
    }
}
