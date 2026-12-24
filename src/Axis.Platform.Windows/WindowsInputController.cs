using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.Windows;

public sealed class WindowsInputController : IInputController
{
    private static readonly SemaphoreSlim InputGate = new(1, 1);
    private static bool inputStateUncertain;
    public string CapabilityName => "input_controller";
    public PlatformCapabilityAvailability GetAvailability() => OperatingSystem.IsWindows()
        ? PlatformCapabilityAvailability.Available()
        : PlatformCapabilityAvailability.Unavailable("Input control requires Windows.");

    private static void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    }

    public async Task MovePointerAsync(int x, int y, CancellationToken cancellationToken)
    {
        await WithInputGate(() => MovePointer(x, y, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static Task MovePointer(int x, int y, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        using var dpi = WindowsDpiScope.Enter();
        if (!SetCursorPos(x, y)) throw new Win32Exception();
        return Task.CompletedTask;
    }

    public async Task ClickAsync(int x, int y, MouseButton button, CancellationToken cancellationToken)
    {
        await WithInputGate(() => Click(x, y, button, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static async Task Click(int x, int y, MouseButton button, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        (uint down, uint up) = button switch
        {
            MouseButton.Left => (2u, 4u),
            MouseButton.Right => (8u, 16u),
            MouseButton.Middle => (32u, 64u),
            _ => throw new ArgumentOutOfRangeException(nameof(button))
        };
        await WaitForClearKeysAsync(null, cancellationToken).ConfigureAwait(false);
        using var dpi = WindowsDpiScope.Enter();
        if (GetSystemMetrics(23) != 0 && button != MouseButton.Middle)
            (down, up) = button == MouseButton.Left ? (8u, 16u) : (2u, 4u);
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
        int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (width <= 0 || height <= 0 || x < left || y < top ||
            (long)x >= (long)left + width || (long)y >= (long)top + height)
            throw new ArgumentOutOfRangeException(nameof(x), "Click must be inside the virtual desktop.");
        int absoluteX = NormalizeCoordinate(x, left, width);
        int absoluteY = NormalizeCoordinate(y, top, height);
        // SendInput inserts the pair serially. Both events carry the requested
        // position, so a separate cursor move cannot redirect the click.
        SendPair(Mouse(down | 0x0001 | 0x4000 | 0x8000, absoluteX, absoluteY),
            Mouse(up | 0x0001 | 0x4000 | 0x8000, absoluteX, absoluteY));
    }

    public async Task TypeTextAsync(string text, CancellationToken cancellationToken)
    {
        await WithInputGate(() => TypeText(text, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static async Task TypeText(string text, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 16384) throw new ArgumentOutOfRangeException(nameof(text));
        await WaitForClearKeysAsync(null, cancellationToken).ConfigureAwait(false);
        for (int i = 0; i < text.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadHeldModifiers() != KeyModifiers.None)
                throw new InvalidOperationException("A modifier was pressed during text entry.");
            char c = text[i];
            if (TextControlKey(text, i) is { } control)
            {
                SendPair(Key(control.Key, 0), Key(control.Key, 2));
                i += control.Length - 1;
                continue;
            }
            SendPair(Key(0, 4, c), Key(0, 6, c));
        }
    }

    public async Task PressKeyAsync(string key, KeyModifiers modifiers, CancellationToken cancellationToken)
    {
        await WithInputGate(() => PressKey(key, modifiers, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static async Task WithInputGate(Func<Task> operation, CancellationToken token)
    {
        await InputGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (inputStateUncertain)
                throw new InvalidOperationException("A previous input release failed. Restart the host after restoring desktop input state.");
            await operation().ConfigureAwait(false);
        }
        finally { InputGate.Release(); }
    }

    private static async Task PressKey(string key, KeyModifiers modifiers, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(key);
        if ((modifiers & ~(KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
            throw new ArgumentOutOfRangeException(nameof(modifiers));
        ushort code = key.ToUpperInvariant() switch
        {
            "ENTER" => 0x0D, "TAB" => 0x09, "ESC" or "ESCAPE" => 0x1B,
            "BACKSPACE" => 0x08, "DELETE" => 0x2E, "SPACE" => 0x20,
            "LEFT" => 0x25, "UP" => 0x26, "RIGHT" => 0x27, "DOWN" => 0x28,
            "HOME" => 0x24, "END" => 0x23, "PAGEUP" => 0x21, "PAGEDOWN" => 0x22,
            _ when key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]) => (ushort)char.ToUpperInvariant(key[0]),
            _ when key.Length is 2 or 3 && (key[0] is 'F' or 'f') && key.Skip(1).All(char.IsAsciiDigit) && int.TryParse(key[1..], out int n) && n is >= 1 and <= 12 => (ushort)(0x6F + n),
            _ => throw new ArgumentException("Unsupported key name.", nameof(key))
        };
        await WaitForClearKeysAsync(code, cancellationToken).ConfigureAwait(false);
        var events = BuildChordEvents(code, modifiers);
        // SendInput inserts one batch serially without interleaving other input.
        // A partial insertion still needs releases for every unmatched key-down.
        Input[] inputs = events.Select(e => Key(e.Code, ExtendedFlag(e.Code) | (e.Up ? 2u : 0u))).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (sent == inputs.Length) return;
        var failure = new Win32Exception(Marshal.GetLastWin32Error(), "Windows did not accept the complete key chord.");
        var held = UnreleasedKeys(events, (int)sent);
        var cleanup = ReleaseModifiers(held, vk => SendOne(Key(vk, ExtendedFlag(vk) | 2)));
        if (cleanup.Count != 0)
        {
            inputStateUncertain = true;
            cleanup.Insert(0, failure);
            throw new AggregateException("A key release failed. Desktop input state may be modified.", cleanup);
        }
        throw failure;
    }

    internal static List<(ushort Code, bool Up)> BuildChordEvents(ushort code, KeyModifiers modifiers)
    {
        var events = new List<(ushort Code, bool Up)>();
        foreach (var (flag, vk) in new (KeyModifiers, ushort)[] {
            (KeyModifiers.Control, 0x11), (KeyModifiers.Shift, 0x10),
            (KeyModifiers.Alt, 0x12), (KeyModifiers.Meta, 0x5B) })
        {
            if ((modifiers & flag) != 0) events.Add((vk, false));
        }
        ushort[] heldModifiers = events.Select(e => e.Code).ToArray();
        events.Add((code, false));
        events.Add((code, true));
        foreach (ushort modifier in heldModifiers.Reverse()) events.Add((modifier, true));

        return events;
    }

    private static bool IsKeyDown(ushort key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    internal static (ushort Key, int Length)? TextControlKey(string text, int index) => text[index] switch
    {
        '\t' => (0x09, 1),
        '\r' when index + 1 < text.Length && text[index + 1] == '\n' => (0x0D, 2),
        '\r' or '\n' => (0x0D, 1),
        _ => null
    };

    private static async Task WaitForClearKeysAsync(ushort? key, CancellationToken token)
    {
        // Input state can lag a previous SendInput batch. Never release a key
        // observed down, and stop waiting if the user continues holding it.
        long start = Stopwatch.GetTimestamp();
        while (ReadHeldModifiers() != KeyModifiers.None || (key.HasValue && IsKeyDown(key.Value)))
        {
            token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(100))
                throw new InvalidOperationException("A conflicting key is held on the desktop.");
            await Task.Delay(10, token).ConfigureAwait(false);
        }
    }

    private static KeyModifiers ReadHeldModifiers()
    {
        KeyModifiers held = KeyModifiers.None;
        if (IsKeyDown(0x11)) held |= KeyModifiers.Control;
        if (IsKeyDown(0x10)) held |= KeyModifiers.Shift;
        if (IsKeyDown(0x12)) held |= KeyModifiers.Alt;
        if (IsKeyDown(0x5B) || IsKeyDown(0x5C)) held |= KeyModifiers.Meta;
        return held;
    }

    internal static List<ushort> UnreleasedKeys(IReadOnlyList<(ushort Code, bool Up)> events, int sent)
    {
        var held = new List<ushort>();
        foreach (var (vk, up) in events.Take((int)sent))
        {
            if (up) held.Remove(vk);
            else held.Add(vk);
        }
        return held;
    }

    internal static List<Exception> ReleaseModifiers(IReadOnlyList<ushort> held, Action<ushort> release)
    {
        var errors = new List<Exception>();
        for (int i = held.Count - 1; i >= 0; i--)
        {
            try { release(held[i]); }
            catch (Exception ex) { errors.Add(ex); }
        }
        return errors;
    }

    private static void SendPair(Input down, Input up)
    {
        uint sent = SendInput(2, [down, up], Marshal.SizeOf<Input>());
        if (sent == 2) return;
        int error = Marshal.GetLastWin32Error();
        if (sent == 1)
        {
            try { SendOne(up); }
            catch (Exception cleanup)
            {
                inputStateUncertain = true;
                throw new AggregateException("Input dispatch and recovery release failed. Desktop input state may be modified.",
                    new Win32Exception(error, "Windows accepted only the first input event."), cleanup);
            }
        }
        throw new Win32Exception(error, "Windows did not accept the input. The target may have higher privileges.");
    }

    private static void SendOne(Input input)
    {
        if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 1) throw new Win32Exception();
    }

    internal static int NormalizeCoordinate(int value, int origin, int size) =>
        (int)Math.Clamp(((long)value - origin) * 65536 / size + 32768 / size, 0, 65535);
    internal static uint ExtendedFlag(ushort code) => code is >= 0x21 and <= 0x28 or 0x2E or 0x5B ? 1u : 0u;
    private static Input Mouse(uint flags, int x, int y) => new() { Type = 0, Data = new Union { Mouse = new MouseInput { X = x, Y = y, Flags = flags } } };
    private static Input Key(ushort vk, uint flags, ushort scan = 0)
    {
        if ((flags & 1) != 0 && vk != 0)
        {
            scan = checked((ushort)MapVirtualKeyW(vk, 0));
            if (scan == 0) throw new Win32Exception("Could not map the extended key to a scan code.");
            vk = 0;
            flags |= 8; // KEYEVENTF_SCANCODE
        }
        return new() { Type = 1, Data = new Union { Keyboard = new KeyboardInput { VirtualKey = vk, Scan = scan, Flags = flags } } };
    }

    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public Union Data; }
    [StructLayout(LayoutKind.Explicit)] private struct Union
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput
    {
        public int X, Y; public uint MouseData, Flags, Time; public UIntPtr ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput
    {
        public ushort VirtualKey, Scan; public uint Flags, Time; public UIntPtr ExtraInfo;
    }
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
