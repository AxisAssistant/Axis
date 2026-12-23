using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Axis.Platform.Windows;

// Keep this scope on one thread. Coordinates are physical desktop pixels.
internal sealed class WindowsDpiScope : IDisposable
{
    private readonly IntPtr previous;

    private WindowsDpiScope()
    {
        previous = SetThreadDpiAwarenessContext(new IntPtr(-4)); // Per Monitor V2
        if (previous == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not enable per-monitor DPI awareness.");
    }

    internal static WindowsDpiScope Enter() => new();

    public void Dispose()
    {
        if (SetThreadDpiAwarenessContext(previous) == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not restore thread DPI awareness.");
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
