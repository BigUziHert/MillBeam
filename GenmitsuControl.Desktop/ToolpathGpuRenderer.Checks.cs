using System.Runtime.InteropServices;

namespace GenmitsuControl.Desktop;

internal sealed partial class ToolpathGpuRenderer
{
    internal static async Task<bool> RejectsWrongThreadCreationForChecksAsync(IntPtr window)
    {
        var attempt = await Task.Run(() =>
        {
            int result = MillBeamGpu_Create(window, out var pointer);
            return (result, pointer);
        });
        // Also clean up if an older native library without the guard is accidentally loaded.
        if (attempt.pointer != IntPtr.Zero) MillBeamGpu_Destroy(attempt.pointer);
        return attempt.result == unchecked((int)0x80070057) && attempt.pointer == IntPtr.Zero;
    }

    /// <summary>Opt-in regression readback; never used by the viewer's display path.</summary>
    internal byte[] CopyPixelsForChecks()
    {
        _owner.VerifyAccess();
        var pixels = new byte[checked(_width * _height * 4)];
        Check(MillBeamGpu_ReadPixels(_handle, pixels, checked(_width * 4), pixels.Length));
        return pixels;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MillBeamGpu_ReadPixels(GpuHandle context, byte[] pixels, int stride, int capacity);
}
