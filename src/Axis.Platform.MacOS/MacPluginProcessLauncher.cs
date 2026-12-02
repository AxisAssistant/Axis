using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Axis.Core.Contracts.Platform;
using Axis.Core.Contracts.Plugins;
using Axis.Core.Infrastructure.Plugins;

namespace Axis.Platform.MacOS;

/// <summary>Starts only signed, minimally-entitled macOS App Sandbox plugin bundles.</summary>
public sealed class MacPluginProcessLauncher : IBrokeredPluginProcessLauncher
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);

    public string CapabilityName => "plugin_process_sandbox";
    public PlatformCapabilityAvailability GetAvailability() => OperatingSystem.IsMacOS() && File.Exists("/usr/bin/codesign")
        ? PlatformCapabilityAvailability.Available()
        : PlatformCapabilityAvailability.Unavailable("Signed App Sandbox plugin bundles require macOS and the system code-signing tools.");

    public async Task<IPluginProcess> StartAsync(PluginManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAvailable();
        if (manifest.Launch.Transport != PluginTransportKind.Stdio)
            throw new NotSupportedException("macOS plugin bundles currently use MCP stdio transport.");
        if (manifest.Launch.WorkingDirectory is not null)
            throw new NotSupportedException("A macOS plugin cannot select a working directory outside its App Sandbox container.");

        var bundle = await MacPluginBundleValidator.ValidateAsync(manifest.Launch.Command, manifest.Id, cancellationToken).ConfigureAwait(false);
        var process = StartProcess(bundle, manifest.Launch.Arguments, manifest.Launch.EnvironmentVariables);
        if (process.HasExited)
        {
            var exitCode = process.ExitCode;
            process.Dispose();
            throw new InvalidOperationException($"The signed macOS plugin exited during launch with code {exitCode}.");
        }
        return new MacPluginProcess(process);
    }

    public async Task<IBrokeredPluginProcess> StartBuiltinMcpServerAsync(string pluginId, string serverAssemblyPath, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("The built-in MCP broker launcher is available only on macOS.");
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverAssemblyPath);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAvailable();
        var bundle = await MacPluginBundleValidator.ValidateAsync(serverAssemblyPath, pluginId, cancellationToken).ConfigureAwait(false);
        var socketPath = CreatePrivateSocketPath(bundle.DataDirectory);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        Process? process = null;
        Socket? brokerSocket = null;
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(1);

            process = StartProcess(bundle, ["--builtin-mcp-server"], new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AXIS_MCP_BROKER_SOCKET"] = socketPath,
                ["AXIS_MCP_BROKER_TOKEN"] = token
            }, allowBrokerEnvironment: true);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
            brokerSocket = await listener.AcceptAsync(timeout.Token).ConfigureAwait(false);
            if (getpeereid(brokerSocket.Handle.ToInt32(), out var peerUser, out _) != 0 || peerUser != geteuid())
                throw new UnauthorizedAccessException("The built-in MCP helper connected from an unexpected macOS user identity.");

            using var broker = new NetworkStream(brokerSocket, ownsSocket: false);
            var hello = await BuiltinMcpBrokerProtocol.ReadAsync<BuiltinMcpBrokerHello>(broker, timeout.Token).ConfigureAwait(false);
            if (hello is null || !FixedTimeEqualsUtf8(token, hello.Token))
                throw new UnauthorizedAccessException("The built-in MCP helper failed Axis broker authentication.");

            try { File.Delete(socketPath); } catch (IOException) { }
            return new MacBrokeredPluginProcess(process, brokerSocket, process.StandardInput.BaseStream,
                process.StandardOutput.BaseStream, process.StandardError.BaseStream);
        }
        catch (Exception startError)
        {
            if (brokerSocket is not null) brokerSocket.Dispose();
            string standardError = string.Empty;
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync().WaitAsync(CleanupTimeout).ConfigureAwait(false); } catch { }
                try { standardError = await process.StandardError.ReadToEndAsync().WaitAsync(CleanupTimeout).ConfigureAwait(false); } catch { }
                process.Dispose();
            }
            try { File.Delete(socketPath); } catch (IOException) { }
            if (!string.IsNullOrWhiteSpace(standardError))
                throw new InvalidOperationException($"The signed macOS MCP helper did not connect successfully: {Bound(standardError)}", startError);
            throw;
        }
    }

    public Task RemoveProfileAsync(string pluginId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException(GetAvailability().Reason);
        var identifier = MacPluginBundleValidator.ExpectedBundleIdentifier(pluginId);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var containerRoot = Path.GetFullPath(Path.Combine(home, "Library", "Containers"));
        var profile = Path.GetFullPath(Path.Combine(containerRoot, identifier));
        if (!string.Equals(Path.GetDirectoryName(profile), containerRoot, StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(profile), identifier, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Refusing to remove a macOS plugin container outside its expected location.");
        if (Directory.Exists(containerRoot)) MacPluginBundleValidator.EnsureNoSymbolicLinks(containerRoot);
        if (Directory.Exists(profile))
        {
            if ((File.GetAttributes(profile) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new UnauthorizedAccessException("Refusing to remove a linked macOS plugin container.");
            Directory.Delete(profile, recursive: true);
        }
        return Task.CompletedTask;
    }

    private static Process StartProcess(MacPluginBundle bundle, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? pluginEnvironment, bool allowBrokerEnvironment = false)
    {
        var startInfo = new ProcessStartInfo(bundle.ExecutablePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = bundle.DataDirectory
        };
        startInfo.Environment.Clear();
        startInfo.Environment["HOME"] = bundle.DataDirectory;
        startInfo.Environment["TMPDIR"] = Path.Combine(bundle.DataDirectory, "tmp");
        startInfo.Environment["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin";
        if (Environment.GetEnvironmentVariable("LANG") is { } language) startInfo.Environment["LANG"] = language;
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { } dotnetRoot) startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;
        if (pluginEnvironment is not null)
        {
            foreach (var (key, value) in pluginEnvironment)
            {
                if (key.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("HOME", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("TMPDIR", StringComparison.OrdinalIgnoreCase) ||
                    (key.StartsWith("AXIS_MCP_BROKER_", StringComparison.OrdinalIgnoreCase) && !allowBrokerEnvironment))
                    throw new ArgumentException($"Plugin environment variable '{key}' is reserved by the macOS sandbox launcher.", nameof(pluginEnvironment));
                startInfo.Environment[key] = value;
            }
        }
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start()) throw new IOException("The signed macOS plugin process could not be started.");
            return process;
        }
        catch { process.Dispose(); throw; }
    }

    private static string CreatePrivateSocketPath(string pluginDataDirectory)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Unix domain broker sockets require macOS.");
        var temporaryDirectory = Path.Combine(pluginDataDirectory, "tmp");
        Directory.CreateDirectory(temporaryDirectory);
        if ((File.GetAttributes(temporaryDirectory) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != FileAttributes.Directory)
            throw new UnauthorizedAccessException("The plugin broker socket directory must be a private, regular directory inside its sandbox container.");
        File.SetUnixFileMode(temporaryDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(temporaryDirectory, "s" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant());
        if (Encoding.UTF8.GetByteCount(path) > 103)
            throw new PathTooLongException("The macOS plugin container path is too long for a Unix-domain broker socket.");
        return path;
    }

    private static bool FixedTimeEqualsUtf8(string expected, string actual)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static string Bound(string text) => text.Length <= 2048 ? text.Trim() : text[..2048].Trim();

    private static void EnsureAvailable()
    {
        var availability = new MacPluginProcessLauncher().GetAvailability();
        if (!availability.IsAvailable) throw new PlatformNotSupportedException(availability.Reason);
    }

    private static async Task CleanupProcessAsync(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        try { await process.WaitForExitAsync().WaitAsync(CleanupTimeout).ConfigureAwait(false); } catch { }
        process.Dispose();
    }

    private static uint geteuid() => geteuid_native();

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint geteuid_native();

    [DllImport("libc", EntryPoint = "getpeereid", SetLastError = true)]
    private static extern int getpeereid(int socket, out uint effectiveUserId, out uint effectiveGroupId);

    private sealed class MacBrokeredPluginProcess(Process process, Socket brokerSocket,
        Stream standardInput, Stream standardOutput, Stream standardError) : IBrokeredPluginProcess
    {
        private int _disposed;
        private readonly NetworkStream _brokerStream = new(brokerSocket, ownsSocket: true);
        public Stream StandardInput { get; } = standardInput;
        public Stream StandardOutput { get; } = standardOutput;
        public Stream StandardError { get; } = standardError;
        public Stream BrokerInput => _brokerStream;
        public Stream BrokerOutput => _brokerStream;
        public bool IsSandboxed => true;
        public bool HasExited { get { try { return process.HasExited; } catch (InvalidOperationException) { return true; } } }
        public void Kill() { if (!HasExited) process.Kill(entireProcessTree: true); }
        public async Task WaitForExitAsync(CancellationToken cancellationToken) => await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _brokerStream.Dispose(); } catch { }
            await CleanupProcessAsync(process).ConfigureAwait(false);
            try { StandardInput.Dispose(); } catch { }
            try { StandardOutput.Dispose(); } catch { }
            try { StandardError.Dispose(); } catch { }
        }
    }

    private sealed class MacPluginProcess(Process process) : IPluginProcess
    {
        private int _disposed;
        public Stream StandardInput { get; } = process.StandardInput.BaseStream;
        public Stream StandardOutput { get; } = process.StandardOutput.BaseStream;
        public Stream StandardError { get; } = process.StandardError.BaseStream;
        public bool IsSandboxed => true;
        public bool HasExited { get { try { return process.HasExited; } catch (InvalidOperationException) { return true; } } }
        public void Kill() { if (!HasExited) process.Kill(entireProcessTree: true); }
        public async Task WaitForExitAsync(CancellationToken cancellationToken) => await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await CleanupProcessAsync(process).ConfigureAwait(false);
            try { StandardInput.Dispose(); } catch { }
            try { StandardOutput.Dispose(); } catch { }
            try { StandardError.Dispose(); } catch { }
        }
    }
}
