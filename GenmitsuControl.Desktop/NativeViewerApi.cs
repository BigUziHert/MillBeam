using System.Runtime.InteropServices;

namespace GenmitsuControl.Desktop;

/// <summary>The same exported calls drive each optional x64 viewport library.</summary>
internal sealed class NativeViewerApi : IDisposable
{
    private readonly nint _library;
    private readonly string _driver;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int CreateDevice(nint hwnd, out nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int UploadSegments(nint context, [In] double[] segments, int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int UploadLevel(nint context, [In] double[] endpoints, int count, double tolerance);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ResizeViewport(nint context, int width, int height);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint GetLatency(nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int DrawView(nint context, [In] double[] camera, int reserved);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int UploadCubeAtlas(nint context, [In] byte[] pixels, int width, int height);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int UploadCube(nint context, [In] float[] vertices, int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ReadContext(nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate double ReadRefreshRate(nint window);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint GetLastError();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void DestroyDevice(nint context);

    internal readonly CreateDevice Create;
    internal readonly UploadSegments Upload;
    internal readonly UploadLevel AddCutLevel;
    internal readonly ResizeViewport Resize;
    internal readonly GetLatency FrameLatency;
    internal readonly DrawView Draw;
    internal readonly UploadCubeAtlas? SetCubeAtlas;
    internal readonly UploadCube? SetCube;
    internal readonly ReadContext Present, SelectedCuts;
    internal readonly ReadRefreshRate RefreshRate;
    private readonly GetLastError _lastError;
    internal readonly DestroyDevice Destroy;

    internal NativeViewerApi(string driver)
    {
        string name = driver switch
        {
            "OpenGL" => "MillBeam.ViewerOpenGL.dll",
            "D3D12" => "MillBeam.ViewerD3D12.dll",
            "D3D11" => "MillBeam.ViewerD3D11.dll",
            _ => throw new ArgumentOutOfRangeException(nameof(driver))
        };
        _driver = driver;
        _library = NativeLibrary.Load(name, typeof(NativeViewerApi).Assembly,
            DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32);
        try
        {
            Create = Bind<CreateDevice>("Create");
            Upload = Bind<UploadSegments>("Upload");
            AddCutLevel = Bind<UploadLevel>("AddCutLevel");
            Resize = Bind<ResizeViewport>("Resize");
            FrameLatency = Bind<GetLatency>("FrameLatency");
            Draw = Bind<DrawView>("Draw");
            if (NativeLibrary.TryGetExport(_library, "Mb11_SetCubeAtlas", out var atlas) &&
                NativeLibrary.TryGetExport(_library, "Mb11_SetCube", out var cube))
            {
                SetCubeAtlas = Marshal.GetDelegateForFunctionPointer<UploadCubeAtlas>(atlas);
                SetCube = Marshal.GetDelegateForFunctionPointer<UploadCube>(cube);
            }
            Present = Bind<ReadContext>("Present");
            RefreshRate = NativeLibrary.TryGetExport(_library, "Mb11_RefreshRate", out var rate)
                ? Marshal.GetDelegateForFunctionPointer<ReadRefreshRate>(rate) : _ => 60;
            SelectedCuts = Bind<ReadContext>("SelectedCuts");
            _lastError = Bind<GetLastError>("LastError");
            Destroy = Bind<DestroyDevice>("Destroy");
        }
        catch { NativeLibrary.Free(_library); throw; }
    }

    private T Bind<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, "Mb11_" + name));

    internal void Check(int result)
    {
        if (result < 0)
            throw new COMException(Marshal.PtrToStringUTF8(_lastError()) ?? $"{_driver} failed (0x{result:X8}).", result);
    }

    public void Dispose() => NativeLibrary.Free(_library);
}
