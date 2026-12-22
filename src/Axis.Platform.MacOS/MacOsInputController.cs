using System.Diagnostics;
using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.MacOS;

/// <summary>Posts on-demand Quartz input events to the current desktop.</summary>
public sealed class MacOsInputController : IInputController
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const ulong ShiftFlag = 1UL << 17, ControlFlag = 1UL << 18, OptionFlag = 1UL << 19, CommandFlag = 1UL << 20;
    private const ulong ModifierMask = ShiftFlag | ControlFlag | OptionFlag | CommandFlag;
    private const ulong NumericPadFlag = 1UL << 21, FnFlag = 1UL << 23;
    private const int CombinedSessionState = 0;
    private static readonly TimeSpan ModifierPatience = TimeSpan.FromMilliseconds(200);
    private static readonly (KeyModifiers Modifier, ushort Key)[] ModifierKeys =
        [(KeyModifiers.Control, 59), (KeyModifiers.Shift, 56), (KeyModifiers.Alt, 58), (KeyModifiers.Meta, 55)];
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

    public async Task ClickAsync(int x, int y, MouseButton button, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        (uint down, uint up, uint native) = button switch
        {
            MouseButton.Left => (1u, 2u, 0u),
            MouseButton.Right => (3u, 4u, 1u),
            MouseButton.Middle => (25u, 26u, 2u),
            _ => throw new ArgumentOutOfRangeException(nameof(button))
        };
        if (!MacOsDisplays.Contains(MacOsDisplays.Active(), x, y))
            throw new ArgumentOutOfRangeException(nameof(x), "Click must be on a display.");
        await EnsureNoHeldModifiersAsync(cancellationToken).ConfigureAwait(false);
        nint press = CGEventCreateMouseEvent(0, down, new Point(x, y), native);
        nint release = CGEventCreateMouseEvent(0, up, new Point(x, y), native);
        Post(press, release);
    }

    public async Task TypeTextAsync(string text, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 16384) throw new ArgumentOutOfRangeException(nameof(text));
        for (int offset = 0; offset < text.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The user can press a modifier while a long text is being typed.
            await EnsureNoHeldModifiersAsync(cancellationToken).ConfigureAwait(false);
            char current = text[offset];
            if (current is '\r' or '\n' or '\t')
            {
                ushort code = current == '\t' ? (ushort)48 : (ushort)36;
                Post(KeyEvent(code, true, KeyModifiers.None), KeyEvent(code, false, KeyModifiers.None));
                offset += current == '\r' && offset + 1 < text.Length && text[offset + 1] == '\n' ? 2 : 1;
                continue;
            }
            int length = 0;
            while (length < 20 && offset + length < text.Length && text[offset + length] is not ('\r' or '\n' or '\t'))
                length++;
            if (offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1]) &&
                char.IsLowSurrogate(text[offset + length])) length--;
            string part = text.Substring(offset, length);
            nint down = KeyEvent(0, true, KeyModifiers.None);
            nint up = KeyEvent(0, false, KeyModifiers.None);
            if (down != 0 && up != 0)
            {
                CGEventKeyboardSetUnicodeString(down, (nuint)part.Length, part);
                CGEventKeyboardSetUnicodeString(up, (nuint)part.Length, part);
            }
            Post(down, up);
            offset += length;
        }
    }

    public async Task PressKeyAsync(string key, KeyModifiers modifiers, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(key);
        if ((modifiers & ~(KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
            throw new ArgumentOutOfRangeException(nameof(modifiers));
        if (!Keys.TryGetValue(key, out ushort code)) throw new ArgumentException("Unsupported key name.", nameof(key));
        await EnsureNoHeldModifiersAsync(cancellationToken).ConfigureAwait(false);
        Post(ChordEvents(code, modifiers).Select(e => KeyEvent(e.Code, e.Down, e.Held)).ToArray());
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

    // Home, End, Page Up, Page Down, forward Delete and F1 to F12.
    private static readonly HashSet<ushort> FnKeys = [115, 119, 116, 121, 117, 122, 120, 99, 118, 96, 97, 98, 100, 101, 109, 103, 111];

    // Held modifiers would turn typed text into shortcuts and change what a click does.
    internal static void RejectHeldModifiers(ulong flags)
    {
        if ((flags & ModifierMask) != 0)
            throw new InvalidOperationException("A modifier is already held on the desktop.");
    }

    // The state can lag behind posted events, so a modifier may belong to a chord that has just been sent.
    // Give it a moment to clear before treating it as held by the user.
    internal static async Task EnsureNoHeldModifiersAsync(Func<ulong> readFlags, TimeSpan patience, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            ulong flags = readFlags();
            if ((flags & ModifierMask) == 0) return;
            if (elapsed.Elapsed >= patience) RejectHeldModifiers(flags);
            await Task.Delay(5, token).ConfigureAwait(false);
        }
    }

    private static Task EnsureNoHeldModifiersAsync(CancellationToken token) =>
        EnsureNoHeldModifiersAsync(() => CGEventSourceFlagsState(CombinedSessionState), ModifierPatience, token);

    // Press and release the modifier keys themselves. If only the main key carries the modifier flags, macOS
    // keeps reporting the modifiers as held after the chord. Held is the set of modifiers after each event.
    internal static List<(ushort Code, bool Down, KeyModifiers Held)> ChordEvents(ushort code, KeyModifiers modifiers)
    {
        var events = new List<(ushort, bool, KeyModifiers)>();
        var held = KeyModifiers.None;
        var pressed = ModifierKeys.Where(m => modifiers.HasFlag(m.Modifier)).ToArray();
        foreach (var (modifier, key) in pressed) events.Add((key, true, held |= modifier));
        events.Add((code, true, held));
        events.Add((code, false, held));
        foreach (var (modifier, key) in pressed.Reverse()) events.Add((key, false, held &= ~modifier));
        return events;
    }

    // A new event inherits flags from the current desktop state. Fn left over from an arrow key would turn the
    // next letter into a system shortcut, so set the flags that a keyboard sends for this key and no others.
    internal static ulong ChordFlags(ulong created, ushort code, KeyModifiers modifiers)
    {
        ulong flags = created & ~(ModifierMask | FnFlag | NumericPadFlag);
        if (code is >= 123 and <= 126) flags |= FnFlag | NumericPadFlag; // arrows
        else if (FnKeys.Contains(code)) flags |= FnFlag;
        if (modifiers.HasFlag(KeyModifiers.Shift)) flags |= ShiftFlag;
        if (modifiers.HasFlag(KeyModifiers.Control)) flags |= ControlFlag;
        if (modifiers.HasFlag(KeyModifiers.Alt)) flags |= OptionFlag;
        if (modifiers.HasFlag(KeyModifiers.Meta)) flags |= CommandFlag;
        return flags;
    }

    // A new event can inherit modifiers from the current desktop state, so always set them.
    private static nint KeyEvent(ushort code, bool down, KeyModifiers modifiers)
    {
        nint ev = CGEventCreateKeyboardEvent(0, code, down);
        if (ev != 0) CGEventSetFlags(ev, ChordFlags(CGEventGetFlags(ev), code, modifiers));
        return ev;
    }

    // Post all events or none, so a key is never left down because its release could not be created.
    private static void Post(params nint[] events)
    {
        try
        {
            if (events.Contains(0)) throw new InvalidOperationException("Could not create a Quartz event.");
            foreach (nint ev in events) CGEventPost(0, ev);
        }
        finally { foreach (nint ev in events) if (ev != 0) CFRelease(ev); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(double X, double Y);
    [DllImport(CoreGraphics)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightPostEventAccess();
    [DllImport(CoreGraphics)] private static extern nint CGEventCreateMouseEvent(nint source, uint type, Point point, uint button);
    [DllImport(CoreGraphics)] private static extern nint CGEventCreateKeyboardEvent(nint source, ushort key, [MarshalAs(UnmanagedType.I1)] bool down);
    [DllImport(CoreGraphics)] private static extern void CGEventKeyboardSetUnicodeString(nint ev, nuint length, [MarshalAs(UnmanagedType.LPWStr)] string text);
    [DllImport(CoreGraphics)] private static extern void CGEventSetFlags(nint ev, ulong flags);
    [DllImport(CoreGraphics)] private static extern ulong CGEventGetFlags(nint ev);
    [DllImport(CoreGraphics)] private static extern ulong CGEventSourceFlagsState(int state);
    [DllImport(CoreGraphics)] private static extern void CGEventPost(uint tap, nint ev);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
}
