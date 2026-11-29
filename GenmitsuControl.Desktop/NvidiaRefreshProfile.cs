using System.IO;

namespace GenmitsuControl.Desktop;

internal enum NvidiaRefreshMode { Unavailable, DriverDefault, Fixed, InheritedFixed, External }

internal static class NvidiaRefreshProfile
{
    internal const string ProfileName = "MillBeam – fixed refresh";
    internal const string ApplicationName = "MillBeam.exe";
    internal const string FriendlyName = "MillBeam fixed refresh (managed by MillBeam)";

    internal sealed record Snapshot(bool Supported, bool Associated, bool NameInUse, bool Dedicated,
        bool Explicit, uint Value, uint SettingCount);

    internal interface ISession
    {
        Snapshot Inspect();
        void CreateProfile();
        void SetFixed();
        void RemoveFixed();
        void RemoveProfile();
        void Save();
    }

    internal static NvidiaRefreshMode Classify(Snapshot s)
    {
        if (!s.Supported) return NvidiaRefreshMode.Unavailable;
        if (s.Associated && !s.Dedicated || !s.Associated && s.NameInUse) return NvidiaRefreshMode.External;
        if (s.Explicit) return s.Value == 4 && s.Dedicated ? NvidiaRefreshMode.Fixed : NvidiaRefreshMode.External;
        return s.Value == 4 ? NvidiaRefreshMode.InheritedFixed : NvidiaRefreshMode.DriverDefault;
    }

    // Read again inside the same DRS transaction as the edit. The user's profile
    // may have changed in the NVIDIA control panel while our Settings was open.
    internal static void Apply(ISession session, bool enable)
    {
        var snapshot = session.Inspect();
        var mode = Classify(snapshot);
        if ((enable && mode is (NvidiaRefreshMode.Fixed or NvidiaRefreshMode.InheritedFixed)) ||
            (!enable && mode is (NvidiaRefreshMode.DriverDefault or NvidiaRefreshMode.InheritedFixed))) return;
        if (enable && mode == NvidiaRefreshMode.DriverDefault)
        {
            if (!snapshot.Associated) session.CreateProfile();
            session.SetFixed();
        }
        else if (!enable && mode == NvidiaRefreshMode.Fixed)
        {
            // Other settings a user added to the dedicated profile must survive restore.
            if (snapshot.SettingCount == 1) session.RemoveProfile();
            else session.RemoveFixed();
        }
        else throw new InvalidOperationException("The NVIDIA profile changed or is managed outside MillBeam. Open NVIDIA Control Panel to review it.");
        session.Save();
    }

    private static string? CurrentExecutable => Environment.ProcessPath is { } path &&
        string.Equals(Path.GetFileName(path), ApplicationName, StringComparison.OrdinalIgnoreCase) ? path : null;

    internal static NvidiaRefreshMode Read()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || CurrentExecutable is not { } exe)
            return NvidiaRefreshMode.Unavailable;
        try { using var session = new NvidiaDriverSession(exe); return Classify(session.Inspect()); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        { return NvidiaRefreshMode.Unavailable; }
    }

    internal static NvidiaRefreshMode SetFixed(bool enable)
    {
        var exe = CurrentExecutable ?? throw new InvalidOperationException("Start MillBeam.exe to change its NVIDIA profile.");
        using (var session = new NvidiaDriverSession(exe)) Apply(session, enable);
        using var verified = new NvidiaDriverSession(exe);
        var mode = Classify(verified.Inspect());
        if (enable ? mode is not (NvidiaRefreshMode.Fixed or NvidiaRefreshMode.InheritedFixed) :
            mode is not (NvidiaRefreshMode.DriverDefault or NvidiaRefreshMode.InheritedFixed))
            throw new InvalidOperationException("The NVIDIA driver did not confirm the requested setting.");
        return mode;
    }
}
