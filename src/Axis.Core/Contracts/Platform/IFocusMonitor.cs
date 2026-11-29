namespace Axis.Core.Contracts.Platform;

public sealed record FocusedWindowInfo(
    string ApplicationName,
    string WindowTitle,
    int ProcessId,
    DateTimeOffset ObservedUtc);

public interface IFocusMonitor : IPlatformCapability
{
    Task<FocusedWindowInfo?> GetActiveWindowAsync(CancellationToken cancellationToken);
}
