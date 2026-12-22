using System.Runtime.InteropServices;

namespace Axis.Platform.MacOS;

/// <summary>A rectangle in global desktop points, laid out like CGRect.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct DisplayRect(double X, double Y, double Width, double Height);

internal static class MacOsDisplays
{
    private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    internal static DisplayRect[] Active()
    {
        uint[] ids = new uint[64];
        if (CGGetActiveDisplayList((uint)ids.Length, ids, out uint count) != 0 || count == 0)
            throw new InvalidOperationException("No active displays.");
        return ids.Take((int)count).Select(CGDisplayBounds).ToArray();
    }

    // Displays can leave gaps in their bounding rectangle. macOS moves a click in a gap to the nearest
    // display, so check each display instead of the bounding rectangle.
    internal static bool Contains(IEnumerable<DisplayRect> displays, int x, int y) =>
        displays.Any(d => x >= d.X && y >= d.Y && x < d.X + d.Width && y < d.Y + d.Height);

    [DllImport(Graphics)] private static extern int CGGetActiveDisplayList(uint max, [Out] uint[] displays, out uint count);
    [DllImport(Graphics)] private static extern DisplayRect CGDisplayBounds(uint display);
}
