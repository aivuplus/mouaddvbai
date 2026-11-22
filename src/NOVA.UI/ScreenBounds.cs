using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NOVA.UI;

/// <summary>
/// The whole monitor a window is on, in WPF units. Full screen uses it instead of "maximized": a maximized
/// window with WindowChrome keeps out of the taskbar, so the picture area was shorter than the screen and a
/// 16:9 picture got black bars on the left and right.
/// </summary>
internal static class ScreenBounds
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32 { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect32 Monitor; public Rect32 Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    private const uint MonitorDefaultToNearest = 2;

    public static Rect? Of(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return null;
        var mi = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, MonitorDefaultToNearest), ref mi)) return null;
        var src = PresentationSource.FromVisual(w);
        var m = src?.CompositionTarget?.TransformFromDevice ?? System.Windows.Media.Matrix.Identity;
        var tl = m.Transform(new Point(mi.Monitor.Left, mi.Monitor.Top));
        var br = m.Transform(new Point(mi.Monitor.Right, mi.Monitor.Bottom));
        return new Rect(tl, br);
    }
}
