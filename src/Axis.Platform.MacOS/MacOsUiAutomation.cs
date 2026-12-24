using System.Diagnostics;
using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.MacOS;

/// <summary>Reads the focused window's named accessible elements and supports their AXPress action.</summary>
public sealed class MacOsUiAutomation : IUiAutomation
{
    private const string Services = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;
    private static readonly AccessibilityTree.Limits Limits = new(MaxResults: 256, MaxVisited: 2000, MaxDepth: 32);
    // Leave time inside the worker deadline to return what a slow application has provided so far.
    private static readonly TimeSpan WalkBudget = TimeSpan.FromSeconds(1.5);
    private readonly object sync = new();
    private readonly Dictionary<string, (nint Handle, UiElementInfo Info)> elements = new();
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
            snapshotWindow = FocusedWindow();
            if (snapshotWindow == 0) return Task.FromResult<IReadOnlyList<UiElementInfo>>([]);
            nint key = MakeString("AXChildren");
            // The arrays keep their elements alive, so hold them until the walk is over.
            var arrays = new List<nint>();
            try
            {
                if (key == 0) return Task.FromResult<IReadOnlyList<UiElementInfo>>([]);
                var elapsed = Stopwatch.StartNew();
                List<UiElementInfo> result = AccessibilityTree.Collect(snapshotWindow, (node, max) => Children(node, key, max, arrays),
                    Describe, Limits, () => elapsed.Elapsed >= WalkBudget, cancellationToken);
                nint current = FocusedWindow();
                bool same = current != 0 && CFEqual(snapshotWindow, current);
                if (current != 0) CFRelease(current);
                if (!same) { Clear(); result.Clear(); }
                return Task.FromResult<IReadOnlyList<UiElementInfo>>(result);
            }
            catch { Clear(); throw; }
            finally
            {
                foreach (nint array in arrays) CFRelease(array);
                if (key != 0) CFRelease(key);
            }
        }
    }

    private static List<nint> Children(nint node, nint key, int max, List<nint> arrays)
    {
        var children = new List<nint>();
        if (AXUIElementCopyAttributeValues(node, key, 0, max, out nint array) != 0 || array == 0) return children;
        arrays.Add(array);
        nint count = CFArrayGetCount(array);
        for (nint i = 0; i < count; i++)
        {
            nint child = CFArrayGetValueAtIndex(array, i);
            if (child != 0 && CFGetTypeID(child) == AXUIElementGetTypeID()) children.Add(child);
        }
        return children;
    }

    // An application can change a control between discovery and the press. Pressing it anyway could do
    // something other than what the caller chose.
    internal static bool IsUnchanged(UiElementInfo listed, string name, string role, bool enabled) =>
        enabled && name == listed.Name && role == listed.Role;

    private UiElementInfo? Describe(nint element)
    {
        string name = ReadName(element);
        if (name.Length == 0) return null;
        string role = ReadString(element, "AXRole");
        if (role.Length == 0) return null;
        string id = Guid.NewGuid().ToString("N");
        var info = new UiElementInfo(id, name, role, ReadBoolean(element, "AXEnabled"));
        elements[id] = (CFRetain(element), info);
        return info;
    }

    private static string ReadName(nint element)
    {
        string name = ReadString(element, "AXTitle");
        return name.Length != 0 ? name : ReadString(element, "AXDescription");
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
            if (!elements.Remove(elementId, out var element)) return Task.FromResult(false);
            nint child = element.Handle;
            nint current = 0, action = 0;
            try
            {
                current = FocusedWindow();
                if (current == 0 || snapshotWindow == 0 || !CFEqual(current, snapshotWindow) ||
                    !IsUnchanged(element.Info, ReadName(child), ReadString(child, "AXRole"), ReadBoolean(child, "AXEnabled")))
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
        foreach (var (handle, _) in elements.Values) CFRelease(handle);
        elements.Clear();
        if (snapshotWindow != 0) CFRelease(snapshotWindow);
        snapshotWindow = 0;
    }

    ~MacOsUiAutomation() { Clear(); }

    private static nint FocusedWindow()
    {
        nint app = MacOsFocusedApplication.Copy();
        if (app == 0) return 0;
        try { return CopyAttribute(app, "AXFocusedWindow"); }
        finally { CFRelease(app); }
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
    [DllImport(Services)] private static extern nuint AXUIElementGetTypeID();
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
