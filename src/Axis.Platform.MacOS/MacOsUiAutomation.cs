using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.MacOS;

/// <summary>Reads the focused window's accessible children and supports their AXPress action.</summary>
public sealed class MacOsUiAutomation : IUiAutomation
{
    private const string Services = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;
    private readonly object sync = new();
    private readonly Dictionary<string, nint> elements = new();
    private nint snapshotWindow;
    public string CapabilityName => "ui_automation";

    public PlatformCapabilityAvailability GetAvailability()
    {
        if (!OperatingSystem.IsMacOS()) return PlatformCapabilityAvailability.Unavailable("Requires macOS.");
        return AXIsProcessTrusted() ? PlatformCapabilityAvailability.Available()
            : PlatformCapabilityAvailability.PermissionRequired("Grant Accessibility permission to the Axis host.");
    }

    private static void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (!AXIsProcessTrusted()) throw new UnauthorizedAccessException("macOS Accessibility permission is required.");
    }

    public Task<IReadOnlyList<UiElementInfo>> GetFocusedWindowElementsAsync(CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        return MacOsAccessibilityWorker.Run(t => Enumerate(t).GetAwaiter().GetResult(), cancellationToken);
    }

    private Task<IReadOnlyList<UiElementInfo>> Enumerate(CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        lock (sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Clear();
            var result = new List<UiElementInfo>();
            snapshotWindow = FocusedWindow();
            if (snapshotWindow == 0) return Task.FromResult<IReadOnlyList<UiElementInfo>>(result);
            nint key = MakeString("AXChildren");
            nint children = 0;
            try
            {
                if (key == 0 || AXUIElementCopyAttributeValues(snapshotWindow, key, 0, 128, out children) != 0 || children == 0)
                    return Task.FromResult<IReadOnlyList<UiElementInfo>>(result);
                nint count = Math.Min(CFArrayGetCount(children), 128);
                for (int i = 0; i < count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    nint child = CFArrayGetValueAtIndex(children, i);
                    if (child == 0 || CFGetTypeID(child) != AXUIElementGetTypeID()) continue;
                    _ = AXUIElementSetMessagingTimeout(child, 0.5f);
                    string name = ReadString(child, "AXTitle");
                    if (name.Length == 0) name = ReadString(child, "AXDescription");
                    string role = ReadString(child, "AXRole");
                    if (name.Length == 0 || role.Length == 0) continue;
                    bool enabled = ReadBoolean(child, "AXEnabled");
                    string id = Guid.NewGuid().ToString("N");
                    elements[id] = CFRetain(child);
                    result.Add(new(id, name, role, enabled));
                }
                nint current = FocusedWindow();
                bool same = current != 0 && CFEqual(snapshotWindow, current);
                if (current != 0) CFRelease(current);
                if (!same) { Clear(); result.Clear(); }
                return Task.FromResult<IReadOnlyList<UiElementInfo>>(result);
            }
            catch { Clear(); throw; }
            finally
            {
                if (children != 0) CFRelease(children);
                if (key != 0) CFRelease(key);
            }
        }
    }

    public Task<bool> InvokeElementAsync(string elementId, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(elementId);
        return MacOsAccessibilityWorker.Run(t => Invoke(elementId, t).GetAwaiter().GetResult(), cancellationToken);
    }

    private Task<bool> Invoke(string elementId, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(elementId);
        lock (sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!elements.Remove(elementId, out nint child)) return Task.FromResult(false);
            nint current = 0, action = 0;
            try
            {
                current = FocusedWindow();
                if (current == 0 || snapshotWindow == 0 || !CFEqual(current, snapshotWindow) || !ReadBoolean(child, "AXEnabled"))
                    return Task.FromResult(false);
                action = MakeString("AXPress");
                nint latest = FocusedWindow();
                bool stillFocused = latest != 0 && CFEqual(latest, snapshotWindow);
                if (latest != 0) CFRelease(latest);
                if (!stillFocused) return Task.FromResult(false);
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(action != 0 && AXUIElementPerformAction(child, action) == 0);
            }
            finally
            {
                if (action != 0) CFRelease(action);
                if (current != 0) CFRelease(current);
                CFRelease(child);
            }
        }
    }

    private void Clear()
    {
        foreach (nint child in elements.Values) CFRelease(child);
        elements.Clear();
        if (snapshotWindow != 0) CFRelease(snapshotWindow);
        snapshotWindow = 0;
    }

    ~MacOsUiAutomation() { Clear(); }

    private static nint FocusedWindow()
    {
        nint system = AXUIElementCreateSystemWide(), app = 0;
        if (system == 0) return 0;
        try
        {
            _ = AXUIElementSetMessagingTimeout(system, 0.5f);
            app = CopyAttribute(system, "AXFocusedApplication");
            if (app != 0) _ = AXUIElementSetMessagingTimeout(app, 0.5f);
            return app == 0 ? 0 : CopyAttribute(app, "AXFocusedWindow");
        }
        finally { if (app != 0) CFRelease(app); CFRelease(system); }
    }

    private static nint MakeString(string text) => CFStringCreateWithCString(0, text, Utf8);
    private static nint CopyAttribute(nint element, string attribute)
    {
        nint key = MakeString(attribute);
        if (key == 0) return 0;
        try { return AXUIElementCopyAttributeValue(element, key, out nint value) == 0 ? value : 0; }
        finally { CFRelease(key); }
    }

    private static string ReadString(nint element, string attribute)
    {
        nint value = CopyAttribute(element, attribute);
        if (value == 0) return "";
        try
        {
            if (CFGetTypeID(value) != CFStringGetTypeID()) return "";
            int count = (int)Math.Clamp((long)CFStringGetLength(value), 0, 1024);
            char[] chars = new char[count];
            CFStringGetCharacters(value, new Range(0, count), chars);
            if (count > 0 && char.IsHighSurrogate(chars[count - 1])) count--;
            return new string(chars, 0, count);
        }
        finally { CFRelease(value); }
    }

    private static bool ReadBoolean(nint element, string attribute)
    {
        nint value = CopyAttribute(element, attribute);
        if (value == 0) return false;
        try { return CFGetTypeID(value) == CFBooleanGetTypeID() && CFBooleanGetValue(value); }
        finally { CFRelease(value); }
    }

    [DllImport(Services)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXIsProcessTrusted();
    [DllImport(Services)] private static extern nint AXUIElementCreateSystemWide();
    [DllImport(Services)] private static extern nuint AXUIElementGetTypeID();
    [DllImport(Services)] private static extern int AXUIElementSetMessagingTimeout(nint element, float timeout);
    [DllImport(Services)] private static extern int AXUIElementCopyAttributeValue(nint element, nint attribute, out nint value);
    [DllImport(Services)] private static extern int AXUIElementCopyAttributeValues(nint element, nint attribute, nint index, nint max, out nint values);
    [DllImport(Services)] private static extern int AXUIElementPerformAction(nint element, nint action);
    [DllImport(Foundation)] private static extern nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Range(nint Location, nint Length);
    [DllImport(Foundation)] private static extern nint CFStringGetLength(nint value);
    [DllImport(Foundation)] private static extern void CFStringGetCharacters(nint value, Range range,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] characters);
    [DllImport(Foundation)] private static extern nuint CFGetTypeID(nint value);
    [DllImport(Foundation)] private static extern nuint CFStringGetTypeID();
    [DllImport(Foundation)] private static extern nuint CFBooleanGetTypeID();
    [DllImport(Foundation)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFBooleanGetValue(nint value);
    [DllImport(Foundation)] private static extern nint CFArrayGetCount(nint array);
    [DllImport(Foundation)] private static extern nint CFArrayGetValueAtIndex(nint array, nint index);
    [DllImport(Foundation)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFEqual(nint first, nint second);
    [DllImport(Foundation)] private static extern nint CFRetain(nint value);
    [DllImport(Foundation)] private static extern void CFRelease(nint value);
}
