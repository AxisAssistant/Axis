using System.Security.Cryptography;
using System.Text;

namespace Axis.Core.Infrastructure;

/// <summary>
/// Exclusive per-data-directory process lock built on a named <see cref="Mutex"/>, which .NET implements on every
/// supported OS. Prevents two Axis instances from mutating the same task state or double-running recurring schedules.
/// </summary>
/// <remarks>
/// The mutex is visible to every session of the current user and to no other user
/// (<see cref="NamedWaitHandleOptions.CurrentUserOnly"/>), and the OS releases it when the holding process exits,
/// including on a crash. Contention is reported by <see cref="WaitHandle.WaitOne(int)"/> returning false, so no
/// OS-specific error codes are inspected. A mutex is owned by the thread that acquired it, so a dedicated thread
/// acquires and later releases it; this lets <see cref="Dispose"/> run on any thread, and lets a second
/// <see cref="TryAcquire"/> in the same process see the lock as taken.
/// </remarks>
public sealed class SingleInstanceLock : IDisposable
{
    private const string LockNamePrefix = "Axis.DataDirectory.";
    private static readonly NamedWaitHandleOptions LockOptions = new()
    {
        CurrentUserOnly = true,
        CurrentSessionOnly = false
    };

    private readonly ManualResetEventSlim _release;
    private readonly Thread _owner;
    private int _disposed;

    private SingleInstanceLock(string lockName, ManualResetEventSlim release, Thread owner)
    {
        LockName = lockName;
        _release = release;
        _owner = owner;
    }

    /// <summary>The mutex name derived from the data directory, for diagnostics.</summary>
    public string LockName { get; }

    public static bool TryAcquire(string dataDirectory, out SingleInstanceLock? instanceLock)
    {
        var lockName = CreateLockName(dataDirectory);
        var acquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var owner = new Thread(() => HoldLock(lockName, acquired, release))
        {
            IsBackground = true,
            Name = "Axis single-instance lock"
        };
        owner.Start();

        bool held;
        try
        {
            held = acquired.Task.GetAwaiter().GetResult();
        }
        catch
        {
            owner.Join();
            release.Dispose();
            throw;
        }

        if (!held)
        {
            owner.Join();
            release.Dispose();
            instanceLock = null;
            return false;
        }

        instanceLock = new SingleInstanceLock(lockName, release, owner);
        return true;
    }

    /// <summary>
    /// Maps a data directory to a mutex name. Every spelling of the same directory must give the same name, as the
    /// file lock this replaces did: relative paths, trailing separators, symbolic links and junctions, and letter
    /// case on case-insensitive file systems all resolve to the directory as it exists on disk (see
    /// <see cref="CanonicalizeDirectory"/>). The path is hashed because mutex names cannot contain path separators
    /// and have a length limit.
    /// </summary>
    internal static string CreateLockName(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var canonical = CanonicalizeDirectory(Path.GetFullPath(dataDirectory));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return LockNamePrefix + Convert.ToHexString(hash);
    }

    /// <summary>
    /// Walks <paramref name="fullPath"/> one component at a time using only .NET file-system APIs. Each existing
    /// component takes the name stored on disk (so "data" and "Data" agree where the file system ignores case) and
    /// is replaced by its final target when it is a link. Components that do not exist yet are kept as given.
    /// </summary>
    internal static string CanonicalizeDirectory(string fullPath, int depth = 0)
    {
        const int maxLinkDepth = 32;
        if (depth > maxLinkDepth)
            throw new IOException($"Too many levels of links while resolving '{fullPath}'.");

        fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        // A drive letter's case never matters; "/" is unchanged.
        var current = root.ToUpperInvariant();
        var components = fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var existing = true;
        foreach (var component in components)
        {
            var candidate = Path.Combine(current, component);
            if (!existing)
            {
                current = candidate;
                continue;
            }

            if (!Directory.Exists(candidate))
            {
                // A link whose target is missing, or a link loop, is not a directory but still has to be followed so
                // every spelling agrees; ResolveLinkTarget reports a loop as an IOException.
                if (new FileInfo(candidate).LinkTarget is null)
                {
                    existing = false;
                    current = candidate;
                    continue;
                }
            }
            else
            {
                candidate = Path.Combine(current, NameOnDisk(current, component));
            }

            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            current = target is null ? candidate : CanonicalizeDirectory(target.FullName, depth + 1);
        }

        return current;
    }

    private static string NameOnDisk(string parent, string component)
    {
        try
        {
            string? caseInsensitiveMatch = null;
            var matches = 0;
            foreach (var entry in Directory.EnumerateDirectories(parent))
            {
                var name = Path.GetFileName(entry);
                if (string.Equals(name, component, StringComparison.Ordinal))
                    return name;
                if (string.Equals(name, component, StringComparison.OrdinalIgnoreCase))
                {
                    caseInsensitiveMatch = name;
                    matches++;
                }
            }

            // The component exists (the caller checked), so a single entry differing only in case is that directory
            // on a case-insensitive file system.
            return matches == 1 ? caseInsensitiveMatch! : component;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            // A parent we cannot list (for example, another user's home on the way to a shared path) keeps the name
            // as given; the lock still works for every caller that spells the path the same way.
            return component;
        }
    }

    private static void HoldLock(string lockName, TaskCompletionSource<bool> acquired, ManualResetEventSlim release)
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(lockName, LockOptions);
        }
        catch (Exception exception)
        {
            acquired.TrySetException(exception);
            return;
        }

        using (mutex)
        {
            bool owned;
            try
            {
                owned = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                // The previous holder exited without releasing it (for example, it crashed). The lock is now ours.
                owned = true;
            }
            catch (Exception exception)
            {
                acquired.TrySetException(exception);
                return;
            }

            acquired.TrySetResult(owned);
            if (!owned)
                return;

            release.Wait();
            mutex.ReleaseMutex();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _release.Set();
        _owner.Join();
        _release.Dispose();
    }
}
