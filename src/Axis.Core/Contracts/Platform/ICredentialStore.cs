namespace Axis.Core.Contracts.Platform;

public interface ICredentialStore : IPlatformCapability
{
    Task SetSecretAsync(string key, string value, CancellationToken cancellationToken);
    Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken);
    Task<bool> DeleteSecretAsync(string key, CancellationToken cancellationToken);
}
