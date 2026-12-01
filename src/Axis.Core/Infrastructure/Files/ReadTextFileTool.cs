using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Axis.Core.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Axis.Core.Infrastructure.Files;

/// <summary>Read-only UTF-8 text file access restricted to explicitly configured roots.</summary>
public sealed class ReadTextFileTool : ITool
{
    private const int MaxBytes = 256 * 1024;
    private readonly string[] _roots;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    public ReadTextFileTool(IEnumerable<string> allowedRoots)
    {
        _roots = allowedRoots.Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))).Distinct(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
        if (_roots.Length == 0)
            throw new ArgumentException("At least one file root must be configured.", nameof(allowedRoots));
        if (_roots.Any(root => !Directory.Exists(root)))
            throw new DirectoryNotFoundException("Every configured file root must be an existing directory.");

        Definition = new ToolDefinition(
            "read_text_file",
            "Read a UTF-8 text file under a configured root. Relative paths use the first configured root. When the user asks about a named file, README, or repository documentation, call this tool with that relative path before answering; do not ask which project when the current working directory is the repository root.",
            new ToolInputSchema(
                new Dictionary<string, ToolValueType> { ["path"] = ToolValueType.String },
                new HashSet<string>(["path"], StringComparer.Ordinal)),
            ToolRisk.ReadOnly);
    }

    public ToolDefinition Definition { get; }

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var requestedPath = arguments.GetProperty("path").GetString();
        if (string.IsNullOrWhiteSpace(requestedPath))
            return ToolResult.Failure("invalid_path", "The file path is empty.");

        string candidate;
        try
        {
            candidate = Path.IsPathRooted(requestedPath)
                ? Path.GetFullPath(requestedPath)
                : Path.GetFullPath(requestedPath, _roots[0]);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ToolResult.Failure("invalid_path", "The file path is invalid.");
        }

        var root = _roots.FirstOrDefault(allowed => IsWithin(allowed, candidate));
        if (root is null)
            return ToolResult.Failure("path_not_allowed", "The requested file is outside configured read roots.");
        if (HasReparsePoint(root, candidate))
            return ToolResult.Failure("reparse_point_denied", "Symbolic links and junctions are not followed by this tool.");

        try
        {
            if (!TryOpenRegularFile(candidate, out var stream, out var openError))
                return openError!;

            await using (stream!)
            {
                if (!stream!.CanSeek)
                    return ToolResult.Failure("not_regular_file", "Only regular files can be read by this tool.");
                if (stream.Length > MaxBytes)
                    return ToolResult.Failure("file_too_large", $"Files larger than {MaxBytes} bytes are not read.");

                var bytes = new byte[MaxBytes + 1];
                var count = 0;
                while (count < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(count, bytes.Length - count), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                        break;
                    count += read;
                }
                if (count > MaxBytes)
                    return ToolResult.Failure("file_too_large", $"Files larger than {MaxBytes} bytes are not read.");

                try
                {
                    var contents = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                        .GetString(bytes, 0, count);
                    return ToolResult.Success($"File: {candidate}\n{contents}");
                }
                catch (DecoderFallbackException)
                {
                    return ToolResult.Failure("unsupported_encoding", "The file is not valid UTF-8 text.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            return ToolResult.Failure("file_not_found", "The requested file does not exist or is not a file.");
        }
        catch (DirectoryNotFoundException)
        {
            return ToolResult.Failure("file_not_found", "The requested file does not exist or is not a file.");
        }
        catch (IOException)
        {
            return ToolResult.Failure("read_failed", "The file could not be read.");
        }
        catch (UnauthorizedAccessException)
        {
            return ToolResult.Failure("access_denied", "The process does not have access to this file.");
        }
    }

    private static bool IsWithin(string root, string candidate)
    {
        if (string.Equals(root, candidate, PathComparison))
            return true;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, PathComparison);
    }

    internal static bool TryOpenRegularFile(string path, out FileStream? stream, out ToolResult? error)
    {
        stream = null;
        error = null;

        if (OperatingSystem.IsWindows())
            return TryOpenRegularFileWindows(path, out stream, out error);
        if (OperatingSystem.IsMacOS())
            return TryOpenRegularFileMacOs(path, out stream, out error);
        if (OperatingSystem.IsLinux())
            return TryOpenRegularFileLinux(path, out stream, out error);

        error = ToolResult.Failure("not_regular_file", "Safe regular-file verification is not supported on this OS.");
        return false;
    }

    private static bool TryOpenRegularFileWindows(string path, out FileStream? stream, out ToolResult? error)
    {
        stream = null;
        error = null;

        if (Directory.Exists(path))
        {
            error = ToolResult.Failure("not_regular_file", "Only regular files can be read by this tool.");
            return false;
        }

        SafeFileHandle? handle = null;
        try
        {
            handle = File.OpenHandle(
                path, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            // Verify on the opened handle itself that it is a regular disk file (not a pipe, device, directory, or reparse point).
            const uint fileTypeDisk = 1;
            var attributes = File.GetAttributes(handle);
            if (GetFileType(handle) != fileTypeDisk ||
                (attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
            {
                handle.Dispose();
                error = ToolResult.Failure("not_regular_file", "Only regular files can be read by this tool.");
                return false;
            }

            stream = new FileStream(handle, FileAccess.Read, 16 * 1024, isAsync: true);
            handle = null;
            return true;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static bool TryOpenRegularFileMacOs(string path, out FileStream? stream, out ToolResult? error)
    {
        // macOS (Darwin): O_RDONLY=0, O_NONBLOCK=0x4, O_NOFOLLOW=0x100
        const int flags = 0x0004 | 0x0100;
        const int eloop = 62;
        return TryOpenRegularFileUnix(path, flags, eloop, IsMacOsRegularFileDescriptor, out stream, out error);
    }

    private static bool TryOpenRegularFileLinux(string path, out FileStream? stream, out ToolResult? error)
    {
        // Linux: O_RDONLY=0, O_NONBLOCK=0x800; O_NOFOLLOW=0x10000 on Arm64, 0x20000 on x64
        var oNoFollow = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x10000 : 0x20000;
        var flags = 0x0800 | oNoFollow;
        const int eloop = 40;
        return TryOpenRegularFileUnix(path, flags, eloop, IsLinuxRegularFileDescriptor, out stream, out error);
    }

    private static bool TryOpenRegularFileUnix(
        string path,
        int openFlags,
        int eloopErrno,
        Func<int, bool> isRegularFileDescriptor,
        out FileStream? stream,
        out ToolResult? error)
    {
        stream = null;
        error = null;

        var fd = UnixOpen(path, openFlags);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            error = errno switch
            {
                2 => ToolResult.Failure("file_not_found", "The requested file does not exist or is not a file."),
                1 or 13 => ToolResult.Failure("access_denied", "The process does not have access to this file."),
                21 => ToolResult.Failure("not_regular_file", "Only regular files can be read by this tool."),
                _ when errno == eloopErrno => ToolResult.Failure("reparse_point_denied", "Symbolic links and junctions are not followed by this tool."),
                _ => ToolResult.Failure("read_failed", "The file could not be read.")
            };
            return false;
        }

        SafeFileHandle? handle = null;
        try
        {
            handle = new SafeFileHandle((nint)fd, ownsHandle: true);
            if (!isRegularFileDescriptor(fd))
            {
                handle.Dispose();
                error = ToolResult.Failure("not_regular_file", "Only regular files can be read by this tool.");
                return false;
            }

            stream = new FileStream(handle, FileAccess.Read, 16 * 1024, isAsync: false);
            handle = null;
            return true;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static bool IsMacOsRegularFileDescriptor(int fd)
    {
        // macOS struct stat is 144 bytes; st_mode (uint16) is at byte offset 4 on both Arm64 and x64.
        Span<byte> statBuffer = stackalloc byte[144];
        var status = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? MacOsFstatInode64(fd, ref MemoryMarshal.GetReference(statBuffer))
            : UnixFstat(fd, ref MemoryMarshal.GetReference(statBuffer));
        if (status != 0)
            return false;
        var mode = MemoryMarshal.Read<ushort>(statBuffer[4..]);
        return (mode & 0xF000) == 0x8000;
    }

    private static bool IsLinuxRegularFileDescriptor(int fd)
    {
        // Linux struct stat: st_mode (uint32) is at offset 24 on x64 and offset 16 on Arm64.
        Span<byte> statBuffer = stackalloc byte[256];
        if (UnixFstat(fd, ref MemoryMarshal.GetReference(statBuffer)) != 0)
            return false;
        var offset = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 16 : 24;
        var mode = MemoryMarshal.Read<uint>(statBuffer[offset..]);
        return (mode & 0xF000) == 0x8000;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle hFile);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int UnixOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int UnixFstat(int fd, ref byte statBuffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int MacOsFstatInode64(int fd, ref byte statBuffer);

    private static bool HasReparsePoint(string root, string candidate)
    {
        var current = root;
        if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            return true;

        var relative = Path.GetRelativePath(root, candidate);
        if (relative == ".")
            return false;
        foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!File.Exists(current) && !Directory.Exists(current))
                return false;
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                return true;
        }
        return false;
    }
}
