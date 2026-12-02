using System.Buffers.Binary;
using System.Text.Json;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>Tool schemas supplied to Axis's first-party MCP helper process.</summary>
public sealed record BuiltinMcpToolDescriptor(string Name, string Description, JsonElement InputSchema);

public sealed record BuiltinMcpBrokerInitialization(IReadOnlyList<BuiltinMcpToolDescriptor> Tools);

public sealed record BuiltinMcpBrokerHello(string Token);

public sealed record BuiltinMcpBrokerRequest(string Id, string Name, JsonElement Arguments);

public sealed record BuiltinMcpBrokerResponse(string Id, bool Succeeded, string Content, string? ErrorCode = null, bool StopTurn = false);

/// <summary>Length-prefixed JSON framing for the private inherited helper channel.</summary>
public static class BuiltinMcpBrokerProtocol
{
    public const int MaximumFrameBytes = 1024 * 1024;

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length is <= 0 or > MaximumFrameBytes)
            throw new InvalidDataException("The built-in MCP broker frame exceeded its size limit.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new byte[sizeof(int)];
        var headerBytes = await ReadExactlyAsync(stream, header, allowCleanEof: true, cancellationToken).ConfigureAwait(false);
        if (headerBytes == 0) return default;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaximumFrameBytes)
            throw new InvalidDataException("The built-in MCP broker frame length was invalid.");
        var payload = new byte[length];
        await ReadExactlyAsync(stream, payload, allowCleanEof: false, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("The built-in MCP broker sent an empty frame.");
    }

    private static async Task<int> ReadExactlyAsync(Stream stream, Memory<byte> buffer, bool allowCleanEof, CancellationToken cancellationToken)
    {
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[count..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (allowCleanEof && count == 0) return 0;
                throw new EndOfStreamException("The built-in MCP broker closed a partial frame.");
            }
            count += read;
        }
        return count;
    }
}
