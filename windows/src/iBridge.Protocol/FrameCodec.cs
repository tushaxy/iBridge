using System.Buffers.Binary;
using ZstdSharp;

namespace iBridge.Protocol;

public enum FrameType : byte
{
    ControlRequest = 0x01,
    ControlResponse = 0x02,
    ChunkHeader = 0x03,
    ChunkPayload = 0x04,
    ChunkAck = 0x05,
    Heartbeat = 0x06,
    Error = 0x7F
}

[Flags]
public enum FrameFlags : ushort
{
    None = 0,
    ZstdCompressed = 1 << 0,
    FinalFrame = 1 << 1
}

public sealed record ProtocolFrame(
    FrameType Type,
    FrameFlags Flags,
    uint StreamId,
    byte[] Payload);

public static class FrameCodec
{
    public const int HeaderSize = 16;
    public const byte ProtocolVersion = 0x01;
    public const int MaxPayloadBytes = 16 * 1024 * 1024;
    private static readonly byte[] Magic = [(byte)'I', (byte)'B', (byte)'R', (byte)'1'];

    public static async Task WriteFrameAsync(
        Stream stream,
        FrameType type,
        uint streamId,
        ReadOnlyMemory<byte> payload,
        FrameFlags flags = FrameFlags.None,
        CancellationToken cancellationToken = default)
    {
        var wirePayload = payload;
        byte[]? compressedBuffer = null;

        if ((flags & FrameFlags.ZstdCompressed) != 0 && payload.Length > 0)
        {
            using var compressor = new Compressor(3);
            var compressed = compressor.Wrap(payload.Span);
            if (compressed.Length < payload.Length)
            {
                compressedBuffer = compressed.ToArray();
                wirePayload = compressedBuffer;
            }
            else
            {
                flags &= ~FrameFlags.ZstdCompressed;
            }
        }

        if (wirePayload.Length > MaxPayloadBytes)
        {
            throw new InvalidDataException($"Frame payload size {wirePayload.Length} exceeds limit {MaxPayloadBytes}.");
        }

        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        header[4] = ProtocolVersion;
        header[5] = (byte)type;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6, 2), (ushort)flags);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8, 4), streamId);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12, 4), (uint)wirePayload.Length);

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (wirePayload.Length > 0)
        {
            await stream.WriteAsync(wirePayload, cancellationToken).ConfigureAwait(false);
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ProtocolFrame?> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[HeaderSize];
        var read = await ReadExactOrEofAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }
        if (read < HeaderSize)
        {
            throw new EndOfStreamException("Incomplete IBP/1 frame header.");
        }

        if (!header.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new InvalidDataException("Invalid IBP/1 magic bytes.");
        }

        if (header[4] != ProtocolVersion)
        {
            throw new InvalidDataException($"Unsupported IBP version: {header[4]}.");
        }

        var frameType = (FrameType)header[5];
        var flags = (FrameFlags)BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6, 2));
        var streamId = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12, 4));

        if (length > MaxPayloadBytes)
        {
            throw new InvalidDataException($"Incoming IBP/1 frame length {length} exceeds {MaxPayloadBytes}.");
        }

        var payload = length == 0 ? [] : new byte[length];
        if (length > 0)
        {
            var bodyRead = await ReadExactOrEofAsync(stream, payload, cancellationToken).ConfigureAwait(false);
            if (bodyRead < length)
            {
                throw new EndOfStreamException("Unexpected EOF while reading IBP/1 frame payload.");
            }
        }

        if ((flags & FrameFlags.ZstdCompressed) != 0 && payload.Length > 0)
        {
            using var decompressor = new Decompressor();
            var raw = decompressor.Unwrap(payload, MaxPayloadBytes);
            payload = raw.ToArray();
        }

        return new ProtocolFrame(frameType, flags, streamId, payload);
    }

    private static async Task<int> ReadExactOrEofAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                return total;
            }
            total += n;
        }
        return total;
    }
}
