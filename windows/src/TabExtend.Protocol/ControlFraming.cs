using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TabExtend.Protocol;

public sealed record ControlFrame(ControlMessageType Type, ControlFrameFlags Flags, byte[] Payload);

public static class ControlFraming
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static void WriteHeader(Span<byte> header, ControlMessageType type, ControlFrameFlags flags, int payloadLength)
    {
        if (header.Length < ProtocolConstants.ControlHeaderSize)
            throw new ArgumentException("Header buffer too small.", nameof(header));
        if ((uint)payloadLength > ProtocolConstants.MaxControlPayloadSize)
            throw new ArgumentOutOfRangeException(nameof(payloadLength));

        BinaryPrimitives.WriteUInt16LittleEndian(header[0..2], ProtocolConstants.ControlMagic);
        header[2] = (byte)type;
        header[3] = (byte)flags;
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], payloadLength);
    }

    public static bool TryParseHeader(
        ReadOnlySpan<byte> header,
        out ControlMessageType type,
        out ControlFrameFlags flags,
        out int payloadLength)
    {
        type = default;
        flags = default;
        payloadLength = 0;

        if (header.Length < ProtocolConstants.ControlHeaderSize)
            return false;

        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(header[0..2]);
        if (magic != ProtocolConstants.ControlMagic)
            return false;

        type = (ControlMessageType)header[2];
        flags = (ControlFrameFlags)header[3];
        payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header[4..8]);
        return (uint)payloadLength <= ProtocolConstants.MaxControlPayloadSize;
    }

    public static async ValueTask WriteFrameAsync(
        Stream stream,
        ControlMessageType type,
        ReadOnlyMemory<byte> payload,
        ControlFrameFlags flags = ControlFrameFlags.None,
        CancellationToken ct = default)
    {
        int totalLength = ProtocolConstants.ControlHeaderSize + payload.Length;
        byte[] rented = ArrayPool<byte>.Shared.Rent(totalLength);
        try
        {
            WriteHeader(rented.AsSpan(0, ProtocolConstants.ControlHeaderSize), type, flags, payload.Length);
            payload.Span.CopyTo(rented.AsSpan(ProtocolConstants.ControlHeaderSize));
            await stream.WriteAsync(rented.AsMemory(0, totalLength), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static ValueTask WriteJsonAsync<T>(
        Stream stream,
        ControlMessageType type,
        T value,
        ControlFrameFlags flags = ControlFrameFlags.None,
        CancellationToken ct = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        return WriteFrameAsync(stream, type, json, flags, ct);
    }

    public static async ValueTask<ControlFrame?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        byte[] header = new byte[ProtocolConstants.ControlHeaderSize];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
            return null;

        if (!TryParseHeader(header, out var type, out var flags, out int length))
            throw new InvalidDataException("Invalid TabExtend control frame header.");

        byte[] payload = length == 0 ? [] : new byte[length];
        if (length > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            return null;

        return new ControlFrame(type, flags, payload);
    }

    public static T DeserializeJson<T>(ReadOnlySpan<byte> payload)
    {
        return JsonSerializer.Deserialize<T>(payload, JsonOptions)
            ?? throw new InvalidDataException($"Failed to deserialize {typeof(T).Name}.");
    }

    private static async ValueTask<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (offset == 0)
                    return false;
                throw new EndOfStreamException("Unexpected EOF while reading control frame.");
            }
            offset += read;
        }
        return true;
    }
}
