using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.MacOS;

/// <summary>Posts on-demand Quartz input events to the current desktop.</summary>
public sealed class MacOsInputController : IInputController
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    public string CapabilityName => "input_controller";
    public PlatformCapabilityAvailability GetAvailability()
    {
        if (!OperatingSystem.IsMacOS()) return PlatformCapabilityAvailability.Unavailable("Requires macOS.");
        return CGPreflightPostEventAccess() ? PlatformCapabilityAvailability.Available()
            : PlatformCapabilityAvailability.PermissionRequired("Grant permission to post input events to the Axis host.");
    }

    private static void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (!CGPreflightPostEventAccess()) throw new UnauthorizedAccessException("macOS input permission is required.");
    }

    public Task MovePointerAsync(int x, int y, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        Post(CGEventCreateMouseEvent(0, 5, new Point(x, y), 0));
        return Task.CompletedTask;
    }

    public Task ClickAsync(int x, int y, MouseButton button, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        (uint down, uint up, uint native) = button switch
        {
            MouseButton.Left => (1u, 2u, 0u),
            MouseButton.Right => (3u, 4u, 1u),
            MouseButton.Middle => (25u, 26u, 2u),
            _ => throw new ArgumentOutOfRangeException(nameof(button))
        };
        nint press = CGEventCreateMouseEvent(0, down, new Point(x, y), native);
        nint release = CGEventCreateMouseEvent(0, up, new Point(x, y), native);
        PostPair(press, release);
        return Task.CompletedTask;
    }

    public Task TypeTextAsync(string text, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 16384) throw new ArgumentOutOfRangeException(nameof(text));
        for (int offset = 0; offset < text.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            char current = text[offset];
            if (current is '\r' or '\n' or '\t')
            {
                ushort code = current == '\t' ? (ushort)48 : (ushort)36;
                PostPair(CGEventCreateKeyboardEvent(0, code, true), CGEventCreateKeyboardEvent(0, code, false));
                offset += current == '\r' && offset + 1 < text.Length && text[offset + 1] == '\n' ? 2 : 1;
                continue;
            }
            int length = 0;
            while (length < 20 && offset + length < text.Length && text[offset + length] is not ('\r' or '\n' or '\t'))
                length++;
            if (offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1]) &&
                char.IsLowSurrogate(text[offset + length])) length--;
            string part = text.Substring(offset, length);
            nint down = CGEventCreateKeyboardEvent(0, 0, true);
            nint up = CGEventCreateKeyboardEvent(0, 0, false);
            if (down != 0 && up != 0)
            {
                CGEventKeyboardSetUnicodeString(down, (nuint)part.Length, part);
                CGEventKeyboardSetUnicodeString(up, (nuint)part.Length, part);
            }
            PostPair(down, up);
            offset += length;
        }
        return Task.CompletedTask;
    }

    public Task PressKeyAsync(string key, KeyModifiers modifiers, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(key);
        if ((modifiers & ~(KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
            throw new ArgumentOutOfRangeException(nameof(modifiers));
        if (!Keys.TryGetValue(key, out ushort code)) throw new ArgumentException("Unsupported key name.", nameof(key));
        ulong flags = 0;
        if (modifiers.HasFlag(KeyModifiers.Shift)) flags |= 1UL << 17;
        if (modifiers.HasFlag(KeyModifiers.Control)) flags |= 1UL << 18;
        if (modifiers.HasFlag(KeyModifiers.Alt)) flags |= 1UL << 19;
        if (modifiers.HasFlag(KeyModifiers.Meta)) flags |= 1UL << 20;
        nint down = CGEventCreateKeyboardEvent(0, code, true), up = CGEventCreateKeyboardEvent(0, code, false);
        if (down != 0) CGEventSetFlags(down, flags);
        if (up != 0) CGEventSetFlags(up, flags);
        PostPair(down, up);
        return Task.CompletedTask;
    }

    // Quartz virtual key codes refer to physical keys on an ANSI keyboard.
    private static readonly Dictionary<string, ushort> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"]=0, ["S"]=1, ["D"]=2, ["F"]=3, ["H"]=4, ["G"]=5, ["Z"]=6, ["X"]=7,
        ["C"]=8, ["V"]=9, ["B"]=11, ["Q"]=12, ["W"]=13, ["E"]=14, ["R"]=15,
        ["Y"]=16, ["T"]=17, ["1"]=18, ["2"]=19, ["3"]=20, ["4"]=21, ["6"]=22,
        ["5"]=23, ["9"]=25, ["7"]=26, ["8"]=28, ["0"]=29, ["O"]=31, ["U"]=32,
        ["I"]=34, ["P"]=35, ["Enter"]=36, ["L"]=37, ["J"]=38, ["K"]=40, ["N"]=45,
        ["M"]=46, ["Tab"]=48, ["Space"]=49, ["Backspace"]=51, ["Escape"]=53, ["Esc"]=53,
        ["Home"]=115, ["PageUp"]=116, ["Delete"]=117, ["End"]=119, ["PageDown"]=121,
        ["Left"]=123, ["Right"]=124, ["Down"]=125, ["Up"]=126,
        ["F1"]=122, ["F2"]=120, ["F3"]=99, ["F4"]=118, ["F5"]=96, ["F6"]=97,
        ["F7"]=98, ["F8"]=100, ["F9"]=101, ["F10"]=109, ["F11"]=103, ["F12"]=111
    };

    private static void Post(nint ev)
    {
        if (ev == 0) throw new InvalidOperationException("Could not create a Quartz event.");
        try { CGEventPost(0, ev); } finally { CFRelease(ev); }
    }

    private static void PostPair(nint down, nint up)
    {
        if (down == 0 || up == 0)
        {
            if (down != 0) CFRelease(down);
            if (up != 0) CFRelease(up);
            throw new InvalidOperationException("Could not create a Quartz event pair.");
        }
        try { CGEventPost(0, down); CGEventPost(0, up); }
        finally { CFRelease(down); CFRelease(up); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(double X, double Y);
    [DllImport(CoreGraphics)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightPostEventAccess();
    [DllImport(CoreGraphics)] private static extern nint CGEventCreateMouseEvent(nint source, uint type, Point point, uint button);
    [DllImport(CoreGraphics)] private static extern nint CGEventCreateKeyboardEvent(nint source, ushort key, [MarshalAs(UnmanagedType.I1)] bool down);
    [DllImport(CoreGraphics)] private static extern void CGEventKeyboardSetUnicodeString(nint ev, nuint length, [MarshalAs(UnmanagedType.LPWStr)] string text);
    [DllImport(CoreGraphics)] private static extern void CGEventSetFlags(nint ev, ulong flags);
    [DllImport(CoreGraphics)] private static extern void CGEventPost(uint tap, nint ev);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
}
