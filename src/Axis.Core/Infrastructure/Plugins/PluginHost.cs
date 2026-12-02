using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Contracts.Platform;
using Axis.Core.Contracts.Plugins;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>Owns sandboxed MCP process sessions and exposes dynamic server tools.</summary>
public sealed class PluginHost(IPluginProcessLauncher processLauncher) : IPluginHost, IAsyncDisposable
{
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<string, PluginSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IPluginSession> StartAsync(PluginManifest manifest, IReadOnlyCollection<PluginPermissionGrant> grantedPermissions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(grantedPermissions);
        PluginManifestValidator.Validate(manifest);
        var availability = processLauncher.GetAvailability();
        if (!availability.IsAvailable)
            throw new PlatformNotSupportedException(availability.Reason ?? "A plugin process sandbox is unavailable on this platform.");
        var decision = PluginPermissionEvaluator.EvaluateInstallation(manifest.Id, manifest.RequiredPermissions, grantedPermissions);
        if (decision.IsProhibited || decision.RequiresUserApproval)
            throw new UnauthorizedAccessException(decision.Reason);

        var session = await PluginSession.StartAsync(manifest, processLauncher, cancellationToken).ConfigureAwait(false);
        if (!_sessions.TryAdd(manifest.Id, session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Plugin '{manifest.Id}' is already running.");
        }
        return session;
    }

    public async Task StopAsync(string pluginId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        if (_sessions.TryRemove(pluginId, out var session)) await session.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<IPluginSession> GetRunningSessions() => _sessions.Values.Cast<IPluginSession>().ToArray();

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _sessions.Values) await session.DisposeAsync().ConfigureAwait(false);
        _sessions.Clear();
    }

    private sealed class PluginSession : IPluginSession
    {
        private readonly IPluginProcess _process;
        private readonly McpClient _client;
        private readonly IClientTransport _transport;
        private readonly Dictionary<string, McpClientTool> _remoteTools;
        private readonly IReadOnlyList<PluginTool> _tools;
        private readonly Task _standardErrorDrain;
        private int _disposed;

        private PluginSession(PluginManifest manifest, IPluginProcess process, McpClient client,
            IClientTransport transport, IList<McpClientTool> remoteTools, Task standardErrorDrain)
        {
            Manifest = manifest;
            _process = process;
            _standardErrorDrain = standardErrorDrain;
            _client = client;
            _transport = transport;
            _remoteTools = remoteTools.ToDictionary(tool => tool.Name, StringComparer.OrdinalIgnoreCase);
            _tools = remoteTools.Select(tool => new PluginTool(this, tool.ProtocolTool)).ToArray();
            Tools = _tools.Select(tool => tool.Definition).ToArray();
        }

        public PluginManifest Manifest { get; }
        public PluginState State => _process.HasExited ? PluginState.Faulted : PluginState.Running;
        public IReadOnlyList<ToolDefinition> Tools { get; }
        public IReadOnlyList<PluginTool> GetDiscoveredTools() => _tools;
        public static async Task<PluginSession> StartAsync(PluginManifest manifest, IPluginProcessLauncher launcher, CancellationToken cancellationToken)
        {
            var process = await launcher.StartAsync(manifest, cancellationToken).ConfigureAwait(false);
            var standardErrorDrain = DrainStandardErrorAsync(process.StandardError);
            McpClient? client = null;
            IClientTransport? transport = null;
            try
            {
                if (!process.IsSandboxed)
                    throw new UnauthorizedAccessException("The platform launcher did not confirm that the plugin process is sandboxed.");
                transport = new StreamClientTransport(process.StandardInput, process.StandardOutput);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token).ConfigureAwait(false);
                var remoteTools = await client.ListToolsAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                if (remoteTools.Count == 0) throw new InvalidOperationException("The MCP server did not expose any tools.");
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var remoteTool in remoteTools)
                {
                    if (string.IsNullOrWhiteSpace(remoteTool.Name) || !names.Add(remoteTool.Name))
                        throw new InvalidOperationException("The MCP server exposed an empty or duplicate tool name.");
                    _ = PluginSchemaConverter.ToGatewaySchema(remoteTool.JsonSchema);
                }
                return new PluginSession(manifest, process, client, transport, remoteTools, standardErrorDrain);
            }
            catch
            {
                await CleanupProcessAsync(process).ConfigureAwait(false);
                if (client is not null) await TryBoundedAsync(() => client.DisposeAsync().AsTask()).ConfigureAwait(false);
                if (transport is IDisposable disposableTransport)
                    await TryBoundedAsync(() => Task.Run(disposableTransport.Dispose)).ConfigureAwait(false);
                await TryBoundedAsync(standardErrorDrain).ConfigureAwait(false);
                await TryBoundedAsync(() => process.DisposeAsync().AsTask()).ConfigureAwait(false);
                throw;
            }
        }

        public async Task<ToolResult> InvokeToolAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken)
        {
            if (!_remoteTools.TryGetValue(toolName, out var tool))
                return ToolResult.Failure("plugin_tool_not_discovered", "The MCP server did not advertise this tool.");
            if (State != PluginState.Running)
                return ToolResult.Failure("plugin_not_running", "The plugin process is not running.");
            try
            {
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in arguments.EnumerateObject()) values.Add(property.Name, property.Value.Clone());
                var result = await tool.CallAsync(values, cancellationToken: cancellationToken).ConfigureAwait(false);
                var serialized = JsonSerializer.Serialize(result);
                if (Encoding.UTF8.GetByteCount(serialized) > 256 * 1024)
                    return ToolResult.Failure("plugin_result_too_large", "The plugin result exceeded the 256 KB limit.", stopTurn: true);
                if (result.IsError == true)
                    return ToolResult.Failure("plugin_tool_failed", serialized, stopTurn: true);
                return ToolResult.Success(serialized);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception)
            {
                return ToolResult.Failure("plugin_transport_error", exception.Message, stopTurn: true);
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // End the child first. MCP transport disposal can wait for its reader,
            // and synchronous anonymous-pipe reads do not observe cancellation.
            await CleanupProcessAsync(_process).ConfigureAwait(false);
            await TryBoundedAsync(() => _client.DisposeAsync().AsTask()).ConfigureAwait(false);
            if (_transport is IDisposable disposableTransport)
                await TryBoundedAsync(() => Task.Run(disposableTransport.Dispose)).ConfigureAwait(false);
            await TryBoundedAsync(_standardErrorDrain).ConfigureAwait(false);
            await TryBoundedAsync(() => _process.DisposeAsync().AsTask()).ConfigureAwait(false);
        }

        private static async Task CleanupProcessAsync(IPluginProcess process)
        {
            try { if (!process.HasExited) process.Kill(); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(CleanupTimeout).ConfigureAwait(false); } catch { }
        }

        private static async Task TryBoundedAsync(Task task)
        {
            try { await task.WaitAsync(CleanupTimeout).ConfigureAwait(false); } catch { }
        }

        private static async Task TryBoundedAsync(Func<Task> operation)
        {
            try { await operation().WaitAsync(CleanupTimeout).ConfigureAwait(false); } catch { }
        }

        private static async Task DrainStandardErrorAsync(Stream standardError)
        {
            try { await standardError.CopyToAsync(Stream.Null, CancellationToken.None).ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
        }

        public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));
    }
}
