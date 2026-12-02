using System.Text.Json;
using System.Net.Sockets;
using Axis.Core.Infrastructure.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

return await RunAsync(args);

static async Task<int> RunAsync(string[] arguments)
{
    if (arguments.Length == 3 && arguments[0] == "--builtin-mcp-server" &&
        TryParseHandle(arguments[1], out var hostToChildHandle) && TryParseHandle(arguments[2], out var childToHostHandle))
    {
        await using var hostToChild = new FileStream(new SafeFileHandle(hostToChildHandle, ownsHandle: true), FileAccess.Read, 4096, isAsync: false);
        await using var childToHost = new FileStream(new SafeFileHandle(childToHostHandle, ownsHandle: true), FileAccess.Write, 4096, isAsync: false);
        return await RunMcpServerAsync(hostToChild, childToHost).ConfigureAwait(false);
    }

    if (arguments.Length != 1 || arguments[0] != "--builtin-mcp-server" ||
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AXIS_MCP_BROKER_SOCKET")) ||
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AXIS_MCP_BROKER_TOKEN")))
        return 2;

    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    try
    {
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Environment.GetEnvironmentVariable("AXIS_MCP_BROKER_SOCKET")!), CancellationToken.None).ConfigureAwait(false);
        await using var broker = new NetworkStream(socket, ownsSocket: true);
        await BuiltinMcpBrokerProtocol.WriteAsync(broker,
            new BuiltinMcpBrokerHello(Environment.GetEnvironmentVariable("AXIS_MCP_BROKER_TOKEN")!), CancellationToken.None).ConfigureAwait(false);
        return await RunMcpServerAsync(broker, broker).ConfigureAwait(false);
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Built-in MCP broker helper failed: {exception.GetType().Name}: {exception.Message}");
        socket.Dispose();
        return 3;
    }
}

static async Task<int> RunMcpServerAsync(Stream hostToChild, Stream childToHost)
{
    var initialization = await BuiltinMcpBrokerProtocol.ReadAsync<BuiltinMcpBrokerInitialization>(hostToChild, CancellationToken.None).ConfigureAwait(false);
    if (initialization is null || initialization.Tools.Count == 0)
        return 2;

    var tools = initialization.Tools.ToDictionary(tool => tool.Name, StringComparer.OrdinalIgnoreCase);
    var brokerGate = new SemaphoreSlim(1, 1);
    var builder = Host.CreateApplicationBuilder([]);
    builder.Logging.ClearProviders();
    builder.Services.AddMcpServer()
        .WithStdioServerTransport()
        .WithListToolsHandler((_, _) =>
        {
            IList<Tool> responseTools = initialization.Tools.Select(tool => new Tool
            {
                Name = tool.Name,
                Description = tool.Description,
                InputSchema = tool.InputSchema.Clone()
            }).ToList();
            return ValueTask.FromResult(new ListToolsResult { Tools = responseTools });
        })
        .WithCallToolHandler(async (request, cancellationToken) =>
        {
            var parameters = request.Params;
            if (!tools.ContainsKey(parameters.Name))
                return ErrorResult(new BuiltinMcpBrokerResponse(Guid.NewGuid().ToString("N"), false, "Unknown built-in tool call.", "tool_not_found", true));

            var arguments = parameters.Arguments ?? new Dictionary<string, JsonElement>();
            using var argumentDocument = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
            var brokerRequest = new BuiltinMcpBrokerRequest(
                Guid.NewGuid().ToString("N"), parameters.Name, argumentDocument.RootElement.Clone());
            await brokerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await BuiltinMcpBrokerProtocol.WriteAsync(childToHost, brokerRequest, cancellationToken).ConfigureAwait(false);
                var response = await BuiltinMcpBrokerProtocol.ReadAsync<BuiltinMcpBrokerResponse>(hostToChild, cancellationToken).ConfigureAwait(false);
                if (response is null || !string.Equals(response.Id, brokerRequest.Id, StringComparison.Ordinal))
                    return ErrorResult(new BuiltinMcpBrokerResponse(brokerRequest.Id, false, "The Axis tool broker returned an invalid response.", "broker_protocol_error", true));
                return response.Succeeded ? SuccessResult(response) : ErrorResult(response);
            }
            finally { brokerGate.Release(); }
        });

    using var serverHost = builder.Build();
    await serverHost.RunAsync().ConfigureAwait(false);
    return 0;
}

static CallToolResult SuccessResult(BuiltinMcpBrokerResponse response) => new()
{
    Content = [new TextContentBlock { Text = JsonSerializer.Serialize(response) }],
    IsError = false
};

static CallToolResult ErrorResult(BuiltinMcpBrokerResponse response) => new()
{
    Content = [new TextContentBlock { Text = JsonSerializer.Serialize(response) }],
    IsError = true
};

static bool TryParseHandle(string text, out nint handle)
{
    if (ulong.TryParse(text, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var value))
    {
        handle = unchecked((nint)(long)value);
        return handle != 0 && handle != new nint(-1);
    }
    handle = 0;
    return false;
}
