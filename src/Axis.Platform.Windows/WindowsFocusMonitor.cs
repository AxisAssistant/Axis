using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.Windows;

/// <summary>Reads one foreground-window snapshot when explicitly requested.</summary>
/// <remarks>
/// Window titles are external, untrusted data. Consumers must keep this capability on-demand and route
/// any use through an ITool and ExecutionGateway; this class does not poll or retain observations.
/// </remarks>
public sealed class WindowsFocusMonitor : IFocusMonitor
{
    private const int MaximumWindowTitleLength = 1024;

    public string CapabilityName => "focus_monitor";

    public PlatformCapabilityAvailability GetAvailability() => OperatingSystem.IsWindows()
        ? PlatformCapabilityAvailability.Available()
        : PlatformCapabilityAvailability.Unavailable("Foreground-window information is only available on Windows.");

    public Task<FocusedWindowInfo?> GetActiveWindowAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(GetAvailability().Reason);

        var windowHandle = GetForegroundWindow();
        if (windowHandle == IntPtr.Zero)
            return Task.FromResult<FocusedWindowInfo?>(null);

        var windowThreadId = GetWindowThreadProcessId(windowHandle, out var processId);
        if (windowThreadId == 0 || processId == 0 || processId > int.MaxValue)
            return Task.FromResult<FocusedWindowInfo?>(null);

        var windowTitle = ReadWindowTitle(windowHandle);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var process = Process.GetProcessById((int)processId);
            var applicationName = process.ProcessName;
            if (string.IsNullOrWhiteSpace(applicationName) || GetForegroundWindow() != windowHandle)
                return Task.FromResult<FocusedWindowInfo?>(null);

            var snapshot = new FocusedWindowInfo(
                applicationName,
                windowTitle,
                (int)processId,
                DateTimeOffset.UtcNow);
            return Task.FromResult<FocusedWindowInfo?>(snapshot);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // The foreground process can exit or become inaccessible while its HWND is being inspected.
            return Task.FromResult<FocusedWindowInfo?>(null);
        }
    }

    private static string ReadWindowTitle(IntPtr windowHandle)
    {
        var text = new StringBuilder(MaximumWindowTitleLength + 1);
        _ = GetWindowTextW(windowHandle, text, text.Capacity);
        return text.ToString();
    }

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr windowHandle, out uint processId);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(IntPtr windowHandle, StringBuilder windowText, int maximumCount);
}
