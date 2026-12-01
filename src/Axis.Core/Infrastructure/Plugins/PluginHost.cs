using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Contracts.Plugins;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>Starts stdio JSON-RPC plugin processes and verifies each call against grants.</summary>
public sealed class PluginHost : IPluginHost, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, PluginSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IPluginSession> StartAsync(PluginManifest manifest, IReadOnlyCollection<PluginPermissionGrant> grantedPermissions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(grantedPermissions);
        PluginManifestValidator.Validate(manifest);
        var decision = PluginPermissionEvaluator.EvaluateInstallation(manifest.Id, manifest.RequiredPermissions, grantedPermissions);
        if (decision.IsProhibited || decision.RequiresUserApproval)
            throw new UnauthorizedAccessException(decision.Reason);
        var session = await PluginSession.StartAsync(manifest, cancellationToken).ConfigureAwait(false);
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
        foreach (var session in _sessions.Values)
            await session.DisposeAsync().ConfigureAwait(false);
        _sessions.Clear();
    }

    private sealed class PluginSession : IPluginSession
    {
        private readonly Process _process;
        private readonly SemaphoreSlim _requestGate = new(1, 1);
        private int _nextId;
        private int _disposed;
        private PluginState _state = PluginState.Running;

        private PluginSession(PluginManifest manifest, Process process) { Manifest = manifest; _process = process; }
        public PluginManifest Manifest { get; }
        public PluginState State => _process.HasExited ? PluginState.Faulted : _state;
        public IReadOnlyList<ToolDefinition> Tools => Manifest.Tools;

        public static async Task<PluginSession> StartAsync(PluginManifest manifest, CancellationToken cancellationToken)
        {
            var start = new ProcessStartInfo
            {
                FileName = manifest.Launch.Command,
                WorkingDirectory = manifest.Launch.WorkingDirectory ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in manifest.Launch.Arguments) start.ArgumentList.Add(argument);
            if (manifest.Launch.EnvironmentVariables is not null)
                foreach (var (key, value) in manifest.Launch.EnvironmentVariables) start.Environment[key] = value;
            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            try
            {
                if (!process.Start()) throw new InvalidOperationException("Plugin process did not start.");
                var session = new PluginSession(manifest, process);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                using var response = await session.SendRequestAsync("initialize", new { protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "Axis", version = "0.1.0" } }, timeout.Token).ConfigureAwait(false);
                if (response.RootElement.TryGetProperty("error", out var error))
                    throw new InvalidOperationException($"Plugin initialization failed: {error}");
                if (!response.RootElement.TryGetProperty("result", out var initialized) ||
                    !initialized.TryGetProperty("protocolVersion", out var version) || version.GetString() != "2025-03-26")
                    throw new InvalidOperationException("Plugin returned an unsupported MCP protocol version.");
                using var initializedNotification = await session.SendNotificationAsync("notifications/initialized", new { }, timeout.Token).ConfigureAwait(false);
                using var listed = await session.SendRequestAsync("tools/list", new { }, timeout.Token).ConfigureAwait(false);
                if (!listed.RootElement.TryGetProperty("result", out var listedResult) || !listedResult.TryGetProperty("tools", out var pluginTools) || pluginTools.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("Plugin did not return a valid MCP tools/list result.");
                var declared = manifest.Tools.ToDictionary(tool => tool.Name, StringComparer.OrdinalIgnoreCase);
                foreach (var remoteTool in pluginTools.EnumerateArray())
                {
                    if (!remoteTool.TryGetProperty("name", out var name) || name.GetString() is not { } remoteName ||
                        !declared.TryGetValue(remoteName, out var expected))
                        throw new InvalidOperationException("Plugin exposed a tool that was not declared in its manifest.");
                    if (!remoteTool.TryGetProperty("inputSchema", out var inputSchema) || inputSchema.ValueKind != JsonValueKind.Object)
                        throw new InvalidOperationException($"Plugin tool '{remoteName}' has no valid input schema.");
                    ValidateRemoteSchema(inputSchema, expected);
                }
                if (pluginTools.GetArrayLength() != manifest.Tools.Count)
                    throw new InvalidOperationException("Plugin MCP tool list does not match the manifest.");
                return session;
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                process.Dispose();
                throw;
            }
        }

        public async Task<ToolResult> InvokeToolAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken)
        {
            if (!Manifest.Tools.Any(tool => string.Equals(tool.Name, toolName, StringComparison.OrdinalIgnoreCase)))
                return ToolResult.Failure("plugin_tool_not_declared", "The plugin did not declare this tool.");
            try
            {
                using var response = await SendRequestAsync("tools/call", new { name = toolName, arguments }, cancellationToken).ConfigureAwait(false);
                if (response.RootElement.TryGetProperty("error", out var error))
                    return ToolResult.Failure("plugin_error", error.ToString());
                var result = response.RootElement.TryGetProperty("result", out var value) ? value : response.RootElement;
                if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
                    return ToolResult.Failure("plugin_error", result.ToString());
                return ToolResult.Success(result.ToString());
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception) { _state = PluginState.Faulted; return ToolResult.Failure("plugin_transport_error", exception.Message, stopTurn: true); }
        }

        private async Task<JsonDocument> SendRequestAsync(string method, object parameters, CancellationToken cancellationToken)
        {
            await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (State != PluginState.Running) throw new InvalidOperationException("Plugin process is not running.");
                var id = Interlocked.Increment(ref _nextId);
                var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
                await _process.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
                await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                while (true)
                {
                    var line = await _process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line is null) throw new EndOfStreamException("Plugin closed its output stream.");
                    using var message = JsonDocument.Parse(line);
                    if (message.RootElement.TryGetProperty("id", out var responseId) && responseId.TryGetInt32(out var value) && value == id)
                        return JsonDocument.Parse(line);
                    if (message.RootElement.TryGetProperty("method", out _)) continue;
                }
            }
            finally { _requestGate.Release(); }
        }

        private async Task<JsonDocument> SendNotificationAsync(string method, object parameters, CancellationToken cancellationToken)
        {
            var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters });
            await _process.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            return JsonDocument.Parse("{}");
        }

        private static void ValidateRemoteSchema(JsonElement schema, ToolDefinition declared)
        {
            if (!schema.TryGetProperty("type", out var type) || type.GetString() != "object")
                throw new InvalidOperationException($"Plugin tool '{declared.Name}' schema must be an object.");
            if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"Plugin tool '{declared.Name}' schema has no properties.");
            var remoteProperties = properties.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
            if (remoteProperties.Count != declared.InputSchema.Properties.Count)
                throw new InvalidOperationException($"Plugin tool '{declared.Name}' schema does not match its manifest.");
            foreach (var (name, expectedType) in declared.InputSchema.Properties)
            {
                if (!remoteProperties.TryGetValue(name, out var remote) || !remote.TryGetProperty("type", out var typeNode) ||
                    !string.Equals(typeNode.GetString(), JsonType(expectedType), StringComparison.Ordinal))
                    throw new InvalidOperationException($"Plugin tool '{declared.Name}' schema does not match its manifest.");
            }
            if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.True && !declared.InputSchema.AllowAdditionalProperties)
                throw new InvalidOperationException($"Plugin tool '{declared.Name}' allows undeclared arguments.");
            var required = new HashSet<string>(StringComparer.Ordinal);
            if (schema.TryGetProperty("required", out var requiredNode) && requiredNode.ValueKind == JsonValueKind.Array)
                foreach (var item in requiredNode.EnumerateArray())
                    if (item.GetString() is { } name) required.Add(name);
            if (!required.SetEquals(declared.InputSchema.Required))
                throw new InvalidOperationException($"Plugin tool '{declared.Name}' required arguments do not match its manifest.");
        }

        private static string JsonType(ToolValueType type) => type switch
        {
            ToolValueType.String => "string", ToolValueType.Integer => "integer", ToolValueType.Number => "number",
            ToolValueType.Boolean => "boolean", ToolValueType.Object => "object", ToolValueType.Array => "array",
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _state = PluginState.Stopped;
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); } catch (OperationCanceledException) { }
            _process.Dispose();
            _requestGate.Dispose();
        }

        public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));
    }
}
