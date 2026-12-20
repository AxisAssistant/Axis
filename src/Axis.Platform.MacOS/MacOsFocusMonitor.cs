using System.Diagnostics;
using System.Runtime.InteropServices;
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
        return MacOsAccessibilityWorker.Run(ReadActiveWindow, cancellationToken);
    }

    private static FocusedWindowInfo? ReadActiveWindow(CancellationToken cancellationToken)
    {
        nint system = AXUIElementCreateSystemWide();
        if (system == 0) return null;
        nint app = 0, window = 0;
        try
        {
            _ = AXUIElementSetMessagingTimeout(system, 0.5f);
            app = CopyAttribute(system, "AXFocusedApplication");
            if (app != 0) _ = AXUIElementSetMessagingTimeout(app, 0.5f);
            if (app == 0 || AXUIElementGetPid(app, out int pid) != 0 || pid <= 0)
                return null;
            window = CopyAttribute(app, "AXFocusedWindow");
            if (window == 0) return null;
            _ = AXUIElementSetMessagingTimeout(window, 0.5f);
            nint title = CopyAttribute(window, "AXTitle");
            string name = "";
            try
            {
                if (title != 0 && CFGetTypeID(title) == CFStringGetTypeID())
                {
                    // Copy at most 1024 UTF-16 code units. Leave out a trailing
                    // high surrogate if the limit splits a Unicode scalar.
                    nint length = CFStringGetLength(title);
                    int count = (int)Math.Clamp((long)length, 0, 1024);
                    char[] chars = new char[count];
                    CFStringGetCharacters(title, new Range(0, count), chars);
                    if (count > 0 && char.IsHighSurrogate(chars[count - 1])) count--;
                    name = new string(chars, 0, count);
                }
            }
            finally { if (title != 0) CFRelease(title); }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var process = Process.GetProcessById(pid);
                return new(process.ProcessName, name, pid, DateTimeOffset.UtcNow);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { return null; }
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
    [DllImport(ApplicationServices)] private static extern int AXUIElementSetMessagingTimeout(nint element, float timeout);
    [DllImport(ApplicationServices)] private static extern int AXUIElementGetPid(nint element, out int pid);
    [DllImport(ApplicationServices)] private static extern int AXUIElementCopyAttributeValue(nint element, nint attribute, out nint value);
    [DllImport(CoreFoundation)] private static extern nint CFStringCreateWithCString(nint allocator, string value, uint encoding);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Range(nint Location, nint Length);
    [DllImport(CoreFoundation)] private static extern nint CFStringGetLength(nint value);
    [DllImport(CoreFoundation)] private static extern nuint CFGetTypeID(nint value);
    [DllImport(CoreFoundation)] private static extern nuint CFStringGetTypeID();
    [DllImport(CoreFoundation)] private static extern void CFStringGetCharacters(nint value, Range range,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] characters);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
}
