using System.Text;
using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Contracts.Platform;

namespace Axis.Core.Infrastructure.Files;

/// <summary>
/// Read-only UTF-8 text file access restricted to explicitly configured roots. Path comparison and the
/// regular-file check differ by OS, so they come from <see cref="IPlatformFileSystem"/>.
/// </summary>
public sealed class ReadTextFileTool : ITool
{
    private const int MaxBytes = 256 * 1024;
    private readonly string[] _roots;
    private readonly IPlatformFileSystem _fileSystem;
    private readonly StringComparison _pathComparison;

    public ReadTextFileTool(IEnumerable<string> allowedRoots, IPlatformFileSystem fileSystem)
    {
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _pathComparison = fileSystem.PathComparison;
        _roots = allowedRoots.Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))).Distinct(
            StringComparer.FromComparison(_pathComparison)).ToArray();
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
            var opened = _fileSystem.OpenRegularFileForRead(candidate);
            if (opened.Status != RegularFileOpenStatus.Opened)
                return OpenFailure(opened.Status);

            await using (var stream = opened.Stream!)
            {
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

    private bool IsWithin(string root, string candidate)
    {
        if (string.Equals(root, candidate, _pathComparison))
            return true;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, _pathComparison);
    }

    private static ToolResult OpenFailure(RegularFileOpenStatus status) => status switch
    {
        RegularFileOpenStatus.NotFound => ToolResult.Failure("file_not_found", "The requested file does not exist or is not a file."),
        RegularFileOpenStatus.AccessDenied => ToolResult.Failure("access_denied", "The process does not have access to this file."),
        RegularFileOpenStatus.NotRegularFile => ToolResult.Failure("not_regular_file", "Only regular files can be read by this tool."),
        RegularFileOpenStatus.LinkDenied => ToolResult.Failure("reparse_point_denied", "Symbolic links and junctions are not followed by this tool."),
        _ => ToolResult.Failure("read_failed", "The file could not be read.")
    };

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
