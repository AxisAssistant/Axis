using Axis.Core.Contracts.Platform;

namespace Axis.Platform.Windows;

/// <summary>
/// Creates Axis data directories on Windows. The directory inherits the ACL of its parent; the default data
/// directory lives under %LOCALAPPDATA%, which Windows already restricts to the user, SYSTEM and administrators.
/// </summary>
public sealed class WindowsPrivateDirectory : IPrivateDirectory
{
    public void Ensure(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Directory.CreateDirectory(path);
    }
}
