using System.Buffers.Binary;
using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.Windows;

public sealed class WindowsScreenCapture : IScreenCapture
{
    public string CapabilityName => "screen_capture";
    public PlatformCapabilityAvailability GetAvailability() => OperatingSystem.IsWindows()
        ? PlatformCapabilityAvailability.Available()
        : PlatformCapabilityAvailability.Unavailable("Screen capture requires Windows.");

    public Task<ScreenCaptureResult> CaptureScreenAsync(ScreenRegion? region, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var dpi = WindowsDpiScope.Enter();
        // Virtual desktop coordinates include monitors to the left or above the primary display.
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
        int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        var area = region ?? new ScreenRegion(left, top, width, height);
        if (area.Width <= 0 || area.Height <= 0 || (long)area.Width * area.Height > 33_177_600 ||
            area.X < left || area.Y < top || (long)area.X + area.Width > (long)left + width ||
            (long)area.Y + area.Height > (long)top + height)
            throw new ArgumentOutOfRangeException(nameof(region), "Capture must be within the virtual desktop and at most 33 megapixels.");

        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw new Win32Exception();
        IntPtr memory = IntPtr.Zero, bitmap = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            memory = CreateCompatibleDC(screen);
            if (memory == IntPtr.Zero) throw new Win32Exception();
            bitmap = CreateCompatibleBitmap(screen, area.Width, area.Height);
            if (bitmap == IntPtr.Zero) throw new Win32Exception();
            previous = SelectObject(memory, bitmap);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1)) throw new Win32Exception();
            if (!BitBlt(memory, 0, 0, area.Width, area.Height, screen, area.X, area.Y, 0x00CC0020 | 0x40000000))
                throw new Win32Exception();
            SelectObject(memory, previous);
            previous = IntPtr.Zero;
            var info = new BitmapInfo { Header = new BitmapHeader {
                Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = area.Width, Height = -area.Height,
                Planes = 1, BitCount = 32, Compression = 0
            }};
            byte[] pixels = new byte[checked(area.Width * area.Height * 4)];
            if (GetDIBits(memory, bitmap, 0, (uint)area.Height, pixels, ref info, 0) != area.Height)
                throw new Win32Exception();
            cancellationToken.ThrowIfCancellationRequested();
            var captured = DateTimeOffset.UtcNow;
            byte[] png = EncodePng(pixels, area.Width, area.Height, cancellationToken);
            return Task.FromResult(new ScreenCaptureResult(png, "image/png", area.Width, area.Height, captured));
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(memory, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memory != IntPtr.Zero) DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static byte[] EncodePng(byte[] pixels, int width, int height, CancellationToken token)
    {
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, true))
        {
            byte[] row = new byte[checked(width * 3 + 1)];
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < width; x++)
                {
                    int source = (y * width + x) * 4, dest = 1 + x * 3;
                    row[dest] = pixels[source + 2]; row[dest + 1] = pixels[source + 1]; row[dest + 2] = pixels[source];
                }
                z.Write(row);
            }
        }
        using var output = new MemoryStream();
        output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), height);
        header[8] = 8; header[9] = 2;
        WriteChunk(output, "IHDR", header, token);
        WriteChunk(output, "IDAT", compressed.GetBuffer().AsSpan(0, checked((int)compressed.Length)), token);
        WriteChunk(output, "IEND", [], token);
        return output.ToArray();
    }

    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < table.Length; n++)
        {
            uint crc = n;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0);
            table[n] = crc;
        }
        return table;
    }

    private static void WriteChunk(Stream output, string type, ReadOnlySpan<byte> data, CancellationToken token)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length); output.Write(number);
        byte[] name = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(name); output.Write(data);
        uint crc = uint.MaxValue;
        foreach (byte b in name) crc = (crc >> 8) ^ CrcTable[(crc ^ b) & 255];
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            crc = (crc >> 8) ^ CrcTable[(crc ^ data[i]) & 255];
        }
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc); output.Write(number);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, BitCount;
        public uint Compression, SizeImage; public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo { public BitmapHeader Header; public uint Colors; }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr source, int sx, int sy, uint rop);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, [Out] byte[] bits, ref BitmapInfo info, uint usage);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(IntPtr dc);
}
