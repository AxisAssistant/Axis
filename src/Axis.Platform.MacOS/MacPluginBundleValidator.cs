using System.Diagnostics;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Axis.Core.Contracts.Plugins;

namespace Axis.Platform.MacOS;

internal sealed record MacPluginBundle(string BundlePath, string ExecutablePath, string BundleIdentifier, string DataDirectory);

/// <summary>Validates the signed App Sandbox boundary before any plugin process is started.</summary>
internal static class MacPluginBundleValidator
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    public static string ExpectedBundleIdentifier(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        var digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(pluginId));
        // Keep the bundle identifier short enough for a private Unix-domain socket in its container.
        return "com.axis.plugin." + Convert.ToHexString(digest.AsSpan(0, 16)).ToLowerInvariant();
    }

    public static async Task<MacPluginBundle> ValidateAsync(string executablePath, string pluginId, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("macOS plugin bundles can be validated only on macOS.");
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (!Path.IsPathFullyQualified(executablePath))
            throw new UnauthorizedAccessException("A macOS plugin executable must use an absolute path inside its signed application bundle.");

        var fullExecutablePath = Path.GetFullPath(executablePath);
        var marker = ".app" + Path.DirectorySeparatorChar + "Contents" + Path.DirectorySeparatorChar + "MacOS" + Path.DirectorySeparatorChar;
        var markerIndex = fullExecutablePath.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0 || markerIndex + marker.Length >= fullExecutablePath.Length ||
            fullExecutablePath[(markerIndex + marker.Length)..].Contains(Path.DirectorySeparatorChar))
            throw new UnauthorizedAccessException("macOS MCP plugins must be executable bundles with the program under Contents/MacOS.");

        var bundlePath = fullExecutablePath[..(markerIndex + 4)];
        EnsureNoSymbolicLinks(bundlePath);
        EnsureNoSymbolicLinks(Path.GetDirectoryName(fullExecutablePath)!);
        EnsureRegularFile(fullExecutablePath);
        var infoPath = Path.Combine(bundlePath, "Contents", "Info.plist");
        EnsureRegularFile(infoPath);

        var expectedIdentifier = ExpectedBundleIdentifier(pluginId);
        await RunCodesignAsync(["--verify", "--deep", "--strict", "--verbose=2", bundlePath], cancellationToken).ConfigureAwait(false);
        var details = await RunCodesignAsync(["--display", "--verbose=4", "--entitlements", ":-", "--xml", bundlePath], cancellationToken).ConfigureAwait(false);
        var identifier = ReadField(details.Output + "\n" + details.Error, "Identifier=");
        if (!string.Equals(identifier, expectedIdentifier, StringComparison.Ordinal))
            throw new UnauthorizedAccessException($"The signed macOS plugin bundle identifier must be '{expectedIdentifier}'.");

        var executableName = await ReadBundleExecutableAsync(infoPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(executableName, Path.GetFileName(fullExecutablePath), StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The plugin command must match CFBundleExecutable in its signed application bundle.");

        ValidateSandboxEntitlements(details.Output + "\n" + details.Error);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var containerRoot = Path.Combine(home, "Library", "Containers");
        EnsureSafeDirectory(containerRoot);
        var dataDirectory = Path.Combine(containerRoot, expectedIdentifier, "Data");
        EnsureSafeDirectory(dataDirectory);
        var temporaryDirectory = Path.Combine(dataDirectory, "tmp");
        EnsureSafeDirectory(temporaryDirectory);
        if (OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(Path.GetDirectoryName(dataDirectory)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(dataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(temporaryDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return new MacPluginBundle(bundlePath, fullExecutablePath, expectedIdentifier, dataDirectory);
    }

    private static async Task<string> ReadBundleExecutableAsync(string infoPath, CancellationToken cancellationToken)
    {
        var result = await RunProcessAsync("/usr/libexec/PlistBuddy", ["-c", "Print :CFBundleExecutable", infoPath], cancellationToken).ConfigureAwait(false);
        var executableName = result.Output.Trim();
        if (string.IsNullOrWhiteSpace(executableName) || executableName != Path.GetFileName(executableName))
            throw new UnauthorizedAccessException("The plugin Info.plist has an invalid CFBundleExecutable value.");
        return executableName;
    }

    private static void ValidateSandboxEntitlements(string output)
    {
        var start = output.IndexOf("<plist", StringComparison.Ordinal);
        if (start < 0)
            throw new UnauthorizedAccessException("The plugin code signature has no readable entitlement list.");
        var end = output.IndexOf("</plist>", start, StringComparison.Ordinal);
        if (end < 0) throw new UnauthorizedAccessException("The plugin code signature has no readable entitlement list.");
        end += "</plist>".Length;
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 64 * 1024 };
        using var stringReader = new StringReader(output[start..end]);
        using var xmlReader = XmlReader.Create(stringReader, settings);
        var document = XDocument.Load(xmlReader);
        var dict = document.Root?.Element("dict") ?? throw new UnauthorizedAccessException("The plugin entitlement document is invalid.");
        var entries = dict.Elements().ToArray();
        if (entries.Length % 2 != 0)
            throw new UnauthorizedAccessException("The plugin entitlement document is malformed.");
        var entitlements = new Dictionary<string, XElement>(StringComparer.Ordinal);
        for (var index = 0; index < entries.Length; index += 2)
        {
            if (entries[index].Name != "key" || !entitlements.TryAdd(entries[index].Value, entries[index + 1]))
                throw new UnauthorizedAccessException("The plugin entitlement document contains invalid or duplicate keys.");
        }

        foreach (var (key, value) in entitlements)
        {
            switch (key)
            {
                case "com.apple.security.app-sandbox" when value.Name == "true":
                case "com.apple.security.cs.allow-jit" when value.Name == "true":
                    break;
                case "com.apple.application-identifier" when value.Name == "string":
                case "com.apple.developer.team-identifier" when value.Name == "string":
                    break;
                default:
                    throw new UnauthorizedAccessException($"The plugin bundle requests unsupported or excessive entitlement '{key}'.");
            }
        }
        if (!entitlements.TryGetValue("com.apple.security.app-sandbox", out var sandbox) || sandbox.Name != "true")
            throw new UnauthorizedAccessException("The signed plugin bundle must enable the macOS App Sandbox.");
    }

    private static string ReadField(string output, string prefix) => output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Trim())
        .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..].Trim() ?? string.Empty;

    private static async Task<(string Output, string Error)> RunCodesignAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await RunProcessAsync("/usr/bin/codesign", arguments, cancellationToken).ConfigureAwait(false);
        return (result.Output, result.Error);
    }

    private static async Task<(string Output, string Error)> RunProcessAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo(fileName) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        if (!process.Start()) throw new IOException($"Could not start '{fileName}'.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new UnauthorizedAccessException($"macOS code-signature validation failed for '{arguments.LastOrDefault()}': {Bound(error + output)}");
        return (output, error);
    }

    private static string Bound(string text) => text.Length <= 2048 ? text.Trim() : text[..2048].Trim();

    private static void EnsureRegularFile(string path)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new UnauthorizedAccessException("The macOS plugin bundle contains a missing, linked, or non-regular file.");
    }

    internal static void EnsureNoSymbolicLinks(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var current = Path.GetPathRoot(fullPath)!;
        foreach (var segment in fullPath[Path.GetPathRoot(fullPath)!.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current)) throw new DirectoryNotFoundException("A plugin bundle directory does not exist.");
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Symbolic links are not allowed in macOS plugin bundle paths.");
        }
    }

    private static void EnsureSafeDirectory(string path)
    {
        Directory.CreateDirectory(path);
        EnsureNoSymbolicLinks(path);
    }
}
