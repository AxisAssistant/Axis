using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.IO.Pipes;
using Axis.Core.Contracts.Plugins;
using Axis.Core.Contracts.Platform;
using Axis.Core.Application;
using Axis.Core.Infrastructure.Plugins;
using ModelContextProtocol.Client;
using Microsoft.Win32.SafeHandles;

namespace Axis.Platform.Windows;

/// <summary>Trusted stdio broker: starts the requested MCP server in a capability-scoped AppContainer.</summary>
public static class AppContainerPluginProcessBroker
{
    private const uint ProcThreadAttributeHandleList = 0x00020002;
    private const uint ProcThreadAttributeSecurityCapabilities = 0x00020009;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateSuspended = 0x00000004;
    private const uint StartfUseStdHandles = 0x00000100;
    private const uint JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const uint StdInputHandle = unchecked((uint)-10);
    private const uint StdOutputHandle = unchecked((uint)-11);
    private const uint StdErrorHandle = unchecked((uint)-12);
    private const uint InternetClientCapability = 1;
    private const uint InfiniteWait = 0xFFFFFFFF;
    private const uint ReadControl = 0x00020000;
    private const uint WriteDac = 0x00040000;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int SeFileObject = 1;
    private const uint DaclSecurityInformation = 0x00000004;
    private const int MaxMcpFrameBytes = 1024 * 1024;
    private const uint HandleFlagInherit = 1;

    /// <summary>Entry point used by the Axis CLI broker mode. The parent has already confirmed startup.</summary>
    public static async Task<int> RunFromEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        var encoded = Environment.GetEnvironmentVariable(PluginBrokerEnvironment.ConfigVariable);
        if (string.IsNullOrWhiteSpace(encoded))
            return 125;

        PluginBrokerRequest? request;
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            if (bytes.Length > 128 * 1024)
                return 125;
            request = JsonSerializer.Deserialize<PluginBrokerRequest>(bytes);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return 125;
        }

        if (request is null || string.IsNullOrWhiteSpace(request.PluginId) || request.Launch is null)
            return 125;

        try
        {
            PluginResourceGrantEvaluator.Validate(request.ResourceGrants);
            EnsureRecoveryStoreIsNotWritableByPlugin(request.ResourceGrants);
            var childExitCode = await RunAsync(request, cancellationToken).ConfigureAwait(false);
            if (childExitCode != 0)
                Console.Error.WriteLine($"Axis plugin child exit code: {childExitCode}.");
            return 0;
        }
        catch (Exception exception)
        {
            try { Console.Error.WriteLine($"Axis plugin broker refused launch: {exception.GetType().Name}: {exception.Message}"); }
            catch (IOException) { }
            return 126;
        }
    }

    private static void EnsureRecoveryStoreIsNotWritableByPlugin(IReadOnlyList<PluginResourceGrant> grants)
    {
        var protectedRoots = new List<string>
        {
            Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Axis"))
        };
        var configuredDataDirectory = Environment.GetEnvironmentVariable("AXIS_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(configuredDataDirectory))
            protectedRoots.Add(Path.GetFullPath(configuredDataDirectory));
        var protectedScopes = protectedRoots.Distinct(StringComparer.OrdinalIgnoreCase).Select(root =>
        {
            var chainKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? rootKey = null;
            foreach (var protectedPath in GetGrantPathChain(root, includeTarget: true))
            {
                if (!Directory.Exists(protectedPath)) continue;
                var key = DirectoryIdentityKey(GetRecoveryDirectoryIdentity(protectedPath));
                chainKeys.Add(key);
                if (protectedPath.Equals(root, StringComparison.OrdinalIgnoreCase)) rootKey = key;
            }
            return (Root: root, ChainKeys: chainKeys, RootKey: rootKey);
        }).ToArray();
        foreach (var grant in grants.Where(grant => grant.Kind == PluginResourceKind.DirectoryWrite))
        {
            var target = Path.GetFullPath(grant.Target!);
            if (protectedScopes.Any(scope => IsSameOrChild(target, scope.Root) || IsSameOrChild(scope.Root, target)))
                throw new InvalidOperationException("Plugin write grants cannot overlap Axis's trusted application data directory.");
            if (!Directory.Exists(target)) continue;
            var targetIdentity = DirectoryIdentityKey(GetRecoveryDirectoryIdentity(target));
            // Compare only the grant target and protected chain to catch an alias to a protected
            // root or its ancestor; shared ancestors such as LocalAppData do not imply overlap.
            if (protectedScopes.Any(scope => scope.ChainKeys.Contains(targetIdentity)))
                throw new InvalidOperationException("Plugin write grants cannot overlap Axis's trusted application data directory, including through path aliases.");
            var grantChainKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var grantPath in GetGrantPathChain(target, includeTarget: true))
            {
                if (!Directory.Exists(grantPath)) continue;
                grantChainKeys.Add(DirectoryIdentityKey(GetRecoveryDirectoryIdentity(grantPath)));
            }
            if (protectedScopes.Any(scope => scope.RootKey is not null && grantChainKeys.Contains(scope.RootKey)))
                    throw new InvalidOperationException("Plugin write grants cannot overlap Axis's trusted application data directory, including through path aliases.");
        }
    }

    private static string DirectoryIdentityKey(RecoveryDirectory identity) =>
        $"{identity.VolumeSerial:X8}:{identity.FileIndexHigh:X8}:{identity.FileIndexLow:X8}";

    private static bool IsSameOrChild(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
    }

    private static async Task<int> RunAsync(PluginBrokerRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RecoverAbandonedSandboxes(cancellationToken);
        var command = Path.GetFullPath(request.Launch.Command);
        if (!Path.IsPathFullyQualified(request.Launch.Command) || !File.Exists(command))
            throw new InvalidOperationException("The plugin command must be an existing absolute file path.");
        EnsureNoReparsePoints(command);

        var workingDirectory = request.Launch.WorkingDirectory is null
            ? Path.GetDirectoryName(command)!
            : Path.GetFullPath(request.Launch.WorkingDirectory);
        if (!Directory.Exists(workingDirectory))
            throw new InvalidOperationException("The plugin working directory does not exist.");
        EnsureNoReparsePoints(workingDirectory);

        var profileName = $"Axis.Plugin.{Guid.NewGuid():N}";
        var appContainerSid = IntPtr.Zero;
        string? recoveryJournal = null;
        Dictionary<string, RecoveryDirectory>? expectedDirectories = null;
        var temporaryAccess = new List<TemporaryDirectoryAccess>();
        IntPtr capabilitySid = IntPtr.Zero;
        IntPtr capabilityArray = IntPtr.Zero;
        IntPtr attributeList = IntPtr.Zero;
        IntPtr securityCapabilities = IntPtr.Zero;
        IntPtr handleArray = IntPtr.Zero;
        IntPtr environment = IntPtr.Zero;
        IntPtr job = IntPtr.Zero;
        PROCESS_INFORMATION processInfo = default;
        AnonymousPipeServerStream? childStdoutPipe = null;
        AnonymousPipeServerStream? childStderrPipe = null;
        Task? forwardError = null;
        var attributeListInitialized = false;
        var processResumed = false;
        Exception? cleanupFailure = null;

        try
        {
            var expectedSid = DeriveProfileSid(profileName);
            recoveryJournal = WriteRecoveryJournal(profileName, expectedSid, request.ResourceGrants, out expectedDirectories);
            appContainerSid = CreateProfile(profileName);
            if (!new SecurityIdentifier(appContainerSid).Value.Equals(expectedSid, StringComparison.Ordinal))
                throw new InvalidOperationException("The created AppContainer profile SID did not match its recovery record.");
            var hasNetwork = request.ResourceGrants.Any(grant => grant.Kind == PluginResourceKind.InternetClient);
            var directoryGrants = request.ResourceGrants.Where(grant => grant.Kind is PluginResourceKind.DirectoryRead or PluginResourceKind.DirectoryWrite).ToArray();
            foreach (var grant in directoryGrants) EnsureDescendantsHaveRestorableDacls(grant.Target!);
            foreach (var grant in directoryGrants)
                GrantDirectoryAccess(appContainerSid, grant, temporaryAccess, expectedDirectories);

            var capabilities = IntPtr.Zero;
            uint capabilityCount = 0;
            if (hasNetwork)
            {
                if (!ConvertStringSidToSid("S-1-15-3-" + InternetClientCapability, out capabilitySid))
                    throw new InvalidOperationException("Could not create the AppContainer Internet Client capability SID.");
                var capability = new SID_AND_ATTRIBUTES { Sid = capabilitySid, Attributes = 0 };
                capabilityArray = Marshal.AllocHGlobal(Marshal.SizeOf<SID_AND_ATTRIBUTES>());
                Marshal.StructureToPtr(capability, capabilityArray, false);
                capabilities = capabilityArray;
                capabilityCount = 1;
            }

            var security = new SECURITY_CAPABILITIES
            {
                AppContainerSid = appContainerSid,
                Capabilities = capabilities,
                CapabilityCount = capabilityCount,
                Reserved = 0
            };
            securityCapabilities = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_CAPABILITIES>());
            Marshal.StructureToPtr(security, securityCapabilities, false);

            var stdin = GetStdHandle(StdInputHandle);
            var stdout = GetStdHandle(StdOutputHandle);
            if (stdin == IntPtr.Zero || stdout == IntPtr.Zero || stdin == new IntPtr(-1) || stdout == new IntPtr(-1))
                throw new InvalidOperationException("The trusted broker requires inherited MCP stdio handles.");

            childStdoutPipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            childStderrPipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            var childStdout = childStdoutPipe.ClientSafePipeHandle.DangerousGetHandle();
            var childStderr = childStderrPipe.ClientSafePipeHandle.DangerousGetHandle();
            var handles = new[] { stdin, childStdout, childStderr };
            handleArray = Marshal.AllocHGlobal(IntPtr.Size * handles.Length);
            Marshal.Copy(handles, 0, handleArray, handles.Length);

            var attributeBytes = IntPtr.Zero;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attributeBytes);
            attributeList = Marshal.AllocHGlobal(attributeBytes);
            if (!InitializeProcThreadAttributeList(attributeList, 2, 0, ref attributeBytes))
                throw new InvalidOperationException("Could not initialize the AppContainer process attributes.");
            attributeListInitialized = true;
            if (!UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributeSecurityCapabilities, securityCapabilities,
                    Marshal.SizeOf<SECURITY_CAPABILITIES>(), IntPtr.Zero, IntPtr.Zero) ||
                !UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributeHandleList, handleArray,
                    IntPtr.Size * handles.Length, IntPtr.Zero, IntPtr.Zero))
                throw new InvalidOperationException("Could not apply the AppContainer or stdio handle restrictions.");

            var startup = new STARTUPINFOEX
            {
                StartupInfo = new STARTUPINFO
                {
                    Cb = (uint)Marshal.SizeOf<STARTUPINFOEX>(),
                    Flags = StartfUseStdHandles,
                    StdInput = stdin,
                    StdOutput = childStdout,
                    StdError = childStderr
                },
                AttributeList = attributeList
            };

            var environmentValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in StdioClientTransportOptions.GetDefaultEnvironmentVariables())
                if (entry.Value is not null)
                    environmentValues[entry.Key] = entry.Value;
            environmentValues["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot") ??
                Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (request.Launch.EnvironmentVariables is not null)
                foreach (var entry in request.Launch.EnvironmentVariables)
                {
                    if (string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Contains('=') || entry.Value is null)
                        throw new InvalidOperationException("Plugin environment variables must have non-empty names and values.");
                    if (entry.Key.Equals(PluginBrokerEnvironment.ConfigVariable, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Plugin environment cannot override Axis broker configuration.");
                    environmentValues[entry.Key] = entry.Value;
                }
            ConfigureAppContainerProfileDirectories(appContainerSid, command, environmentValues);
            ConfigureNodeAppContainerPathResolution(command, environmentValues);
            environment = BuildEnvironmentBlock(environmentValues);

            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                throw new InvalidOperationException("Could not create the plugin job object.");
            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JobObjectLimitKillOnJobClose }
            };
            var limitsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
            try
            {
                Marshal.StructureToPtr(limits, limitsPtr, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, limitsPtr,
                        (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                    throw new InvalidOperationException("Could not configure plugin process-tree cleanup.");
            }
            finally { Marshal.FreeHGlobal(limitsPtr); }

            var (application, commandLine) = BuildCommandLine(command, request.Launch.Arguments);
            var commandLineBuffer = new StringBuilder(commandLine);
            if (!CreateProcessW(application, commandLineBuffer, IntPtr.Zero, IntPtr.Zero, true,
                    ExtendedStartupInfoPresent | CreateUnicodeEnvironment | CreateNoWindow | CreateSuspended,
                    environment, workingDirectory, ref startup, out processInfo))
                throw new InvalidOperationException($"Windows refused to start the sandboxed plugin (error {Marshal.GetLastWin32Error()}).");

            if (!AssignProcessToJobObject(job, processInfo.Process))
                throw new InvalidOperationException("Could not attach the sandboxed plugin to its cleanup job.");
            if (ResumeThread(processInfo.Thread) == uint.MaxValue)
                throw new InvalidOperationException("Could not resume the sandboxed plugin process.");
            processResumed = true;
            childStdoutPipe.DisposeLocalCopyOfClientHandle();
            childStderrPipe.DisposeLocalCopyOfClientHandle();

            // The child inherited the input handle. Close only the broker's input copy so the child
            // receives EOF when the SDK closes its side; retain stdout for the bounded relay below.
            _ = CloseHandle(stdin);
            var forwardOutput = ForwardMcpOutputAsync(childStdoutPipe, Console.OpenStandardOutput(), () =>
            {
                if (!TerminateJobObject(job, 125)) _ = TerminateProcess(processInfo.Process, 125);
            });
            forwardError = DrainMcpStderrAsync(childStderrPipe);
            var processWait = Task.Run(() => WaitForSingleObject(processInfo.Process, InfiniteWait));
            var firstCompleted = await Task.WhenAny(processWait, forwardOutput).ConfigureAwait(false);
            if (firstCompleted == forwardOutput &&
                await Task.WhenAny(processWait, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false) != processWait)
            {
                if (!TerminateJobObject(job, 125)) _ = TerminateProcess(processInfo.Process, 125);
                await forwardOutput.ConfigureAwait(false);
                throw new InvalidOperationException("The MCP server closed its output stream while the process was still running.");
            }
            var waitResult = await processWait.ConfigureAwait(false);
            if (waitResult != 0)
                throw new InvalidOperationException($"Waiting for the sandboxed plugin failed (Windows error {Marshal.GetLastWin32Error()}).");
            // Read the error now, before other calls overwrite it, but drain the output first either way.
            var exitCodeRead = GetExitCodeProcess(processInfo.Process, out var exitCode);
            var exitCodeError = exitCodeRead ? 0 : Marshal.GetLastWin32Error();
            var outputDrain = Task.WhenAll(forwardOutput, forwardError!);
            if (await Task.WhenAny(outputDrain, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) != outputDrain)
            {
                if (!TerminateJobObject(job, 125)) _ = TerminateProcess(processInfo.Process, 125);
                childStdoutPipe.Dispose();
                childStderrPipe.Dispose();
                _ = await Task.WhenAny(outputDrain, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                throw new InvalidOperationException("The MCP output pipe did not close after the launcher exited; the sandbox job was terminated.");
            }
            await outputDrain.ConfigureAwait(false);
            // A failed query is a broker error. Returning a number here would be logged as the child's exit code.
            if (!exitCodeRead)
                throw new InvalidOperationException($"Could not read the sandboxed plugin's exit code (Windows error {exitCodeError}).");
            return unchecked((int)exitCode);
        }
        finally
        {
            // A process created suspended must never outlive a failed broker setup.
            if (processInfo.Process != IntPtr.Zero && !processResumed)
                _ = TerminateProcess(processInfo.Process, 126);
            if (processInfo.Thread != IntPtr.Zero)
                _ = CloseHandle(processInfo.Thread);
            if (processInfo.Process != IntPtr.Zero)
                _ = CloseHandle(processInfo.Process);
            childStdoutPipe?.Dispose();
            childStderrPipe?.Dispose();
            if (job != IntPtr.Zero)
                _ = CloseHandle(job);
            foreach (var access in temporaryAccess.AsEnumerable().Reverse())
            {
                try { RevokeDirectoryAccess(access); }
                catch (Exception exception) { cleanupFailure ??= exception; }
                finally { access.Handle.Dispose(); }
            }
            if (environment != IntPtr.Zero)
                Marshal.FreeHGlobal(environment);
            if (handleArray != IntPtr.Zero)
                Marshal.FreeHGlobal(handleArray);
            if (attributeList != IntPtr.Zero)
            {
                if (attributeListInitialized)
                    DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }
            if (securityCapabilities != IntPtr.Zero)
                Marshal.FreeHGlobal(securityCapabilities);
            if (capabilityArray != IntPtr.Zero)
                Marshal.FreeHGlobal(capabilityArray);
            if (capabilitySid != IntPtr.Zero)
                _ = LocalFree(capabilitySid);
            if (appContainerSid != IntPtr.Zero)
                _ = FreeSid(appContainerSid);
            var deleteProfileResult = DeleteAppContainerProfile(profileName);
            if (deleteProfileResult < 0)
                cleanupFailure ??= new InvalidOperationException($"Could not remove the temporary AppContainer profile (HRESULT 0x{deleteProfileResult:X8}).");
            if (cleanupFailure is null && recoveryJournal is not null)
            {
                try { File.Delete(recoveryJournal); }
                catch (Exception exception) { cleanupFailure = exception; }
            }
            if (cleanupFailure is not null)
                throw new InvalidOperationException("Plugin sandbox cleanup was incomplete.", cleanupFailure);
        }
    }

    private static async Task ForwardMcpOutputAsync(AnonymousPipeServerStream pipe, Stream destination, Action terminate)
    {
        var buffer = new byte[16 * 1024];
        var frameBytes = 0;
        while (true)
        {
            var read = await pipe.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0) return;
            for (var index = 0; index < read; index++)
            {
                if (buffer[index] == (byte)'\n') frameBytes = 0;
                else if (++frameBytes > MaxMcpFrameBytes)
                {
                    terminate();
                    throw new InvalidDataException($"MCP server exceeded the {MaxMcpFrameBytes}-byte frame limit.");
                }
            }
            await destination.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            await destination.FlushAsync().ConfigureAwait(false);
        }
    }

    private static async Task DrainMcpStderrAsync(AnonymousPipeServerStream pipe)
    {
        const int maxLineBytes = 1024;
        const int maxForwardedBytes = 16 * 1024;
        var readBuffer = new byte[4096];
        var lineBuffer = new List<byte>(maxLineBytes);
        var forwardedBytes = 0;
        var lineTruncated = false;

        async Task FlushLineAsync()
        {
            if (forwardedBytes >= maxForwardedBytes) { lineBuffer.Clear(); lineTruncated = false; return; }
            var line = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(lineBuffer));
            var safeLine = TaskNotificationFormatter.SanitizeSingleLine(line, string.Empty);
            if (lineTruncated) safeLine = TaskNotificationFormatter.TruncateForDisplay(safeLine, maxLineBytes) + " [truncated]";
            if (safeLine.Length > 0)
            {
                safeLine = TaskNotificationFormatter.TruncateForDisplay(safeLine, maxForwardedBytes - forwardedBytes);
                Console.Error.WriteLine($"[Plugin stderr] {safeLine}");
                forwardedBytes += Encoding.UTF8.GetByteCount(safeLine);
            }
            lineBuffer.Clear();
            lineTruncated = false;
            await Task.CompletedTask.ConfigureAwait(false);
        }

        while (true)
        {
            var read = await pipe.ReadAsync(readBuffer).ConfigureAwait(false);
            if (read == 0) break;
            for (var index = 0; index < read; index++)
            {
                var value = readBuffer[index];
                if (value == (byte)'\n')
                {
                    await FlushLineAsync().ConfigureAwait(false);
                    continue;
                }
                if (forwardedBytes >= maxForwardedBytes) continue;
                if (lineBuffer.Count < maxLineBytes) lineBuffer.Add(value);
                else lineTruncated = true;
            }
        }
        if (lineBuffer.Count > 0 || lineTruncated) await FlushLineAsync().ConfigureAwait(false);
    }

    private static IntPtr CreateProfile(string profileName)
    {
        var result = CreateAppContainerProfile(profileName, "Axis MCP plugin", "Ephemeral sandbox for an Axis MCP plugin.",
            IntPtr.Zero, 0, out var sid);
        if (result < 0)
            throw new InvalidOperationException($"Could not create the AppContainer profile (HRESULT 0x{result:X8}).");
        return sid;
    }

    private static string DeriveProfileSid(string profileName)
    {
        var result = DeriveAppContainerSidFromAppContainerName(profileName, out var sid);
        if (result < 0 || sid == IntPtr.Zero)
            throw new InvalidOperationException($"Could not derive the AppContainer profile SID (HRESULT 0x{result:X8}).");
        try { return new SecurityIdentifier(sid).Value; }
        finally { _ = FreeSid(sid); }
    }

    private sealed record RecoveryDirectory(string Path, string VolumeRoot, uint VolumeSerial, uint FileIndexHigh, uint FileIndexLow);
    private sealed record SandboxRecoveryJournal(string ProfileName, string Sid, int BrokerProcessId, long BrokerStartUtcTicks,
        IReadOnlyList<RecoveryDirectory> Directories, IReadOnlyList<string>? LegacyDirectoryPaths = null);

    private static string WriteRecoveryJournal(string profileName, string sid, IReadOnlyList<PluginResourceGrant> grants,
        out Dictionary<string, RecoveryDirectory> expectedDirectories)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Axis", "PluginBrokerRecovery");
        Directory.CreateDirectory(directory);
        expectedDirectories = grants.Where(grant => grant.Kind is PluginResourceKind.DirectoryRead or PluginResourceKind.DirectoryWrite)
            .SelectMany(grant => GetGrantPathChain(grant.Target!, includeTarget: true)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(GetRecoveryDirectoryIdentity).ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        var directories = expectedDirectories.Values.ToArray();
        using var current = Process.GetCurrentProcess();
        var journal = new SandboxRecoveryJournal(profileName, sid, current.Id,
            current.StartTime.ToUniversalTime().Ticks, directories);
        var path = Path.Combine(directory, $"{profileName}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(journal));
        return path;
    }

    private static IEnumerable<string> GetGrantPathChain(string path, bool includeTarget = false)
    {
        var current = Path.GetFullPath(path);
        var isTarget = true;
        while (true)
        {
            var root = Path.GetPathRoot(current)!;
            if ((includeTarget && isTarget) ||
                (!current.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                 !current.Equals(Path.Combine(root, "Users"), StringComparison.OrdinalIgnoreCase)))
                yield return current;
            isTarget = false;
            if (Directory.GetParent(current) is not { } parent) yield break;
            current = parent.FullName;
        }
    }

    private static void RecoverAbandonedSandboxes(CancellationToken cancellationToken)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Axis", "PluginBrokerRecovery");
        if (!Directory.Exists(directory)) return;
        var fileSystem = new WindowsFileSystem();
        foreach (var path in Directory.EnumerateFiles(directory, "Axis.Plugin.*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var opened = fileSystem.OpenRegularFileForRead(directory, Path.GetFileName(path));
                if (opened.Status == RegularFileOpenStatus.NotFound) continue;
                if (opened.Status != RegularFileOpenStatus.Opened || opened.Stream is null)
                    throw new IOException($"A sandbox recovery journal could not be safely opened ({opened.Status}).");
                // Closed before the delete below: the handle is opened without FILE_SHARE_DELETE.
                SandboxRecoveryJournal? journal;
                using (var journalStream = opened.Stream)
                    journal = ReadRecoveryJournal(journalStream);
                if (journal is null || !System.Text.RegularExpressions.Regex.IsMatch(journal.ProfileName,
                        "^Axis\\.Plugin\\.[0-9a-f]{32}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant) ||
                    !Path.GetFileName(path).Equals($"{journal.ProfileName}.json", StringComparison.Ordinal) ||
                    !journal.Sid.Equals(DeriveProfileSid(journal.ProfileName), StringComparison.Ordinal) || IsBrokerStillRunning(journal))
                    continue;
                var identity = new SecurityIdentifier(journal.Sid);
                foreach (var recoveredDirectory in journal.Directories.DistinctBy(item => item.VolumeSerial + ":" + item.FileIndexHigh + ":" + item.FileIndexLow, StringComparer.OrdinalIgnoreCase))
                {
                    using var handle = OpenRecoveryDirectory(recoveredDirectory, requireWriteDac: false);
                    if (handle is null)
                    {
                        if (recoveredDirectory.VolumeRoot.StartsWith("\\\\", StringComparison.Ordinal) ||
                            Directory.Exists(recoveredDirectory.Path))
                            throw new IOException("A journaled directory could not be reopened; preserving its recovery journal.");
                        continue;
                    }
                    if (!ReadDirectorySecurity(handle).GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                            .Any(rule => rule.IdentityReference is SecurityIdentifier existing && existing.Equals(identity))) continue;
                    handle.Dispose();
                    using var writeHandle = OpenRecoveryDirectory(recoveredDirectory, requireWriteDac: true)
                        ?? throw new IOException("A directory with an abandoned AppContainer grant could not be reopened.");
                    UpdateDirectorySecurity(writeHandle, security => security.PurgeAccessRules(identity), TimeSpan.FromSeconds(2));
                }
                foreach (var legacyPath in journal.LegacyDirectoryPaths ?? [])
                {
                    if (!Path.IsPathFullyQualified(legacyPath) || !Directory.Exists(legacyPath)) continue;
                    var root = Path.GetPathRoot(legacyPath)!;
                    if (legacyPath.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                        legacyPath.Equals(Path.Combine(root, "Users"), StringComparison.OrdinalIgnoreCase)) continue;
                    EnsureNoReparsePoints(legacyPath);
                    using var handle = OpenDirectoryIdentityHandle(legacyPath);
                    UpdateDirectorySecurity(handle, security => security.PurgeAccessRules(identity), TimeSpan.FromSeconds(2));
                }
                var result = DeleteAppContainerProfile(journal.ProfileName);
                if (result >= 0 || result == unchecked((int)0x80070002)) File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or InvalidDataException or TimeoutException)
            {
                // Keep the journal so the next trusted broker launch can retry cleanup.
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private static SandboxRecoveryJournal? ReadRecoveryJournal(Stream stream)
    {
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("ProfileName", out _) || !root.TryGetProperty("Sid", out _) ||
            !root.TryGetProperty("BrokerProcessId", out _) || !root.TryGetProperty("BrokerStartUtcTicks", out _) ||
            !root.TryGetProperty("Directories", out var directoriesElement) || directoriesElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Recovery journal is missing required fields.");
        var profileName = root.GetProperty("ProfileName").GetString() ?? string.Empty;
        var sid = root.GetProperty("Sid").GetString() ?? string.Empty;
        var processId = root.GetProperty("BrokerProcessId").GetInt32();
        var startTicks = root.GetProperty("BrokerStartUtcTicks").GetInt64();
        var entries = root.GetProperty("Directories").EnumerateArray().ToArray();
        if (entries.Length == 0 || entries[0].ValueKind == JsonValueKind.String)
            return new SandboxRecoveryJournal(profileName, sid, processId, startTicks, [], entries
                .Where(entry => entry.ValueKind == JsonValueKind.String)
                .Select(entry => entry.GetString()!)
                .ToArray());
        var directories = entries.Select(entry => JsonSerializer.Deserialize<RecoveryDirectory>(entry.GetRawText())
            ?? throw new JsonException("Recovery journal directory identity is invalid.")).ToArray();
        return new SandboxRecoveryJournal(profileName, sid, processId, startTicks, directories);
    }

    private static RecoveryDirectory GetRecoveryDirectoryIdentity(string path)
    {
        using var handle = OpenDirectoryIdentityHandle(path, requireWriteDac: false);
        if (!GetFileInformationByHandle(handle, out var info))
            throw new InvalidOperationException($"Could not identify granted directory '{path}' (Windows error {Marshal.GetLastWin32Error()}).");
        EnsureDirectoryHandle(info, path);
        return new RecoveryDirectory(path, Path.GetPathRoot(path)!, info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
    }

    private static SafeFileHandle? OpenRecoveryDirectory(RecoveryDirectory expected, bool requireWriteDac = true)
    {
        if (expected.VolumeRoot.StartsWith("\\\\", StringComparison.Ordinal))
        {
            if (!Directory.Exists(expected.Path)) return null;
            var byPath = OpenDirectoryIdentityHandle(expected.Path, requireWriteDac);
            if (GetFileInformationByHandle(byPath, out var pathInfo) &&
                pathInfo.VolumeSerialNumber == expected.VolumeSerial &&
                pathInfo.FileIndexHigh == expected.FileIndexHigh && pathInfo.FileIndexLow == expected.FileIndexLow)
                return byPath;
            byPath.Dispose();
            throw new InvalidOperationException("A recovery path now identifies a different directory; preserving its journal.");
        }

        var volumePath = "\\\\.\\" + expected.VolumeRoot.TrimEnd('\\');
        using var volume = CreateFileW(volumePath, 0x00000080, 0x00000001 | 0x00000002 | 0x00000004,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (volume.IsInvalid)
            throw new IOException($"Could not open recovery volume '{volumePath}' (Windows error {Marshal.GetLastWin32Error()}).");
        var fileId = new FILE_ID_DESCRIPTOR
        {
            Size = (uint)Marshal.SizeOf<FILE_ID_DESCRIPTOR>(),
            Type = 0,
            FileIdLow = ((ulong)expected.FileIndexHigh << 32) | expected.FileIndexLow,
            FileIdHigh = 0
        };
        var handle = OpenFileById(volume, ref fileId, ReadControl | (requireWriteDac ? WriteDac : 0), 0x00000001 | 0x00000002 | 0x00000004,
            IntPtr.Zero, FileFlagBackupSemantics);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is 2 or 3) return null;
            throw new IOException($"Could not reopen a granted directory by file identity (Windows error {error}).");
        }
        if (!GetFileInformationByHandle(handle, out var actual) || actual.VolumeSerialNumber != expected.VolumeSerial ||
            actual.FileIndexHigh != expected.FileIndexHigh || actual.FileIndexLow != expected.FileIndexLow)
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    private static SafeFileHandle OpenDirectoryIdentityHandle(string path, bool requireWriteDac = true)
    {
        var handle = CreateFileW(path, ReadControl | (requireWriteDac ? WriteDac : 0) | 0x00000080, 0x00000001 | 0x00000002 | 0x00000004,
            IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Could not open directory identity for '{path}' (Windows error {error}).", new System.ComponentModel.Win32Exception(error));
        }
        try
        {
            if (GetFileInformationByHandle(handle, out var info)) EnsureDirectoryHandle(info, path);
            else throw new IOException($"Could not inspect directory identity for '{path}'.");
        }
        catch { handle.Dispose(); throw; }
        return handle;
    }

    private static void EnsureDirectoryHandle(BY_HANDLE_FILE_INFORMATION information, string path)
    {
        if ((information.FileAttributes & (uint)FileAttributes.Directory) == 0 ||
            (information.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"Granted path is not a regular directory: {path}");
    }

    private static bool IsBrokerStillRunning(SandboxRecoveryJournal journal)
    {
        try
        {
            using var process = Process.GetProcessById(journal.BrokerProcessId);
            return process.StartTime.ToUniversalTime().Ticks == journal.BrokerStartUtcTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static (string Application, string CommandLine) BuildCommandLine(string command, IReadOnlyList<string> arguments)
    {
        if (arguments.Any(argument => argument is null || argument.Any(char.IsControl)))
            throw new InvalidOperationException("Plugin arguments cannot contain control characters.");
        var extension = Path.GetExtension(command);
        if (!extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            return (command, string.Join(" ", new[] { command }.Concat(arguments).Select(QuoteWindowsArgument)));

        // cmd.exe has its own metacharacter expansion rules. Reject shell operators and expansion
        // characters instead of trying to reinterpret a user-controlled command string.
        if (arguments.Any(argument => argument.IndexOfAny(['&', '|', '<', '>', '^', '%', '!', '"', '\r', '\n']) >= 0) ||
            command.IndexOfAny(['&', '|', '<', '>', '^', '%', '!', '"', '\r', '\n']) >= 0)
            throw new InvalidOperationException("Batch plugin commands or arguments contain unsupported shell metacharacters.");

        var commandInterpreter = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var inner = $"\"{command}\"" + string.Concat(arguments.Select(argument => $" \"{argument}\""));
        return (commandInterpreter, $"\"{commandInterpreter}\" /d /s /c \"{inner}\"");
    }

    private static string QuoteWindowsArgument(string argument)
    {
        var result = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }
            if (character == '"')
            {
                result.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }
            result.Append('\\', backslashes).Append(character);
            backslashes = 0;
        }
        result.Append('\\', backslashes * 2).Append('"');
        return result.ToString();
    }

    private static IntPtr BuildEnvironmentBlock(IReadOnlyDictionary<string, string> values)
    {
        var content = string.Join('\0', values.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";
        return Marshal.StringToHGlobalUni(content);
    }

    private static void EnsureNoReparsePoints(string path)
    {
        var current = Path.GetPathRoot(path) ?? throw new InvalidOperationException("The plugin path has no root.");
        foreach (var segment in path[current.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                     .Where(segment => segment.Length > 0))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Plugin executable and working-directory paths cannot contain reparse points.");
        }
    }

    private sealed record TemporaryDirectoryAccess(string Path, SafeFileHandle Handle, FileSystemAccessRule Rule);

    private static void GrantDirectoryAccess(IntPtr sid, PluginResourceGrant grant, List<TemporaryDirectoryAccess> owner,
        IReadOnlyDictionary<string, RecoveryDirectory> expectedDirectories)
    {
        if (string.IsNullOrWhiteSpace(grant.Target) || !Path.IsPathFullyQualified(grant.Target))
            throw new InvalidOperationException("Granted plugin directories must be absolute paths.");
        var path = Path.GetFullPath(grant.Target!);
        if (!Directory.Exists(path))
            throw new InvalidOperationException($"Granted plugin directory does not exist: {path}");
        EnsureNoReparsePoints(path);
        var identity = new SecurityIdentifier(sid);
        var root = Path.GetPathRoot(path)!;
        var parent = Directory.GetParent(path)?.FullName;
        var parents = new Stack<string>();
        while (parent is not null && !parent.Equals(root, StringComparison.OrdinalIgnoreCase) &&
               !parent.Equals(Path.Combine(root, "Users"), StringComparison.OrdinalIgnoreCase))
        {
            parents.Push(parent);
            parent = Directory.GetParent(parent)?.FullName;
        }
        try
        {
            while (parents.TryPop(out var parentPath))
            {
                if (DirectoryGrantsAllAppContainersTraversal(parentPath)) continue;
                var traversalRule = new FileSystemAccessRule(identity,
                    FileSystemRights.Traverse | FileSystemRights.ReadAttributes,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow);
                try { AddTemporaryDirectoryRule(parentPath, traversalRule, owner, expectedDirectories[parentPath]); }
                catch (UnauthorizedAccessException) { /* Existing parent permissions may already allow traversal. */ }
            }

            var rights = grant.Kind == PluginResourceKind.DirectoryRead
                ? FileSystemRights.ReadAndExecute
                : FileSystemRights.Modify;
            var rule = new FileSystemAccessRule(identity, rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow);
            AddTemporaryDirectoryRule(path, rule, owner, expectedDirectories[path]);
        }
        catch
        {
            throw;
        }
    }

    private static void EnsureDescendantsHaveRestorableDacls(string root)
    {
        const int maxEntries = 100_000;
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(root));
        var visited = 0;
        while (pending.TryPop(out var path))
        {
            if (++visited > maxEntries)
                throw new InvalidOperationException("The granted directory tree is too large to validate safely.");
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Granted directory trees cannot contain reparse points.");
            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : new FileInfo(path);
            var descriptorBytes = info switch
            {
                DirectoryInfo directory => directory.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm(),
                FileInfo file => file.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm(),
                _ => throw new InvalidOperationException("Could not inspect a granted directory tree entry.")
            };
            var descriptor = new RawSecurityDescriptor(descriptorBytes, 0);
            EnsureRestorableDacl(descriptor);
            if ((attributes & FileAttributes.Directory) != 0)
                foreach (var child in Directory.EnumerateFileSystemEntries(path)) pending.Push(child);
        }
    }

    private static void EnsureRestorableDacl(RawSecurityDescriptor descriptor)
    {
        if (descriptor.DiscretionaryAcl is null)
            throw new InvalidOperationException("Directory grants cannot target trees containing objects with a null DACL, because revoking an inherited grant would change their access state.");
    }

    private static void AddTemporaryDirectoryRule(string path, FileSystemAccessRule rule,
        List<TemporaryDirectoryAccess> rules, RecoveryDirectory expected)
    {
        EnsureNoReparsePoints(path);
        var handle = CreateDirectorySecurityHandle(path);
        try
        {
            if (!GetFileInformationByHandle(handle, out var info) || info.VolumeSerialNumber != expected.VolumeSerial ||
                info.FileIndexHigh != expected.FileIndexHigh || info.FileIndexLow != expected.FileIndexLow)
                throw new IOException("A granted directory changed after its recovery identity was journaled.");
            UpdateDirectoryAccess(handle, rule, add: true);
            rules.Add(new TemporaryDirectoryAccess(path, handle, rule));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static bool DirectoryGrantsAllAppContainersTraversal(string path)
    {
        var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);
        const string allAppContainersSid = "S-1-15-2-1";
        var required = FileSystemRights.Traverse | FileSystemRights.ReadAttributes;
        return security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
            rule.AccessControlType == AccessControlType.Allow &&
            rule.IdentityReference is SecurityIdentifier sid && sid.Value == allAppContainersSid &&
            (rule.FileSystemRights & required) == required);
    }

    private static void RevokeDirectoryAccess(TemporaryDirectoryAccess access)
    {
        try { UpdateDirectoryAccess(access.Handle, access.Rule, add: false); }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new UnauthorizedAccessException(
                $"Windows denied removing an AppContainer grant from directory '{access.Path}': {exception.Message}", exception);
        }
    }

    private static SafeFileHandle CreateDirectorySecurityHandle(string path)
    {
        var handle = CreateFileW(path, ReadControl | WriteDac, 0x00000001 | 0x00000002 | 0x00000004,
            IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new UnauthorizedAccessException($"Windows denied opening a directory ACL handle for '{path}' (error {error}).");
        }
        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw new IOException($"Could not inspect directory ACL handle for '{path}' (error {Marshal.GetLastWin32Error()}).");
            EnsureDirectoryHandle(info, path);
        }
        catch { handle.Dispose(); throw; }
        return handle;
    }

    private static void UpdateDirectoryAccess(SafeFileHandle handle, FileSystemAccessRule rule, bool add)
    {
        UpdateDirectorySecurity(handle, security =>
        {
            if (add) security.AddAccessRule(rule);
            else security.RemoveAccessRuleSpecific(rule);
        });
    }

    private static void UpdateDirectorySecurity(SafeFileHandle handle, Action<DirectorySecurity> update, TimeSpan? mutexTimeout = null)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException($"Could not identify a directory ACL handle (Windows error {Marshal.GetLastWin32Error()}).");
        var mutexName = $@"Local\Axis.PluginAcl.{info.VolumeSerialNumber:X8}.{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
        using var mutex = new Mutex(false, mutexName);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(mutexTimeout ?? TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new TimeoutException("Timed out waiting to update a plugin directory ACL.");
            var security = ReadDirectorySecurity(handle);
            update(security);
            WriteDirectorySecurity(handle, security);
        }
        finally { if (acquired) mutex.ReleaseMutex(); }
    }

    private static DirectorySecurity ReadDirectorySecurity(SafeFileHandle handle)
    {
        var result = GetSecurityInfo(handle.DangerousGetHandle(), SeFileObject, DaclSecurityInformation,
            IntPtr.Zero, IntPtr.Zero, out _, IntPtr.Zero, out var descriptor);
        if (result != 0)
            throw new UnauthorizedAccessException($"Could not read a granted directory ACL (Windows error {result}).");
        try
        {
            var descriptorBytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, descriptorBytes, 0, descriptorBytes.Length);
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorBinaryForm(descriptorBytes);
            return security;
        }
        finally { _ = LocalFree(descriptor); }
    }

    private static void WriteDirectorySecurity(SafeFileHandle handle, DirectorySecurity security)
    {
        var updated = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (updated.DiscretionaryAcl is null)
            throw new UnauthorizedAccessException("The directory has no DACL to update.");
        var aclBytes = new byte[updated.DiscretionaryAcl.BinaryLength];
        updated.DiscretionaryAcl.GetBinaryForm(aclBytes, 0);
        var acl = Marshal.AllocHGlobal(aclBytes.Length);
        try
        {
            Marshal.Copy(aclBytes, 0, acl, aclBytes.Length);
            var result = SetSecurityInfo(handle.DangerousGetHandle(), SeFileObject, DaclSecurityInformation,
                IntPtr.Zero, IntPtr.Zero, acl, IntPtr.Zero);
            if (result != 0)
                throw new UnauthorizedAccessException($"Could not update a granted directory ACL (Windows error {result}).");
        }
        finally { Marshal.FreeHGlobal(acl); }
    }

    private static void ConfigureNodeAppContainerPathResolution(string command, IDictionary<string, string> environment)
    {
        var executableName = Path.GetFileName(command);
        if (!executableName.Equals("node.exe", StringComparison.OrdinalIgnoreCase) &&
            !executableName.Equals("npx.cmd", StringComparison.OrdinalIgnoreCase) &&
            !executableName.Equals("npm.cmd", StringComparison.OrdinalIgnoreCase))
            return;

        const string pathResolutionOptions = "--preserve-symlinks --preserve-symlinks-main";
        environment.TryGetValue("NODE_OPTIONS", out var existingOptions);
        environment["NODE_OPTIONS"] = string.IsNullOrWhiteSpace(existingOptions)
            ? pathResolutionOptions
            : $"{existingOptions} {pathResolutionOptions}";
    }

    private static void ConfigureAppContainerProfileDirectories(IntPtr appContainerSid, string command, IDictionary<string, string> environment)
    {
        if (GetAppContainerFolderPath(new SecurityIdentifier(appContainerSid).Value, out var profilePathPointer) < 0 || profilePathPointer == IntPtr.Zero)
            throw new InvalidOperationException("Windows could not resolve the private AppContainer data directory.");
        string profilePath;
        try { profilePath = Marshal.PtrToStringUni(profilePathPointer) ?? throw new InvalidOperationException("Windows returned an invalid AppContainer data directory."); }
        finally { _ = CoTaskMemFree(profilePathPointer); }

        var temporaryDirectory = Path.Combine(profilePath, "Temp");
        Directory.CreateDirectory(temporaryDirectory);
        environment["LOCALAPPDATA"] = profilePath;
        environment["APPDATA"] = profilePath;
        environment["USERPROFILE"] = profilePath;
        environment["HOME"] = profilePath;
        environment["TEMP"] = temporaryDirectory;
        environment["TMP"] = temporaryDirectory;

        var executableName = Path.GetFileName(command);
        if (executableName.Equals("npx.cmd", StringComparison.OrdinalIgnoreCase) ||
            executableName.Equals("npm.cmd", StringComparison.OrdinalIgnoreCase))
        {
            if (!environment.TryGetValue("NPM_CONFIG_CACHE", out var npmCache) || string.IsNullOrWhiteSpace(npmCache))
            {
                npmCache = Path.Combine(profilePath, "npm-cache");
                environment["NPM_CONFIG_CACHE"] = npmCache;
                Directory.CreateDirectory(npmCache);
            }
            environment["NPM_CONFIG_PREFIX"] = Path.Combine(profilePath, "npm-prefix");
            environment["NPM_CONFIG_LOCAL_PREFIX"] = Path.Combine(profilePath, "npm-prefix");
            Directory.CreateDirectory(environment["NPM_CONFIG_PREFIX"]);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_CAPABILITIES { public IntPtr AppContainerSid; public IntPtr Capabilities; public uint CapabilityCount; public uint Reserved; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public uint Cb; public IntPtr Reserved; public IntPtr Desktop; public IntPtr Title;
        public uint X; public uint Y; public uint XSize; public uint YSize; public uint XCountChars; public uint YCountChars;
        public uint FillAttribute; public uint Flags; public ushort ShowWindow; public ushort Reserved2Size;
        public IntPtr Reserved2; public IntPtr StdInput; public IntPtr StdOutput; public IntPtr StdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr AttributeList; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr Process; public IntPtr Thread; public uint ProcessId; public uint ThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FILE_ID_DESCRIPTOR
    {
        public uint Size;
        public int Type;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit; public long PerJobUserTimeLimit; public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize; public UIntPtr MaximumWorkingSetSize; public uint ActiveProcessLimit;
        public UIntPtr Affinity; public uint PriorityClass; public uint SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS { public ulong ReadOperationCount; public ulong WriteOperationCount; public ulong OtherOperationCount; public ulong ReadTransferCount; public ulong WriteTransferCount; public ulong OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit; public UIntPtr JobMemoryLimit; public UIntPtr PeakProcessMemoryUsed; public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] private static extern int CreateAppContainerProfile(string appContainerName, string displayName, string description, IntPtr capabilities, uint capabilityCount, out IntPtr appContainerSid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] private static extern int DeriveAppContainerSidFromAppContainerName(string appContainerName, out IntPtr appContainerSid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] private static extern int GetAppContainerFolderPath(string appContainerSid, out IntPtr path);
    [DllImport("ole32.dll")] private static extern int CoTaskMemFree(IntPtr memory);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] private static extern int DeleteAppContainerProfile(string appContainerName);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ConvertStringSidToSid(string stringSid, out IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr FreeSid(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityInfo(IntPtr handle, int objectType, uint securityInfo, IntPtr owner, IntPtr group, out IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);
    [DllImport("advapi32.dll")] private static extern uint SetSecurityInfo(IntPtr handle, int objectType, uint securityInfo, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(IntPtr securityDescriptor);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetStdHandle(uint handle);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int attributeCount, uint flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, uint attribute, IntPtr value, int size, IntPtr previousValue, IntPtr returnSize);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory, ref STARTUPINFOEX startupInfo, out PROCESS_INFORMATION processInformation);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle OpenFileById(SafeFileHandle volume, ref FILE_ID_DESCRIPTOR fileId, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint flagsAndAttributes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(IntPtr job, uint informationClass, IntPtr information, uint informationLength);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateJobObject(IntPtr job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out BY_HANDLE_FILE_INFORMATION information);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}
