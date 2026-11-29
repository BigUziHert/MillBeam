using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace GenmitsuControl.Desktop;

/// <summary>Child HWND for the flip chain and a separate, hit-transparent WPF surface for the viewport chrome.</summary>
internal sealed class D3D11ViewportHost(Action handleReady, Action detached, Action<Exception> failed) : HwndHost
{
    private const int Child = 0x40000000, Visible = 0x10000000, HitTransparent = 0x20, NoActivate = 0x08000000;
    private readonly DrawingVisual _drawing = new();
    private HwndSource? _overlay;
    internal nint Target { get; private set; }

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        Target = CreateWindowEx(HitTransparent | NoActivate, "STATIC", "", Child | Visible,
            0, 0, 1, 1, parent.Handle, 0, 0, 0);
        if (Target == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var options = new HwndSourceParameters("MillBeam viewport overlay")
            {
                ParentWindow = Target, WindowStyle = Child | Visible, ExtendedWindowStyle = HitTransparent | NoActivate,
                UsesPerPixelTransparency = true, Width = 1, Height = 1, PositionX = 0, PositionY = 0, TreatAsInputRoot = false
            };
            _overlay = new HwndSource(options) { RootVisual = _drawing };
            _overlay.AddHook(OverlayHook);
            _overlay.CompositionTarget.BackgroundColor = Colors.Transparent;
            if ((GetWindowLong(_overlay.Handle, -20) & 0x80000) == 0)
                throw new NotSupportedException("This Windows setup cannot layer the WPF controls over the native viewport.");
            Dispatcher.BeginInvoke(handleReady);
        }
        catch (Exception error) { Dispatcher.BeginInvoke(() => failed(error)); }
        return new HandleRef(this, Target);
    }

    internal DrawingContext BeginOverlay(DpiScale viewportScale)
    {
        if (_overlay?.CompositionTarget is { } target)
        {
            var transform = target.TransformToDevice;
            double x = viewportScale.DpiScaleX / transform.M11, y = viewportScale.DpiScaleY / transform.M22;
            if (_drawing.Transform is not ScaleTransform scale || scale.ScaleX != x || scale.ScaleY != y)
                _drawing.Transform = new ScaleTransform(x, y);
        }
        return _drawing.RenderOpen();
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == 0x0005 && _overlay is not null)
        {
            int width = (int)((long)lParam & 0xffff), height = (int)(((long)lParam >> 16) & 0xffff);
            SetWindowPos(_overlay.Handle, 0, 0, 0, width, height, 0x0010);
        }
        if (msg == 0x0084) { handled = true; return -1; }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private static nint OverlayHook(nint hwnd, int msg, nint wp, nint lp, ref bool handled)
    {
        if (msg == 0x0084) { handled = true; return -1; }
        return 0;
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        detached();
        _overlay?.Dispose();
        _overlay = null;
        Target = 0;
        DestroyWindow(hwnd.Handle);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string className, string title, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, int flags);
}
