using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Axis.Core.Contracts.Plugins;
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
            return await RunAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            try { Console.Error.WriteLine($"Axis plugin broker refused launch: {exception.GetType().Name}: {exception.Message}"); }
            catch (IOException) { }
            return 126;
        }
    }

    private static Task<int> RunAsync(PluginBrokerRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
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
        var appContainerSid = CreateProfile(profileName);
        var temporaryAccess = new List<(string Path, FileSystemAccessRule Rule)>();
        IntPtr capabilitySid = IntPtr.Zero;
        IntPtr capabilityArray = IntPtr.Zero;
        IntPtr attributeList = IntPtr.Zero;
        IntPtr securityCapabilities = IntPtr.Zero;
        IntPtr handleArray = IntPtr.Zero;
        IntPtr environment = IntPtr.Zero;
        IntPtr job = IntPtr.Zero;
        PROCESS_INFORMATION processInfo = default;
        var stdHandlesClosed = false;
        var attributeListInitialized = false;
        var processResumed = false;
        Exception? cleanupFailure = null;

        try
        {
            var hasNetwork = request.ResourceGrants.Any(grant => grant.Kind == PluginResourceKind.InternetClient);
            foreach (var grant in request.ResourceGrants.Where(grant => grant.Kind is PluginResourceKind.DirectoryRead or PluginResourceKind.DirectoryWrite))
                temporaryAccess.Add(GrantDirectoryAccess(appContainerSid, grant));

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
            var stderr = GetStdHandle(StdErrorHandle);
            if (stdin == IntPtr.Zero || stdout == IntPtr.Zero || stderr == IntPtr.Zero ||
                stdin == new IntPtr(-1) || stdout == new IntPtr(-1) || stderr == new IntPtr(-1))
                throw new InvalidOperationException("The trusted broker requires inherited MCP stdio handles.");

            var handles = new[] { stdin, stdout, stderr };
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
                    StdOutput = stdout,
                    StdError = stderr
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

            // The MCP server inherited duplicate handles. Close the broker copies so the SDK observes
            // EOF when the server exits, and so a killed broker cannot keep the pipes alive.
            foreach (var handle in handles)
                _ = CloseHandle(handle);
            stdHandlesClosed = true;
            _ = WaitForSingleObject(processInfo.Process, uint.MaxValue);
            if (!GetExitCodeProcess(processInfo.Process, out var exitCode))
                return Task.FromResult(126);
            return Task.FromResult(unchecked((int)exitCode));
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
            if (job != IntPtr.Zero)
                _ = CloseHandle(job);
            if (!stdHandlesClosed)
            {
                // Keep parent std handles open only if process creation failed before ownership transfer.
            }
            foreach (var (path, rule) in temporaryAccess.AsEnumerable().Reverse())
            {
                try { RevokeDirectoryAccess(path, rule); }
                catch (Exception exception) { cleanupFailure ??= exception; }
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
            if (cleanupFailure is not null)
                throw new InvalidOperationException("Plugin sandbox cleanup was incomplete.", cleanupFailure);
        }
    }

    private static IntPtr CreateProfile(string profileName)
    {
        var result = CreateAppContainerProfile(profileName, "Axis MCP plugin", "Ephemeral sandbox for an Axis MCP plugin.",
            IntPtr.Zero, 0, out var sid);
        if (result < 0)
            throw new InvalidOperationException($"Could not create the AppContainer profile (HRESULT 0x{result:X8}).");
        return sid;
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

    private static (string Path, FileSystemAccessRule Rule) GrantDirectoryAccess(IntPtr sid, PluginResourceGrant grant)
    {
        if (string.IsNullOrWhiteSpace(grant.Target) || !Path.IsPathFullyQualified(grant.Target))
            throw new InvalidOperationException("Granted plugin directories must be absolute paths.");
        var path = Path.GetFullPath(grant.Target!);
        if (!Directory.Exists(path))
            throw new InvalidOperationException($"Granted plugin directory does not exist: {path}");
        EnsureNoReparsePoints(path);
        var rights = grant.Kind == PluginResourceKind.DirectoryRead
            ? FileSystemRights.ReadAndExecute
            : FileSystemRights.ReadAndExecute | FileSystemRights.Write;
        var rule = new FileSystemAccessRule(new SecurityIdentifier(sid), rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow);
        var directoryInfo = new DirectoryInfo(path);
        var security = directoryInfo.GetAccessControl();
        security.AddAccessRule(rule);
        try { directoryInfo.SetAccessControl(security); }
        catch (UnauthorizedAccessException exception)
        {
            throw new UnauthorizedAccessException(
                $"Windows denied adding an AppContainer grant to directory '{path}': {exception.Message}", exception);
        }
        return (path, rule);
    }

    private static void RevokeDirectoryAccess(string path, FileSystemAccessRule rule)
    {
        EnsureNoReparsePoints(path);
        var directoryInfo = new DirectoryInfo(path);
        var security = directoryInfo.GetAccessControl();
        security.RemoveAccessRuleSpecific(rule);
        try { directoryInfo.SetAccessControl(security); }
        catch (UnauthorizedAccessException exception)
        {
            throw new UnauthorizedAccessException(
                $"Windows denied removing an AppContainer grant from directory '{path}': {exception.Message}", exception);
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
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] private static extern int DeleteAppContainerProfile(string appContainerName);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ConvertStringSidToSid(string stringSid, out IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr FreeSid(IntPtr sid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetStdHandle(uint handle);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int attributeCount, uint flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, uint attribute, IntPtr value, int size, IntPtr previousValue, IntPtr returnSize);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory, ref STARTUPINFOEX startupInfo, out PROCESS_INFORMATION processInformation);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(IntPtr job, uint informationClass, IntPtr information, uint informationLength);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}
