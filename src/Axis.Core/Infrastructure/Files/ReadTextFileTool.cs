using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Axis.Core.Contracts;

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
            "Read a UTF-8 text file under a configured root. Relative paths use the first configured root.",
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
        if (!File.Exists(candidate))
            return ToolResult.Failure("file_not_found", "The requested file does not exist or is not a file.");

        try
        {
            if (!IsRegularFile(candidate))
                return ToolResult.Failure("not_regular_file", "Only regular files can be read by this tool.");

            await using var stream = new FileStream(
                candidate, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!stream.CanSeek)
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
        catch (OperationCanceledException)
        {
            throw;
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

    private static bool IsRegularFile(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
            return false;

        if (OperatingSystem.IsWindows())
            return true;

        // On Unix, .NET File.GetAttributes does not distinguish FIFOs, sockets, or device nodes from regular files.
        // Use POSIX `test -f` (stat without opening) so named pipes do not block on open.
        var testExecutable = File.Exists("/bin/test") ? "/bin/test"
            : File.Exists("/usr/bin/test") ? "/usr/bin/test"
            : "test";

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = testExecutable,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add("-f");
        process.StartInfo.ArgumentList.Add(path);
        if (!process.Start())
            return false;
        if (!process.WaitForExit(5_000))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return false;
        }
        return process.ExitCode == 0;
    }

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
