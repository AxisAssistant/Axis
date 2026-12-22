using System.Runtime.InteropServices;

namespace Axis.Platform.MacOS;

/// <summary>Finds the application that has keyboard focus.</summary>
internal static class MacOsFocusedApplication
{
    private const string Services = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100, OnScreenOnly = 1, ExcludeDesktopElements = 16;
    private const int NumberSInt32 = 3, MaxCandidates = 4;
    private const float MessagingTimeoutSeconds = 0.5f;

    /// <summary>Returns the application's accessibility element, which the caller must release, or 0.</summary>
    internal static nint Copy()
    {
        nint system = AXUIElementCreateSystemWide();
        if (system == 0) return 0;
        try
        {
            // On the system-wide element this sets the default timeout for every element in this process.
            _ = AXUIElementSetMessagingTimeout(system, MessagingTimeoutSeconds);
            nint app = CopyAttribute(system, "AXFocusedApplication");
            if (app != 0) return app;
        }
        finally { CFRelease(system); }

        // The system-wide query can keep failing with kAXErrorCannotComplete while the application itself
        // still answers. Ask the owners of the front windows whether they are the active application.
        foreach (int pid in CandidateOwners(OnScreenWindows()))
        {
            nint app = AXUIElementCreateApplication(pid);
            if (app == 0) continue;
            if (IsFrontmost(app)) return app;
            CFRelease(app);
        }
        return 0;
    }

    /// <summary>Owners of normal-layer windows, given windows from front to back.</summary>
    internal static IReadOnlyList<int> CandidateOwners(IEnumerable<(int Layer, int ProcessId)> windows) =>
        windows.Where(w => w.Layer == 0 && w.ProcessId > 0).Select(w => w.ProcessId).Distinct().Take(MaxCandidates).ToArray();

    private static List<(int Layer, int ProcessId)> OnScreenWindows()
    {
        var windows = new List<(int, int)>();
        nint list = CGWindowListCopyWindowInfo(OnScreenOnly | ExcludeDesktopElements, 0);
        if (list == 0) return windows;
        nint layerKey = CFStringCreateWithCString(0, "kCGWindowLayer", Utf8);
        nint ownerKey = CFStringCreateWithCString(0, "kCGWindowOwnerPID", Utf8);
        try
        {
            if (layerKey == 0 || ownerKey == 0) return windows;
            nint count = CFArrayGetCount(list);
            for (nint i = 0; i < count; i++)
            {
                nint window = CFArrayGetValueAtIndex(list, i);
                if (ReadInt(window, layerKey) is { } layer && ReadInt(window, ownerKey) is { } pid) windows.Add((layer, pid));
            }
            return windows;
        }
        finally
        {
            if (ownerKey != 0) CFRelease(ownerKey);
            if (layerKey != 0) CFRelease(layerKey);
            CFRelease(list);
        }
    }

    private static int? ReadInt(nint dictionary, nint key)
    {
        nint value = CFDictionaryGetValue(dictionary, key);
        return value != 0 && CFGetTypeID(value) == CFNumberGetTypeID() && CFNumberGetValue(value, NumberSInt32, out int number)
            ? number : null;
    }

    private static bool IsFrontmost(nint app)
    {
        nint value = CopyAttribute(app, "AXFrontmost");
        if (value == 0) return false;
        try { return CFGetTypeID(value) == CFBooleanGetTypeID() && CFBooleanGetValue(value); }
        finally { CFRelease(value); }
    }

    private static nint CopyAttribute(nint element, string attribute)
    {
        nint key = CFStringCreateWithCString(0, attribute, Utf8);
        if (key == 0) return 0;
        try { return AXUIElementCopyAttributeValue(element, key, out nint value) == 0 ? value : 0; }
        finally { CFRelease(key); }
    }

    [DllImport(Services)] private static extern nint AXUIElementCreateSystemWide();
    [DllImport(Services)] private static extern nint AXUIElementCreateApplication(int pid);
    [DllImport(Services)] private static extern int AXUIElementSetMessagingTimeout(nint element, float timeout);
    [DllImport(Services)] private static extern int AXUIElementCopyAttributeValue(nint element, nint attribute, out nint value);
    [DllImport(Graphics)] private static extern nint CGWindowListCopyWindowInfo(uint option, uint relativeToWindow);
    [DllImport(Foundation)] private static extern nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
    [DllImport(Foundation)] private static extern nint CFArrayGetCount(nint array);
    [DllImport(Foundation)] private static extern nint CFArrayGetValueAtIndex(nint array, nint index);
    [DllImport(Foundation)] private static extern nint CFDictionaryGetValue(nint dictionary, nint key);
    [DllImport(Foundation)] private static extern nuint CFGetTypeID(nint value);
    [DllImport(Foundation)] private static extern nuint CFNumberGetTypeID();
    [DllImport(Foundation)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFNumberGetValue(nint number, nint type, out int value);
    [DllImport(Foundation)] private static extern nuint CFBooleanGetTypeID();
    [DllImport(Foundation)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFBooleanGetValue(nint value);
    [DllImport(Foundation)] private static extern void CFRelease(nint value);
}
