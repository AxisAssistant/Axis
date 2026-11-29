namespace Axis.Core.Contracts.Platform;

public sealed record UiElementInfo(
    string Id,
    string Name,
    string Role,
    bool IsEnabled,
    ScreenRegion? Bounds = null);

public interface IUiAutomation : IPlatformCapability
{
    Task<IReadOnlyList<UiElementInfo>> GetFocusedWindowElementsAsync(CancellationToken cancellationToken);
    Task<bool> InvokeElementAsync(string elementId, CancellationToken cancellationToken);
}
