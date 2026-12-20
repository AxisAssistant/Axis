using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.MacOS;

/// <summary>Captures a single frame using ScreenCaptureKit on macOS 15.2 or later.</summary>
public sealed class MacOsScreenCapture : IScreenCapture
{
    private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ImageIO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string SystemLibrary = "/usr/lib/libSystem.B.dylib";
    private const long MaxPixels = 33_177_600;
    public string CapabilityName => "screen_capture";

    public PlatformCapabilityAvailability GetAvailability()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(15, 2))
            return PlatformCapabilityAvailability.Unavailable("ScreenCaptureKit region capture requires macOS 15.2 or later.");
        return CGPreflightScreenCaptureAccess() ? PlatformCapabilityAvailability.Available()
            : PlatformCapabilityAvailability.PermissionRequired("Grant Screen Recording permission to the Axis host.");
    }

    public async Task<ScreenCaptureResult> CaptureScreenAsync(ScreenRegion? region, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOSVersionAtLeast(15, 2)) throw new PlatformNotSupportedException();
        if (!CGPreflightScreenCaptureAccess()) throw new UnauthorizedAccessException("macOS Screen Recording permission is required.");
        Rect bounds = DesktopBounds();
        Rect area = region is null ? bounds : new(region.X, region.Y, region.Width, region.Height);
        if (area.Width <= 0 || area.Height <= 0 || area.Width * area.Height > MaxPixels ||
            area.X < bounds.X || area.Y < bounds.Y || area.X + area.Width > bounds.X + bounds.Width ||
            area.Y + area.Height > bounds.Y + bounds.Height)
            throw new ArgumentOutOfRangeException(nameof(region), "Capture must be within the virtual desktop and at most 33 megapixels.");

        // Keep the framework loaded while Objective-C can still call the completion block.
        _ = ScreenCaptureFramework.Handle;
        nint manager = objc_getClass("SCScreenshotManager");
        if (manager == 0) throw new PlatformNotSupportedException("ScreenCaptureKit is unavailable.");
        var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        GCHandle handle = GCHandle.Alloc(new CaptureRequest(completion, (int)area.Width, (int)area.Height));
        nint block = 0;
        try
        {
            block = Blocks.Create(GCHandle.ToIntPtr(handle));
            cancellationToken.ThrowIfCancellationRequested();
            objc_msgSend(manager, sel_registerName("captureImageInRect:completionHandler:"), area, block);
            // The callback owns the GCHandle after the message is sent.
            handle = default;
        }
        finally
        {
            if (block != 0) _Block_release(block);
            if (handle.IsAllocated) handle.Free();
        }
        return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Rect DesktopBounds()
    {
        uint[] displays = new uint[64];
        if (CGGetActiveDisplayList((uint)displays.Length, displays, out uint count) != 0 || count == 0)
            throw new InvalidOperationException("No active displays.");
        double left = double.PositiveInfinity, top = double.PositiveInfinity;
        double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            Rect r = CGDisplayBounds(displays[i]);
            left = Math.Min(left, r.X); top = Math.Min(top, r.Y);
            right = Math.Max(right, r.X + r.Width); bottom = Math.Max(bottom, r.Y + r.Height);
        }
        return new(left, top, right - left, bottom - top);
    }

    private sealed record CaptureRequest(TaskCompletionSource<ScreenCaptureResult> Completion, int Width, int Height);

    private static void OnCapture(nint block, nint image, nint error)
    {
        GCHandle handle = GCHandle.FromIntPtr(Marshal.PtrToStructure<Block>(block).Context);
        var request = (CaptureRequest)handle.Target!;
        var completion = request.Completion;
        try
        {
            if (image == 0) throw new IOException("ScreenCaptureKit could not capture the screen.");
            nuint width = CGImageGetWidth(image), height = CGImageGetHeight(image);
            if (width == 0 || height == 0 || (double)width * height > MaxPixels * 4)
                throw new InvalidDataException("Captured image exceeds the supported size.");
            // Return one image pixel per desktop point, matching input coordinates.
            nint color = CGColorSpaceCreateDeviceRGB(), context = 0, scaled = 0;
            nint data = CFDataCreateMutable(0, 0), type = 0, destination = 0;
            try
            {
                if (color == 0) throw new OutOfMemoryException();
                context = CGBitmapContextCreate(0, (nuint)request.Width, (nuint)request.Height, 8,
                    (nuint)checked(request.Width * 4), color, 1);
                if (context == 0) throw new IOException("Could not create screenshot bitmap.");
                CGContextDrawImage(context, new Rect(0, 0, request.Width, request.Height), image);
                scaled = CGBitmapContextCreateImage(context);
                if (scaled == 0) throw new IOException("Could not scale screenshot.");
                if (data == 0) throw new OutOfMemoryException();
                type = CFStringCreateWithCString(0, "public.png", 0x08000100);
                if (type == 0) throw new OutOfMemoryException();
                destination = CGImageDestinationCreateWithData(data, type, 1, 0);
                if (destination == 0) throw new IOException("Could not create PNG encoder.");
                CGImageDestinationAddImage(destination, scaled, 0);
                if (!CGImageDestinationFinalize(destination)) throw new IOException("PNG encoding failed.");
                nint length = CFDataGetLength(data);
                if (length <= 0 || length > 160 * 1024 * 1024) throw new InvalidDataException("Invalid PNG length.");
                byte[] bytes = new byte[(int)length];
                Marshal.Copy(CFDataGetBytePtr(data), bytes, 0, bytes.Length);
                completion.TrySetResult(new(bytes, "image/png", request.Width, request.Height, DateTimeOffset.UtcNow));
            }
            finally
            {
                if (destination != 0) CFRelease(destination);
                if (type != 0) CFRelease(type);
                if (data != 0) CFRelease(data);
                if (scaled != 0) CFRelease(scaled);
                if (context != 0) CFRelease(context);
                if (color != 0) CFRelease(color);
            }
        }
        catch (Exception ex) { completion.TrySetException(ex); }
        finally { handle.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rect(double X, double Y, double Width, double Height);

    // Objective-C blocks carry the managed completion handle until the callback runs.
    // The framework copies the block for its asynchronous operation.
    [StructLayout(LayoutKind.Sequential)]
    private struct Block
    {
        public nint Isa;
        public int Flags, Reserved;
        public nint Invoke, Descriptor, Context;
    }

    private static class ScreenCaptureFramework
    {
        public static readonly nint Handle = NativeLibrary.Load("/System/Library/Frameworks/ScreenCaptureKit.framework/ScreenCaptureKit");
    }

    private static class Blocks
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void InvokeBlock(nint block, nint image, nint error);
        private static readonly InvokeBlock Callback = OnCapture;
        private static readonly nint Descriptor = MakeDescriptor();
        private static readonly nint StackClass = NativeLibrary.GetExport(NativeLibrary.Load(SystemLibrary), "_NSConcreteStackBlock");
        private static nint MakeDescriptor()
        {
            nint descriptor = Marshal.AllocHGlobal(2 * IntPtr.Size);
            Marshal.WriteIntPtr(descriptor, 0, 0);
            Marshal.WriteIntPtr(descriptor, IntPtr.Size, Marshal.SizeOf<Block>());
            return descriptor;
        }
        public static nint Create(nint context)
        {
            var block = new Block { Isa = StackClass, Invoke = Marshal.GetFunctionPointerForDelegate(Callback),
                Descriptor = Descriptor, Context = context };
            nint temporary = Marshal.AllocHGlobal(Marshal.SizeOf<Block>());
            try
            {
                Marshal.StructureToPtr(block, temporary, false);
                nint copy = _Block_copy(temporary);
                return copy != 0 ? copy : throw new OutOfMemoryException();
            }
            finally { Marshal.FreeHGlobal(temporary); }
        }
    }

    [DllImport(Graphics)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightScreenCaptureAccess();
    [DllImport(Graphics)] private static extern int CGGetActiveDisplayList(uint max, [Out] uint[] displays, out uint count);
    [DllImport(Graphics)] private static extern Rect CGDisplayBounds(uint display);
    [DllImport(Graphics)] private static extern nuint CGImageGetWidth(nint image);
    [DllImport(Graphics)] private static extern nuint CGImageGetHeight(nint image);
    [DllImport(Graphics)] private static extern nint CGColorSpaceCreateDeviceRGB();
    [DllImport(Graphics)] private static extern nint CGBitmapContextCreate(nint data, nuint width, nuint height,
        nuint bitsPerComponent, nuint bytesPerRow, nint colorSpace, uint bitmapInfo);
    [DllImport(Graphics)] private static extern void CGContextDrawImage(nint context, Rect rect, nint image);
    [DllImport(Graphics)] private static extern nint CGBitmapContextCreateImage(nint context);
    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void objc_msgSend(nint receiver, nint selector, Rect rect, nint block);
    [DllImport(SystemLibrary)] private static extern nint _Block_copy(nint block);
    [DllImport(SystemLibrary)] private static extern void _Block_release(nint block);
    [DllImport(ImageIO)] private static extern nint CGImageDestinationCreateWithData(nint data, nint type, nuint count, nint options);
    [DllImport(ImageIO)] private static extern void CGImageDestinationAddImage(nint destination, nint image, nint options);
    [DllImport(ImageIO)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGImageDestinationFinalize(nint destination);
    [DllImport(Foundation)] private static extern nint CFDataCreateMutable(nint allocator, nint capacity);
    [DllImport(Foundation)] private static extern nint CFStringCreateWithCString(nint allocator, string value, uint encoding);
    [DllImport(Foundation)] private static extern nint CFDataGetLength(nint data);
    [DllImport(Foundation)] private static extern nint CFDataGetBytePtr(nint data);
    [DllImport(Foundation)] private static extern void CFRelease(nint value);
}
