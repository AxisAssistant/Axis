using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Axis.Core.Contracts.Platform;
using Axis.Core.Contracts.Plugins;
using Microsoft.Win32.SafeHandles;

namespace Axis.Platform.Windows;

/// <summary>Starts plugins in a per-plugin AppContainer with no network or user-data capabilities.</summary>
public sealed class WindowsPluginProcessLauncher : IBrokeredPluginProcessLauncher
{
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 0x00000001;
    private const uint ProcThreadAttributeHandleList = 0x00020002;
    private const uint ProcThreadAttributeSecurityCapabilities = 0x00020009;
    private const uint TokenQuery = 0x0008;
    private const int TokenIsAppContainer = 29;
    private const int TokenAppContainerSid = 31;
    private const int ErrorAlreadyExists = 183;
    private const int ErrorInsufficientBuffer = 122;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;
    private const uint Infinite = 0xFFFFFFFF;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    public string CapabilityName => "plugin_process_sandbox";

    public PlatformCapabilityAvailability GetAvailability() => OperatingSystem.IsWindows()
        ? PlatformCapabilityAvailability.Available()
        : PlatformCapabilityAvailability.Unavailable("Windows AppContainer is available only on Windows.");

    public Task<IPluginProcess> StartAsync(PluginManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(GetAvailability().Reason);
        ValidateLaunchSpec(manifest.Launch);
        return Task.FromResult<IPluginProcess>(StartInAppContainer(manifest, cancellationToken));
    }

    public Task<IBrokeredPluginProcess> StartBuiltinMcpServerAsync(string pluginId, string serverAssemblyPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverAssemblyPath);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(GetAvailability().Reason);
        var manifest = new PluginManifest(
            pluginId, "Axis built-in tools", "1.0.0", "First-party MCP tool broker.",
            new PluginProcessLaunchSpec("dotnet", Array.Empty<string>()), Array.Empty<PluginPermission>());
        return Task.FromResult((IBrokeredPluginProcess)StartInAppContainer(manifest, cancellationToken, Path.GetFullPath(serverAssemblyPath)));
    }

    public Task RemoveProfileAsync(string pluginId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(GetAvailability().Reason);
        var result = DeleteAppContainerProfile(CreateProfileName(pluginId));
        if (result < 0) ThrowHResult("Could not remove the plugin AppContainer profile and its data.", result);
        return Task.CompletedTask;
    }

    private static IPluginProcess StartInAppContainer(PluginManifest manifest, CancellationToken cancellationToken, string? builtinServerAssemblyPath = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var profileName = CreateProfileName(manifest.Id);
        var sid = CreateOrOpenProfile(profileName, manifest.Name, manifest.Description);
        try
        {
            if (!ConvertSidToStringSidW(sid, out var sidStringPointer))
                ThrowLastWin32("Could not convert the AppContainer identity to its Windows SID string.");
            string sidString;
            try { sidString = Marshal.PtrToStringUni(sidStringPointer) ?? throw new InvalidOperationException("AppContainer SID string was empty."); }
            finally { _ = LocalFree(sidStringPointer); }
            var folderResult = GetAppContainerFolderPath(sidString, out var folderPointer);
            if (folderResult < 0)
                throw new Win32Exception(folderResult, "Could not resolve the AppContainer data directory.");
            string appContainerFolder;
            try { appContainerFolder = Marshal.PtrToStringUni(folderPointer) ?? throw new InvalidOperationException("AppContainer path was empty."); }
            finally { CoTaskMemFree(folderPointer); }

            var workingDirectory = Path.Combine(appContainerFolder, "work");
            var temporaryDirectory = Path.Combine(appContainerFolder, "Temp");
            Directory.CreateDirectory(workingDirectory);
            Directory.CreateDirectory(temporaryDirectory);
            var stagedBuiltinAssembly = builtinServerAssemblyPath is null
                ? null
                : StageBuiltinServerFiles(builtinServerAssemblyPath, Path.Combine(appContainerFolder, "app"));
            var executable = ResolveCommand(manifest.Launch.Command);
            var command = executable;
            var commandLine = stagedBuiltinAssembly is null
                ? BuildCommandLine(executable, manifest.Launch.Arguments)
                : BuildCommandLine(executable, ["exec", stagedBuiltinAssembly, "--builtin-mcp-server", "{BROKER_IN}", "{BROKER_OUT}"]);
            if (stagedBuiltinAssembly is null && (Path.GetExtension(executable).Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(executable).Equals(".bat", StringComparison.OrdinalIgnoreCase))
                )
            {
                command = ResolveCommand(Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"));
                commandLine = BuildBatchCommandLine(command, executable, manifest.Launch.Arguments);
            }

            return CreateSuspendedAndVerify(command, commandLine, workingDirectory, temporaryDirectory, sid,
                manifest.Launch.EnvironmentVariables, cancellationToken, brokered: stagedBuiltinAssembly is not null);
        }
        finally { _ = FreeSid(sid); }
    }

    private static SafeProcessPlugin CreateSuspendedAndVerify(
        string command,
        string commandLine,
        string workingDirectory,
        string temporaryDirectory,
        IntPtr appContainerSid,
        IReadOnlyDictionary<string, string>? pluginEnvironment,
        CancellationToken cancellationToken,
        bool brokered = false)
    {
        using var childStdin = CreatePipePair(parentReads: false);
        using var childStdout = CreatePipePair(parentReads: true);
        using var childStderr = CreatePipePair(parentReads: true);
        using var brokerHostToChild = brokered ? CreatePipePair(parentReads: false) : null;
        using var brokerChildToHost = brokered ? CreatePipePair(parentReads: true) : null;
        var childHandles = new[] { childStdin.ChildHandle, childStdout.ChildHandle, childStderr.ChildHandle }
            .Concat(brokered ? [brokerHostToChild!.ChildHandle, brokerChildToHost!.ChildHandle] : [])
            .ToArray();
        var attributes = IntPtr.Zero;
        var handleList = IntPtr.Zero;
        var securityCapabilitiesPointer = IntPtr.Zero;
        var attributeSize = IntPtr.Zero;
        var attributesInitialized = false;
        PROCESS_INFORMATION processInfo = default;
        Process? managedProcess = null;
        var processCreated = false;
        try
        {
            if (!InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attributeSize) && Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                ThrowLastWin32("Could not size the process attribute list.");
            attributes = Marshal.AllocHGlobal(attributeSize);
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref attributeSize))
                ThrowLastWin32("Could not initialize the process attribute list.");
            attributesInitialized = true;
            cancellationToken.ThrowIfCancellationRequested();

            handleList = Marshal.AllocHGlobal(IntPtr.Size * childHandles.Length);
            for (var index = 0; index < childHandles.Length; index++)
                Marshal.WriteIntPtr(handleList, index * IntPtr.Size, childHandles[index]);
            if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeHandleList, handleList,
                    (IntPtr)(IntPtr.Size * childHandles.Length), IntPtr.Zero, IntPtr.Zero))
                ThrowLastWin32("Could not restrict inherited plugin handles.");

            var securityCapabilities = new SECURITY_CAPABILITIES
            {
                AppContainerSid = appContainerSid,
                Capabilities = IntPtr.Zero,
                CapabilityCount = 0,
                Reserved = 0
            };
            securityCapabilitiesPointer = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_CAPABILITIES>());
            Marshal.StructureToPtr(securityCapabilities, securityCapabilitiesPointer, false);
            if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeSecurityCapabilities,
                    securityCapabilitiesPointer, (IntPtr)Marshal.SizeOf<SECURITY_CAPABILITIES>(), IntPtr.Zero, IntPtr.Zero))
                ThrowLastWin32("Could not request an AppContainer process token.");

            var startup = new STARTUPINFOEX
            {
                StartupInfo = new STARTUPINFO
                {
                    Cb = Marshal.SizeOf<STARTUPINFOEX>(),
                    Flags = StartfUseStdHandles,
                    StandardInput = childStdin.ChildHandle,
                    StandardOutput = childStdout.ChildHandle,
                    StandardError = childStderr.ChildHandle
                },
                AttributeList = attributes
            };
            var startupPointer = Marshal.AllocHGlobal(Marshal.SizeOf<STARTUPINFOEX>());
            try
            {
                Marshal.StructureToPtr(startup, startupPointer, false);
                var environment = BuildEnvironment(temporaryDirectory, pluginEnvironment);
                try
                {
                    var processCommandLine = brokered
                        ? commandLine.Replace("{BROKER_IN}", FormatHandle(brokerHostToChild!.ChildHandle), StringComparison.Ordinal)
                            .Replace("{BROKER_OUT}", FormatHandle(brokerChildToHost!.ChildHandle), StringComparison.Ordinal)
                        : commandLine;
                    var mutableCommandLine = new StringBuilder(processCommandLine);
                    if (!CreateProcessW(command, mutableCommandLine, IntPtr.Zero, IntPtr.Zero, true,
                            ExtendedStartupInfoPresent | CreateSuspended | CreateUnicodeEnvironment,
                            environment, workingDirectory, startupPointer, out processInfo))
                        ThrowLastWin32("Could not create the plugin inside its AppContainer.");
                    processCreated = true;
                }
                finally { Marshal.FreeHGlobal(environment); }
            }
            finally { Marshal.FreeHGlobal(startupPointer); }

            if (!VerifyAppContainerToken(processInfo.Process, appContainerSid))
            {
                _ = TerminateProcess(processInfo.Process, 5);
                throw new UnauthorizedAccessException("Windows did not create the plugin with the expected AppContainer token.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            managedProcess = Process.GetProcessById(unchecked((int)processInfo.ProcessId));
            var previousSuspendCount = ResumeThread(processInfo.Thread);
            if (previousSuspendCount != 1)
            {
                _ = TerminateProcess(processInfo.Process, previousSuspendCount == uint.MaxValue ? unchecked((uint)Marshal.GetLastWin32Error()) : 5);
                if (previousSuspendCount == uint.MaxValue) ThrowLastWin32("Could not resume the verified AppContainer plugin.");
                throw new UnauthorizedAccessException("The verified plugin process did not have the expected suspended state.");
            }

            childStdin.CloseChildHandle();
            childStdout.CloseChildHandle();
            childStderr.CloseChildHandle();
            brokerHostToChild?.CloseChildHandle();
            brokerChildToHost?.CloseChildHandle();
            var standardInput = childStdin.TakeParentStream();
            var standardOutput = childStdout.TakeParentStream();
            var standardError = childStderr.TakeParentStream();
            var result = brokered
                ? new SafeBrokeredProcessPlugin(managedProcess, standardInput, standardOutput, standardError,
                    brokerHostToChild!.TakeParentStream(), brokerChildToHost!.TakeParentStream())
                : new SafeProcessPlugin(managedProcess, standardInput, standardOutput, standardError, isSandboxed: true);
            managedProcess = null;
            return result;
        }
        catch
        {
            managedProcess?.Dispose();
            if (processCreated)
            {
                _ = TerminateProcess(processInfo.Process, 5);
                _ = WaitForSingleObject(processInfo.Process, 5000);
            }
            throw;
        }
        finally
        {
            if (processInfo.Thread != IntPtr.Zero) _ = CloseHandle(processInfo.Thread);
            if (processInfo.Process != IntPtr.Zero) _ = CloseHandle(processInfo.Process);
            if (securityCapabilitiesPointer != IntPtr.Zero) Marshal.FreeHGlobal(securityCapabilitiesPointer);
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            if (attributesInitialized)
            {
                DeleteProcThreadAttributeList(attributes);
            }
            if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
        }
    }

    private static string FormatHandle(IntPtr handle) => unchecked((ulong)handle.ToInt64()).ToString("X", System.Globalization.CultureInfo.InvariantCulture);

    private static string StageBuiltinServerFiles(string serverAssemblyPath, string destinationDirectory)
    {
        if (!Path.IsPathFullyQualified(serverAssemblyPath) || !File.Exists(serverAssemblyPath) ||
            (File.GetAttributes(serverAssemblyPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("The Axis MCP helper assembly must be a regular file.");
        if (!string.Equals(Path.GetExtension(serverAssemblyPath), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The Axis MCP helper must be a .NET assembly.", nameof(serverAssemblyPath));
        var sourceDirectory = Path.GetDirectoryName(serverAssemblyPath)!;
        Directory.CreateDirectory(destinationDirectory);
        long totalBytes = 0;
        foreach (var path in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var extension = Path.GetExtension(path);
            if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                continue;
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new IOException("The Axis MCP helper package contains a non-regular file.");
            var length = new FileInfo(path).Length;
            totalBytes = checked(totalBytes + length);
            if (totalBytes > 512L * 1024 * 1024)
                throw new IOException("The Axis MCP helper package exceeds the 512 MB staging limit.");
            File.Copy(path, Path.Combine(destinationDirectory, Path.GetFileName(path)), overwrite: true);
        }
        var stagedAssembly = Path.Combine(destinationDirectory, Path.GetFileName(serverAssemblyPath));
        if (!File.Exists(stagedAssembly))
            throw new FileNotFoundException("The Axis MCP helper assembly was not staged.", stagedAssembly);
        return stagedAssembly;
    }

    private static bool VerifyAppContainerToken(IntPtr process, IntPtr expectedSid)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token))
            ThrowLastWin32("Could not inspect the suspended plugin token.");
        using (token)
        {
            var flagBuffer = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                if (!GetTokenInformation(token, TokenIsAppContainer, flagBuffer, sizeof(int), out _) || Marshal.ReadInt32(flagBuffer) == 0)
                    return false;
            }
            finally { Marshal.FreeHGlobal(flagBuffer); }

            if (!GetTokenInformation(token, TokenAppContainerSid, IntPtr.Zero, 0, out var requiredLength) &&
                Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                ThrowLastWin32("Could not query the plugin AppContainer SID.");
            if (requiredLength < IntPtr.Size) return false;
            var sidBuffer = Marshal.AllocHGlobal(requiredLength);
            try
            {
                if (!GetTokenInformation(token, TokenAppContainerSid, sidBuffer, requiredLength, out _))
                    ThrowLastWin32("Could not read the plugin AppContainer SID.");
                var actualSid = Marshal.ReadIntPtr(sidBuffer);
                return actualSid != IntPtr.Zero && EqualSid(actualSid, expectedSid);
            }
            finally { Marshal.FreeHGlobal(sidBuffer); }
        }
    }

    private static IntPtr CreateOrOpenProfile(string name, string displayName, string description)
    {
        var result = CreateAppContainerProfile(name, displayName, description, IntPtr.Zero, 0, out var sid);
        if (result == 0) return sid;
        if (result == unchecked((int)0x800700B7))
        {
            var deriveResult = DeriveAppContainerSidFromAppContainerName(name, out sid);
            if (deriveResult == 0) return sid;
            ThrowHResult("Could not open the existing AppContainer profile.", deriveResult);
        }
        ThrowHResult("Could not create the AppContainer profile.", result);
        return IntPtr.Zero;
    }

    private static PipePair CreatePipePair(bool parentReads)
    {
        var securityAttributes = new SECURITY_ATTRIBUTES { Length = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), InheritHandle = true };
        var securityAttributesPointer = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_ATTRIBUTES>());
        SafeFileHandle readHandle;
        SafeFileHandle writeHandle;
        try
        {
            Marshal.StructureToPtr(securityAttributes, securityAttributesPointer, false);
            if (!CreatePipe(out readHandle, out writeHandle, securityAttributesPointer, 0))
                ThrowLastWin32("Could not create a plugin standard stream.");
        }
        finally { Marshal.FreeHGlobal(securityAttributesPointer); }
        var parentHandle = parentReads ? readHandle : writeHandle;
        var childHandle = parentReads ? writeHandle : readHandle;
        if (!SetHandleInformation(parentHandle, HandleFlagInherit, 0))
        {
            parentHandle.Dispose();
            childHandle.Dispose();
            ThrowLastWin32("Could not restrict inherited plugin streams.");
        }
        return new PipePair(parentHandle, childHandle, parentReads);
    }

    private static string CreateProfileName(string pluginId)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pluginId))).ToLowerInvariant()[..24];
        return $"Axis.Plugin.{digest}";
    }

    private static string ResolveCommand(string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (command.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new ArgumentException("Plugin executable path contains an invalid character.", nameof(command));
        if (Path.IsPathFullyQualified(command) && File.Exists(command)) return Path.GetFullPath(command);
        var systemCommand = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), command);
        if (File.Exists(systemCommand)) return Path.GetFullPath(systemCommand);
        var extensions = Path.HasExtension(command) ? new string?[] { null } : [".exe", ".com", ".bat", ".cmd"];
        foreach (var extension in extensions)
        {
            var requiredLength = SearchPathW(null, command, extension, 0, null, out _);
            if (requiredLength == 0) continue;
            var buffer = new StringBuilder(checked((int)requiredLength + 1));
            if (SearchPathW(null, command, extension, (uint)buffer.Capacity, buffer, out _) != 0)
                return Path.GetFullPath(buffer.ToString());
        }
        ThrowLastWin32($"Plugin executable '{command}' was not found.");
        return string.Empty;
    }

    private static string BuildBatchCommandLine(string commandProcessor, string batchFile, IReadOnlyList<string> arguments)
    {
        foreach (var value in arguments)
            if (value.IndexOfAny(['"', '&', '|', '<', '>', '^', '%', '!', '\r', '\n']) >= 0)
                throw new ArgumentException("Batch plugin arguments may not contain shell metacharacters.", nameof(arguments));
        if (batchFile.IndexOfAny(['"', '&', '|', '<', '>', '^', '%', '!', '\r', '\n']) >= 0)
            throw new ArgumentException("Batch plugin path may not contain shell metacharacters.", nameof(batchFile));
        var tail = string.Join(' ', arguments.Select(QuoteArgument));
        var command = $"\"\"{batchFile}\"{(tail.Length == 0 ? string.Empty : " " + tail)}\"";
        return $"{QuoteArgument(commandProcessor)} /d /s /c {command}";
    }

    private static string BuildCommandLine(string command, IReadOnlyList<string> arguments) =>
        string.Join(' ', new[] { QuoteArgument(command) }.Concat(arguments.Select(QuoteArgument)));

    private static string QuoteArgument(string value)
    {
        if (value.Length > 0 && !value.Any(character => char.IsWhiteSpace(character) || character == '"')) return value;
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            if (character == '"') result.Append('\\', slashes * 2 + 1).Append('"');
            else result.Append('\\', slashes).Append(character);
            slashes = 0;
        }
        result.Append('\\', slashes * 2).Append('"');
        return result.ToString();
    }

    private static void ValidateLaunchSpec(PluginProcessLaunchSpec launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentException.ThrowIfNullOrWhiteSpace(launch.Command);
        if (launch.WorkingDirectory is not null)
            throw new NotSupportedException("Plugin working directories outside the private AppContainer profile are not supported.");
        if (launch.Arguments is null || launch.Arguments.Any(argument => argument is null || argument.IndexOfAny(['\0', '\r', '\n']) >= 0))
            throw new ArgumentException("Plugin launch arguments must be non-null and single-line.", nameof(launch));
        if (launch.WorkingDirectory is not null && !Path.IsPathFullyQualified(launch.WorkingDirectory))
            throw new ArgumentException("Plugin working directory must be an absolute path.", nameof(launch));
        if (launch.EnvironmentVariables is not null)
            foreach (var (key, value) in launch.EnvironmentVariables)
                if (string.IsNullOrWhiteSpace(key) || key.Contains('=') || key.IndexOfAny(['\0', '\r', '\n']) >= 0 || value is null || value.IndexOfAny(['\0', '\r', '\n']) >= 0)
                    throw new ArgumentException("Plugin environment variables contain an invalid name or value.", nameof(launch));
    }

    private static IntPtr BuildEnvironment(string temporaryDirectory, IReadOnlyDictionary<string, string>? pluginEnvironment)
    {
        var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "SystemRoot", "WINDIR", "PATH", "PATHEXT" })
            if (Environment.GetEnvironmentVariable(key) is { } value) values[key] = value;
        values["TEMP"] = temporaryDirectory;
        values["TMP"] = temporaryDirectory;
        values["LOCALAPPDATA"] = Path.GetDirectoryName(temporaryDirectory)!;
        if (pluginEnvironment is not null)
            foreach (var (key, value) in pluginEnvironment)
                if (!new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "LOCALAPPDATA" }.Contains(key, StringComparer.OrdinalIgnoreCase))
                    values[key] = value;
        var block = string.Join('\0', values.Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";
        var pointer = Marshal.StringToHGlobalUni(block);
        return pointer;
    }

    private static void ThrowLastWin32(string message) => throw new Win32Exception(Marshal.GetLastWin32Error(), message);
    private static void ThrowHResult(string message, int result) => throw new Win32Exception(result, message);

    private sealed class PipePair(SafeFileHandle parentHandle, SafeFileHandle childHandle, bool parentReads) : IDisposable
    {
        private SafeFileHandle? _parentHandle = parentHandle;
        private SafeFileHandle? _childHandle = childHandle;
        public IntPtr ChildHandle => _childHandle?.DangerousGetHandle() ?? IntPtr.Zero;
        public void CloseChildHandle() => Interlocked.Exchange(ref _childHandle, null)?.Dispose();
        public Stream TakeParentStream()
        {
            var handle = Interlocked.Exchange(ref _parentHandle, null) ?? throw new InvalidOperationException("Pipe handle was already transferred.");
            return new FileStream(handle, parentReads ? FileAccess.Read : FileAccess.Write, 4096, isAsync: false);
        }
        public void Dispose()
        {
            Interlocked.Exchange(ref _parentHandle, null)?.Dispose();
            Interlocked.Exchange(ref _childHandle, null)?.Dispose();
        }
    }

    private class SafeProcessPlugin(Process process, Stream standardInput, Stream standardOutput, Stream standardError, bool isSandboxed) : IPluginProcess
    {
        private int _disposed;
        public Stream StandardInput { get; } = standardInput;
        public Stream StandardOutput { get; } = standardOutput;
        public Stream StandardError { get; } = standardError;
        public bool IsSandboxed { get; } = isSandboxed;
        public bool HasExited { get { try { return process.HasExited; } catch (InvalidOperationException) { return true; } } }
        public void Kill() { if (!HasExited) process.Kill(entireProcessTree: true); }
        public async Task WaitForExitAsync(CancellationToken cancellationToken) => await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        public virtual async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (!HasExited)
            {
                try { Kill(); } catch { }
                try { await WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            }
            try { StandardInput.Dispose(); } catch { }
            try { StandardOutput.Dispose(); } catch { }
            try { StandardError.Dispose(); } catch { }
            process.Dispose();
        }
    }

    private sealed class SafeBrokeredProcessPlugin(
        Process process,
        Stream standardInput,
        Stream standardOutput,
        Stream standardError,
        Stream brokerInput,
        Stream brokerOutput) : SafeProcessPlugin(process, standardInput, standardOutput, standardError, isSandboxed: true), IBrokeredPluginProcess
    {
        public Stream BrokerInput { get; } = brokerInput;
        public Stream BrokerOutput { get; } = brokerOutput;

        public override async ValueTask DisposeAsync()
        {
            try { BrokerInput.Dispose(); } catch { }
            try { BrokerOutput.Dispose(); } catch { }
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct SECURITY_ATTRIBUTES { public int Length; public IntPtr SecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle; }
    [StructLayout(LayoutKind.Sequential)] private struct SECURITY_CAPABILITIES { public IntPtr AppContainerSid; public IntPtr Capabilities; public uint CapabilityCount; public uint Reserved; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct STARTUPINFO
    {
        public int Cb; public string? Reserved; public string? Desktop; public string? Title; public int X; public int Y; public int XSize; public int YSize;
        public int XCountChars; public int YCountChars; public int FillAttribute; public uint Flags; public short ShowWindow; public short Reserved2Count;
        public IntPtr Reserved2; public IntPtr StandardInput; public IntPtr StandardOutput; public IntPtr StandardError;
    }
    [StructLayout(LayoutKind.Sequential)] private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr AttributeList; }
    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public IntPtr Process; public IntPtr Thread; public uint ProcessId; public uint ThreadId; }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, PreserveSig = true)] private static extern int CreateAppContainerProfile(string name, string displayName, string description, IntPtr capabilities, uint capabilityCount, out IntPtr appContainerSid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, PreserveSig = true)] private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr appContainerSid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, PreserveSig = true)] private static extern int GetAppContainerFolderPath(string appContainerSid, out IntPtr path);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, PreserveSig = true)] private static extern int DeleteAppContainerProfile(string name);
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr pointer);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern IntPtr FreeSid(IntPtr sid);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr sidString);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreatePipe(out SafeFileHandle readPipe, out SafeFileHandle writePipe, IntPtr attributes, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool InitializeProcThreadAttributeList(IntPtr attributeList, int attributeCount, uint flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateProcThreadAttribute(IntPtr attributeList, uint flags, uint attribute, IntPtr value, IntPtr size, IntPtr previousValue, IntPtr returnSize);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory, IntPtr startupInfo, out PROCESS_INFORMATION processInformation);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", EntryPoint = "SearchPathW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern uint SearchPathW(string? path, string fileName, string? extension, uint bufferLength, StringBuilder? buffer, out IntPtr filePart);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, IntPtr information, int informationLength, out int returnLength);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EqualSid(IntPtr sid1, IntPtr sid2);
}
