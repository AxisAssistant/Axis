using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.Windows;

public sealed class WindowsInputController : IInputController
{
    public string CapabilityName => "input_controller";
    public PlatformCapabilityAvailability GetAvailability() => OperatingSystem.IsWindows()
        ? PlatformCapabilityAvailability.Available()
        : PlatformCapabilityAvailability.Unavailable("Input control requires Windows.");

    private static void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    }

    public Task MovePointerAsync(int x, int y, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        if (!SetCursorPos(x, y)) throw new Win32Exception();
        return Task.CompletedTask;
    }

    public Task ClickAsync(int x, int y, MouseButton button, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        (uint down, uint up) = button switch
        {
            MouseButton.Left => (2u, 4u),
            MouseButton.Right => (8u, 16u),
            MouseButton.Middle => (32u, 64u),
            _ => throw new ArgumentOutOfRangeException(nameof(button))
        };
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
        return Task.CompletedTask;
    }

    public Task TypeTextAsync(string text, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 16384) throw new ArgumentOutOfRangeException(nameof(text));
        for (int i = 0; i < text.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            char c = text[i];
            if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                SendPair(Key(0x0D, 0), Key(0x0D, 2));
                continue;
            }
            SendPair(Key(0, 4, c), Key(0, 6, c));
        }
        return Task.CompletedTask;
    }

    public Task PressKeyAsync(string key, KeyModifiers modifiers, CancellationToken cancellationToken)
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
            _ when key.Length is 2 or 3 && (key[0] is 'F' or 'f') && int.TryParse(key[1..], out int n) && n is >= 1 and <= 12 => (ushort)(0x6F + n),
            _ => throw new ArgumentException("Unsupported key name.", nameof(key))
        };
        var held = new List<ushort>();
        Exception? failure = null;
        try
        {
            foreach (var (flag, vk) in new (KeyModifiers, ushort)[] {
                (KeyModifiers.Control, 0x11), (KeyModifiers.Shift, 0x10),
                (KeyModifiers.Alt, 0x12), (KeyModifiers.Meta, 0x5B) })
            {
                if ((modifiers & flag) == 0) continue;
                SendOne(Key(vk, ExtendedFlag(vk))); held.Add(vk);
            }
            uint extended = ExtendedFlag(code);
            SendPair(Key(code, extended), Key(code, extended | 2));
        }
        catch (Exception ex) { failure = ex; }
        var cleanup = ReleaseModifiers(held, vk => SendOne(Key(vk, ExtendedFlag(vk) | 2)));
        if (cleanup.Count != 0)
        {
            if (failure is not null) cleanup.Insert(0, failure);
            throw new AggregateException("A modifier release failed. Desktop input state may be modified.", cleanup);
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        return Task.CompletedTask;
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
    [DllImport("user32.dll", ExactSpelling = true)] private static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
