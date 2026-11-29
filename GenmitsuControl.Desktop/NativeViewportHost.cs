using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace GenmitsuControl.Desktop;

/// <summary>Child HWND for the flip chain and a separate, hit-transparent WPF surface for the viewport chrome.</summary>
internal sealed class NativeViewportHost(Action handleReady, Action detached, Action<Exception> failed) : HwndHost
{
    private const int Child = 0x40000000, Visible = 0x10000000, HitTransparent = 0x20, NoActivate = 0x08000000;
    private const string ViewportClass = "MillBeam.ToolpathViewport";
    private static readonly Lazy<ushort> WindowClass = new(RegisterViewport);
    private static readonly WindowProcedure DefaultProcedure = DefWindowProc;
    private readonly ContainerVisual _drawing = new();
    internal DrawingVisual Marker { get; } = new();
    internal DrawingVisual Cube { get; } = new();
    internal DrawingVisual Annotations { get; } = new();
    private HwndSource? _overlay;
    internal nint Target { get; private set; }

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        nint module = GetModuleHandle(null);
        // The WGL drawable must be opaque to the compositor. WM_NCHITTEST handles input
        // passthrough independently, while the child containing WPF chrome stays layered.
        Target = WindowClass.Value == 0 ? 0 : CreateWindowEx(NoActivate, ViewportClass, "", Child | Visible,
            0, 0, 1, 1, parent.Handle, 0, module, 0);
        if (Target == 0)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            Target = CreateWindowEx(HitTransparent | NoActivate, "STATIC", "", Child,
                0, 0, 1, 1, parent.Handle, 0, 0, 0);
            if (Target != 0)
            {
                Dispatcher.BeginInvoke(() => failed(error));
                return new HandleRef(this, Target);
            }
        }
        if (Target == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var options = new HwndSourceParameters("MillBeam viewport overlay")
            {
                ParentWindow = Target, WindowStyle = Child | Visible, ExtendedWindowStyle = HitTransparent | NoActivate,
                UsesPerPixelTransparency = true, Width = 1, Height = 1, PositionX = 0, PositionY = 0, TreatAsInputRoot = false
            };
            if (_drawing.Children.Count == 0)
            {
                _drawing.Children.Add(Marker);
                _drawing.Children.Add(Cube);
                _drawing.Children.Add(Annotations);
            }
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

    internal (int Width, int Height) ClientPixels
    {
        get
        {
            if (Target != 0 && GetClientRect(Target, out var bounds))
                return (bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
            return (0, 0);
        }
    }

    internal void UpdateScale(Size logicalSize)
    {
        if (_overlay?.CompositionTarget is { } target)
        {
            var pixels = ClientPixels;
            var transform = target.TransformToDevice;
            double x = pixels.Width / logicalSize.Width / transform.M11, y = pixels.Height / logicalSize.Height / transform.M22;
            if (x > 0 && y > 0 && (_drawing.Transform is not ScaleTransform scale || scale.ScaleX != x || scale.ScaleY != y))
                _drawing.Transform = new ScaleTransform(x, y);
        }
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == 0x0005 && _overlay is not null)
        {
            int width = (int)((long)lParam & 0xffff), height = (int)(((long)lParam >> 16) & 0xffff);
            SetWindowPos(_overlay.Handle, 0, 0, 0, width, height, 0x0010);
            // The surrounding Viewbox can resize a child HWND without a new logical layout.
            Dispatcher.BeginInvoke(handleReady);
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

    // WGL requires a stable device context for the window's lifetime.
    private static ushort RegisterViewport()
    {
        var wc = new WindowClassEx
        {
            Size = (uint)Marshal.SizeOf<WindowClassEx>(), Style = 0x20, // CS_OWNDC
            Procedure = Marshal.GetFunctionPointerForDelegate(DefaultProcedure),
            Instance = GetModuleHandle(null), ClassName = ViewportClass
        };
        return RegisterClassEx(ref wc);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassEx
    {
        internal uint Size, Style;
        internal nint Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background;
        internal string? Menu, ClassName;
        internal nint SmallIcon;
    }

    private delegate nint WindowProcedure(nint hwnd, int msg, nint wp, nint lp);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint hwnd, int msg, nint wp, nint lp);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? module);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClassEx wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string className, string title, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out PixelRect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, int flags);
}
