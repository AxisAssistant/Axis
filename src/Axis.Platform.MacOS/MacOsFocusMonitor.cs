using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.MacOS;

public sealed class MacOsFocusMonitor : IFocusMonitor
{
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;
    public string CapabilityName => "focus_monitor";

    public PlatformCapabilityAvailability GetAvailability()
    {
        if (!OperatingSystem.IsMacOS()) return PlatformCapabilityAvailability.Unavailable("Requires macOS.");
        return AXIsProcessTrusted()
            ? PlatformCapabilityAvailability.Available()
            : PlatformCapabilityAvailability.PermissionRequired("Grant Accessibility permission to the Axis host in macOS settings.");
    }

    public Task<FocusedWindowInfo?> GetActiveWindowAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (!AXIsProcessTrusted()) throw new UnauthorizedAccessException("macOS Accessibility permission is required.");
        nint system = AXUIElementCreateSystemWide();
        if (system == 0) return Task.FromResult<FocusedWindowInfo?>(null);
        nint app = 0, window = 0;
        try
        {
            app = CopyAttribute(system, "AXFocusedApplication");
            if (app == 0 || AXUIElementGetPid(app, out int pid) != 0 || pid <= 0)
                return Task.FromResult<FocusedWindowInfo?>(null);
            window = CopyAttribute(app, "AXFocusedWindow");
            if (window == 0) return Task.FromResult<FocusedWindowInfo?>(null);
            nint title = CopyAttribute(window, "AXTitle");
            string name = "";
            try
            {
                if (title != 0)
                {
                    byte[] buffer = new byte[4096];
                    if (CFStringGetCString(title, buffer, buffer.Length, Utf8))
                        name = Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0));
                    if (name.Length > 1024) name = name[..1024];
                }
            }
            finally { if (title != 0) CFRelease(title); }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var process = Process.GetProcessById(pid);
                return Task.FromResult<FocusedWindowInfo?>(new(process.ProcessName, name, pid, DateTimeOffset.UtcNow));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { return Task.FromResult<FocusedWindowInfo?>(null); }
        }
        finally
        {
            if (window != 0) CFRelease(window);
            if (app != 0) CFRelease(app);
            CFRelease(system);
        }
    }

    private static nint CopyAttribute(nint element, string attribute)
    {
        nint key = CFStringCreateWithCString(0, attribute, Utf8);
        if (key == 0) return 0;
        try { return AXUIElementCopyAttributeValue(element, key, out nint value) == 0 ? value : 0; }
        finally { CFRelease(key); }
    }

    [DllImport(ApplicationServices)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXIsProcessTrusted();
    [DllImport(ApplicationServices)] private static extern nint AXUIElementCreateSystemWide();
    [DllImport(ApplicationServices)] private static extern int AXUIElementGetPid(nint element, out int pid);
    [DllImport(ApplicationServices)] private static extern int AXUIElementCopyAttributeValue(nint element, nint attribute, out nint value);
    [DllImport(CoreFoundation)] private static extern nint CFStringCreateWithCString(nint allocator, string value, uint encoding);
    [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(nint value, byte[] buffer, int size, uint encoding);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
}
