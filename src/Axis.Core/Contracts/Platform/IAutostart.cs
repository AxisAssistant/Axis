namespace Axis.Core.Contracts.Platform;

public interface IAutostart : IPlatformCapability
{
    Task<bool> IsEnabledAsync(CancellationToken cancellationToken);
    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken);
}
