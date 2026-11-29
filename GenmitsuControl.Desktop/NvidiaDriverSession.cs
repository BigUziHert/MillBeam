using System.IO;
using System.Runtime.InteropServices;

namespace GenmitsuControl.Desktop;

// NVIDIA NVAPI's public DRS v1 structures and nvapi_interface.h function IDs.
// All nvapi64.dll lookup is restricted to Windows' system directory.
internal sealed class NvidiaDriverSession : NvidiaRefreshProfile.ISession, IDisposable
{
    private const uint OverrideId = 0x10A879CF;
    private const int ProfileNotFound = -163, AppNotFound = -166, SettingNotFound = -160;
    private readonly string _executable, _appName, _profileName;
    private readonly nint _library;
    private QueryInterface _query = null!;
    private nint _session, _profile;
    private bool _initialized;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint QueryInterface(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Simple();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Open(out nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Session(nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ProfileAction(nint session, nint profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetGlobal(nint session, out nint profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private delegate int FindApp(nint s, string path, out nint profile, ref DriverApp app);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private delegate int FindProfile(nint s, string name, out nint profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetProfile(nint s, nint profile, ref DriverProfile info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Create(nint s, ref DriverProfile info, out nint profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AddApp(nint s, nint profile, ref DriverApp app);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetValue(nint s, nint profile, uint id, ref DriverSetting value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetValue(nint s, nint profile, ref DriverSetting value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RemoveValue(nint s, nint profile, uint id);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DriverProfile
    {
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string Name;
        public uint Gpus, Predefined, Applications, Settings;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DriverApp
    {
        public uint Version, Predefined;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string Friendly;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string Launcher;
    }
    // NVDRS_SETTING_V1 has two 4100-byte unions. We use only the current DWORD.
    [StructLayout(LayoutKind.Explicit, Size = 12320)]
    private struct DriverSetting
    {
        [FieldOffset(0)] public uint Version;
        [FieldOffset(4100)] public uint Id;
        [FieldOffset(4104)] public uint Type;
        [FieldOffset(4108)] public uint Location;
        [FieldOffset(4112)] public uint Predefined;
        [FieldOffset(8220)] public uint Current;
    }
    private static uint Version<T>() where T : struct => 0x10000u | (uint)Marshal.SizeOf<T>();

    internal NvidiaDriverSession(string executable, string profileName = NvidiaRefreshProfile.ProfileName)
    {
        _executable = Path.GetFullPath(executable);
        _appName = Path.GetFileName(executable);
        _profileName = profileName;
        _library = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "nvapi64.dll"));
        try
        {
            _query = Marshal.GetDelegateForFunctionPointer<QueryInterface>(NativeLibrary.GetExport(_library, "nvapi_QueryInterface"));
            Check(Get<Simple>(0x0150e828)());
            _initialized = true;
            Check(Get<Open>(0x0694d52e)(out _session));
            Check(Get<Session>(0x375dbd6b)(_session));
        }
        catch { Dispose(); throw; }
    }

    private T Get<T>(uint id) where T : Delegate
    {
        var address = _query(id);
        if (address == 0) throw new EntryPointNotFoundException($"NVAPI function 0x{id:X8} is unavailable.");
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }
    private static void Check(int status)
    {
        if (status != 0) throw new InvalidOperationException($"The NVIDIA driver returned status {status}.");
    }
    private DriverSetting ReadValue(nint profile, out int status)
    {
        var setting = new DriverSetting { Version = Version<DriverSetting>() };
        status = Get<GetValue>(0x73bf8338)(_session, profile, OverrideId, ref setting);
        if (status != SettingNotFound) Check(status);
        return setting;
    }

    public NvidiaRefreshProfile.Snapshot Inspect()
    {
        Check(Get<GetGlobal>(0x617bff9f)(_session, out var global));
        var inherited = ReadValue(global, out int globalStatus);
        if (globalStatus == SettingNotFound || inherited.Type != 0) return new(false, false, false, false, false, 0, 0);
        var app = new DriverApp { Version = Version<DriverApp>() };
        var find = Get<FindApp>(0xeee566b2);
        int status = find(_session, _executable, out _profile, ref app);
        if (status == AppNotFound)
        {
            app = new DriverApp { Version = Version<DriverApp>() };
            status = find(_session, _appName, out _profile, ref app);
        }
        if (status == AppNotFound)
        {
            status = Get<FindProfile>(0x7e4a9a0b)(_session, _profileName, out _);
            if (status != ProfileNotFound) Check(status);
            return new(true, false, status == 0, false, false, inherited.Current, 0);
        }
        Check(status);
        var info = new DriverProfile { Version = Version<DriverProfile>() };
        Check(Get<GetProfile>(0x61cd6fd6)(_session, _profile, ref info));
        var value = ReadValue(_profile, out int settingStatus);
        bool dedicated = _profile != global && info.Name == _profileName && info.Applications == 1 && info.Predefined == 0 &&
            app.Predefined == 0 && string.Equals(app.Name, _appName, StringComparison.OrdinalIgnoreCase) &&
            app.Friendly == NvidiaRefreshProfile.FriendlyName && string.IsNullOrEmpty(app.Launcher);
        bool explicitValue = settingStatus == 0 && value.Location == 0;
        if (explicitValue && (value.Type != 0 || value.Predefined != 0)) dedicated = false;
        return new(true, true, true, dedicated, explicitValue, settingStatus == 0 ? value.Current : inherited.Current, info.Settings);
    }

    public void CreateProfile()
    {
        var info = new DriverProfile { Version = Version<DriverProfile>(), Name = _profileName };
        Check(Get<Create>(0xcc176068)(_session, ref info, out _profile));
        var app = new DriverApp { Version = Version<DriverApp>(), Name = _appName, Friendly = NvidiaRefreshProfile.FriendlyName };
        Check(Get<AddApp>(0x4347a9de)(_session, _profile, ref app));
    }
    public void SetFixed()
    {
        var value = new DriverSetting { Version = Version<DriverSetting>(), Id = OverrideId, Current = 4 };
        Check(Get<SetValue>(0x577dd202)(_session, _profile, ref value));
    }
    public void RemoveFixed() => Check(Get<RemoveValue>(0xe4a26362)(_session, _profile, OverrideId));
    public void RemoveProfile() => Check(Get<ProfileAction>(0x17093206)(_session, _profile));
    public void Save() => Check(Get<Session>(0xfcbc7e14)(_session));
    public void Dispose()
    {
        try
        {
            if (_session != 0) Get<Session>(0xdad9cff8)(_session);
            if (_initialized) Get<Simple>(0xd22bdd7e)();
        }
        finally { NativeLibrary.Free(_library); }
    }
}
