namespace Axis.Core.Contracts.Platform;

/// <summary>
/// Creates the directories that hold Axis user data so that only the current user can open them. The way access is
/// restricted depends on the OS, so each platform project implements this; Axis.Core only calls it.
/// </summary>
public interface IPrivateDirectory
{
    /// <summary>
    /// Creates <paramref name="path"/> (and any missing parents) if needed and restricts it to the current user,
    /// tightening an existing directory that is more open. Throws <see cref="UnauthorizedAccessException"/> when the
    /// restriction cannot be applied, so Axis never stores data in a directory other users can read.
    /// </summary>
    void Ensure(string path);
}
