using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Contracts.Platform;
using Axis.Core.Contracts.Plugins;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>Hosts Axis's existing tools in an isolated MCP helper and brokers calls back to the gateway-owned tools.</summary>
public sealed class BuiltinMcpToolHost(IBrokeredPluginProcessLauncher launcher, IReadOnlyList<ITool> tools) : IAsyncDisposable
{
    public const string PluginId = "axis.builtin.tools";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private BuiltinSession? _session;

    internal static bool IsBrokerRequestAuthorized(ITool? activeTool, bool requestConsumed, JsonElement activeArguments, BuiltinMcpBrokerRequest request) =>
        activeTool is not null && !requestConsumed &&
        string.Equals(activeTool.Definition.Name, request.Name, StringComparison.OrdinalIgnoreCase) &&
        JsonSerializer.Serialize(activeArguments) == JsonSerializer.Serialize(request.Arguments);

    public bool IsRunning => _session?.State == PluginState.Running;

    public async Task<IReadOnlyList<PluginTool>> StartAsync(string helperAssembly, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is { State: PluginState.Running }) return _session.GetDiscoveredTools();
            _session = await BuiltinSession.StartAsync(launcher, tools, helperAssembly, cancellationToken).ConfigureAwait(false);
            return _session.GetDiscoveredTools();
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
            _session = null;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    private sealed class BuiltinSession : IPluginSession
    {
        private readonly IBrokeredPluginProcess _process;
        private readonly McpClient _client;
        private readonly IClientTransport _transport;
        private readonly Dictionary<string, ITool> _toolsByName;
        private readonly Dictionary<string, McpClientTool> _remote;
        private readonly IReadOnlyList<PluginTool> _wrappers;
        private readonly Task _brokerLoop;
        private readonly Task _standardErrorDrain;
        private readonly SemaphoreSlim _callGate = new(1, 1);
        private ITool? _activeTool;
        private JsonElement _activeArguments;
        private CancellationToken _activeCancellationToken;
        private bool _requestConsumed;
        private int _disposed;

        private BuiltinSession(IBrokeredPluginProcess process, McpClient client, IClientTransport transport,
            IReadOnlyList<ITool> tools, IList<McpClientTool> remote)
        {
            _process = process;
            _client = client;
            _transport = transport;
            _toolsByName = tools.ToDictionary(tool => tool.Definition.Name, StringComparer.OrdinalIgnoreCase);
            _remote = remote.ToDictionary(tool => tool.Name, StringComparer.OrdinalIgnoreCase);
            _standardErrorDrain = DrainStandardErrorAsync(process.StandardError);
            var permissions = tools.Select(tool => new PluginPermission(tool.Definition.Name, tool.Definition.Risk)).ToArray();
            var classifications = tools.Select(tool => new PluginToolClassification(tool.Definition.Name, tool.Definition.Risk,
                tool.Definition.ExternalDataArguments)).ToArray();
            Manifest = new PluginManifest(PluginId, "Axis built-in tools", "1.0.0", "Existing Axis tools served by a brokered MCP helper.",
                new PluginProcessLaunchSpec("Axis", Array.Empty<string>()), permissions, "mcp", classifications);
            _wrappers = remote.Select(tool => new PluginTool(this, tool.ProtocolTool)).ToArray();
            Tools = _wrappers.Select(tool => tool.Definition).ToArray();
            _brokerLoop = BrokerLoopAsync();
        }

        public PluginManifest Manifest { get; }
        public PluginState State => _process.HasExited ? PluginState.Faulted : PluginState.Running;
        public IReadOnlyList<ToolDefinition> Tools { get; }
        public IReadOnlyList<PluginTool> GetDiscoveredTools() => _wrappers;

        public static async Task<BuiltinSession> StartAsync(IBrokeredPluginProcessLauncher launcher, IReadOnlyList<ITool> tools,
            string helperAssembly, CancellationToken cancellationToken)
        {
            if (tools.Count == 0) throw new InvalidOperationException("There are no built-in tools to expose.");
            var process = await launcher.StartBuiltinMcpServerAsync(PluginId, helperAssembly, cancellationToken).ConfigureAwait(false);
            var standardErrorDrain = DrainStandardErrorAsync(process.StandardError);
            McpClient? client = null;
            IClientTransport? transport = null;
            try
            {
                if (!process.IsSandboxed) throw new UnauthorizedAccessException("The built-in MCP helper is not sandboxed.");
                var descriptors = tools.Select(tool => new BuiltinMcpToolDescriptor(tool.Definition.Name, tool.Definition.Description,
                    CreateSchema(tool.Definition))).ToArray();
                await BuiltinMcpBrokerProtocol.WriteAsync(process.BrokerInput, new BuiltinMcpBrokerInitialization(descriptors), cancellationToken).ConfigureAwait(false);
                transport = new StreamClientTransport(process.StandardInput, process.StandardOutput);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token).ConfigureAwait(false);
                var remote = await client.ListToolsAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                if (remote.Count != tools.Count || remote.Any(item => tools.All(tool => !string.Equals(tool.Definition.Name, item.Name, StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidOperationException("The built-in MCP helper exposed an unexpected tool set.");
                return new BuiltinSession(process, client, transport, tools, remote);
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(); } catch { }
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                if (client is not null) try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
                if (transport is IDisposable disposable) try { disposable.Dispose(); } catch { }
                try { await standardErrorDrain.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                await process.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public async Task<ToolResult> InvokeToolAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken)
        {
            if (!_remote.TryGetValue(toolName, out var remote) || !_toolsByName.TryGetValue(toolName, out var tool))
                return ToolResult.Failure("plugin_tool_not_discovered", "The built-in MCP helper did not advertise this tool.");
            if (State != PluginState.Running) return ToolResult.Failure("plugin_not_running", "The built-in MCP helper is not running.");
            await _callGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _activeTool = tool;
                _activeArguments = arguments.Clone();
                _activeCancellationToken = cancellationToken;
                _requestConsumed = false;
                var values = arguments.EnumerateObject().ToDictionary(item => item.Name, item => (object?)item.Value.Clone(), StringComparer.Ordinal);
                var result = await remote.CallAsync(values, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (result.IsError == true) return ToolResult.Failure("builtin_mcp_call_failed", "The Axis broker rejected or failed this tool call.", true);
                try
                {
                    var text = (result.Content?.OfType<TextContentBlock>().SingleOrDefault()?.Text) ?? "";
                    var response = JsonSerializer.Deserialize<BuiltinMcpBrokerResponse>(text);
                    if (response is null || !response.Succeeded) return ToolResult.Failure(response?.ErrorCode ?? "builtin_mcp_call_failed", response?.Content ?? "Invalid broker response.", response?.StopTurn ?? true);
                    return new ToolResult(true, response.Content);
                }
                catch (JsonException) { return ToolResult.Failure("builtin_mcp_protocol_error", "The Axis broker returned an invalid response.", true); }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception) { return ToolResult.Failure("builtin_mcp_transport_error", exception.Message, true); }
            finally { _activeTool = null; _activeArguments = default; _activeCancellationToken = default; _callGate.Release(); }
        }

        private async Task BrokerLoopAsync()
        {
            try
            {
                while (!_process.HasExited)
                {
                    var request = await BuiltinMcpBrokerProtocol.ReadAsync<BuiltinMcpBrokerRequest>(_process.BrokerOutput, CancellationToken.None).ConfigureAwait(false);
                    if (request is null) return;
                    BuiltinMcpBrokerResponse response;
                    var tool = _activeTool;
                    if (!IsBrokerRequestAuthorized(tool, _requestConsumed, _activeArguments, request))
                        response = new(request.Id, false, "No matching authorized Axis tool call is active.", "broker_call_denied", true);
                    else
                    {
                        _requestConsumed = true;
                        try
                        {
                            var result = await tool!.InvokeAsync(request.Arguments, _activeCancellationToken).ConfigureAwait(false);
                            response = System.Text.Encoding.UTF8.GetByteCount(result.Content) > 256 * 1024
                                ? new(request.Id, false, "The Axis tool result exceeded the 256 KB limit.", "builtin_tool_result_too_large", true)
                                : new(request.Id, result.Succeeded, result.Content, result.ErrorCode, result.StopTurnOnFailure);
                        }
                        catch (Exception exception) { response = new(request.Id, false, exception.Message, "tool_execution_failed", true); }
                    }
                    await BuiltinMcpBrokerProtocol.WriteAsync(_process.BrokerInput, response, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private static JsonElement CreateSchema(ToolDefinition definition)
        {
            var properties = new Dictionary<string, object?>();
            foreach (var (name, type) in definition.InputSchema.Properties)
                properties[name] = new Dictionary<string, string> { ["type"] = type switch
                {
                    ToolValueType.String => "string", ToolValueType.Integer => "integer", ToolValueType.Number => "number",
                    ToolValueType.Boolean => "boolean", ToolValueType.Object => "object", ToolValueType.Array => "array",
                    _ => throw new ArgumentOutOfRangeException(nameof(type))
                } };
            return JsonSerializer.SerializeToElement(new { type = "object", properties, required = definition.InputSchema.Required, additionalProperties = definition.InputSchema.AllowAdditionalProperties });
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { if (!_process.HasExited) _process.Kill(); } catch { }
            try { await _process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            try { await _client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            if (_transport is IDisposable disposable) try { disposable.Dispose(); } catch { }
            try { await _brokerLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            try { await _standardErrorDrain.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            await _process.DisposeAsync().ConfigureAwait(false);
        }

        private static async Task DrainStandardErrorAsync(Stream stream)
        {
            try { await stream.CopyToAsync(Stream.Null, CancellationToken.None).ConfigureAwait(false); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }
    }
}
