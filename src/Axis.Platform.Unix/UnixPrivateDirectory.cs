using System.Runtime.Versioning;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.Unix;

/// <summary>Creates Axis data directories on macOS and Linux with owner-only permissions (0700).</summary>
[UnsupportedOSPlatform("windows")]
public sealed class UnixPrivateDirectory : IPrivateDirectory
{
    public const UnixFileMode OwnerOnlyMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public void Ensure(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(fullPath, OwnerOnlyMode);
        // CreateDirectory leaves an existing directory's mode alone, so tighten it explicitly and check the result.
        File.SetUnixFileMode(fullPath, OwnerOnlyMode);
        var actualMode = File.GetUnixFileMode(fullPath);
        if (actualMode != OwnerOnlyMode)
            throw new UnauthorizedAccessException(
                $"Axis data directory '{fullPath}' could not be restricted to owner-only permissions (0700).");
    }
}
