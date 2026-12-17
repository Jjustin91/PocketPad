using System.Buffers.Binary;

namespace OsuTouchpad.Receiver;

public enum TouchEventType : byte
{
    Down = 0,
    Move = 1,
    Up = 2,
}

public readonly record struct TouchPacket(
    TouchEventType Type,
    byte PointerId,
    ushort X,
    ushort Y,
    ushort Pressure,
    uint TimestampMs)
{
    public float NormalizedX => X / 65535f;
    public float NormalizedY => Y / 65535f;
}

public enum ReadPacketResult
{
    Ok = 0,
    EndOfStream = 1,
    TruncatedStream = 2,
    InvalidPacket = 3,
}

/// <summary>
/// Parses and serializes fixed 12-byte little-endian touch packets:
/// [0]    u8  type       (0 = down, 1 = move, 2 = up)
/// [1]    u8  pointerId
/// [2..3] u16 x          (0..65535)
/// [4..5] u16 y          (0..65535)
/// [6..7] u16 pressure   (0..65535)
/// [8..11] u32 timestamp (ms)
/// </summary>
public static class PacketParser
{
    public const int PacketSize = 12;

    public static bool TryParse(ReadOnlySpan<byte> buffer, out TouchPacket packet)
    {
        if (buffer.Length < PacketSize)
        {
            packet = default;
            return false;
        }

        byte rawType = buffer[0];
        if (rawType > (byte)TouchEventType.Up)
        {
            packet = default;
            return false;
        }

        byte pointerId = buffer[1];
        ushort x = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(2, 2));
        ushort y = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(4, 2));
        ushort pressure = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(6, 2));
        uint timestampMs = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(8, 4));

        packet = new TouchPacket((TouchEventType)rawType, pointerId, x, y, pressure, timestampMs);
        return true;
    }

    public static TouchPacket Parse(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < PacketSize)
        {
            throw new ArgumentException($"Packet buffer must be at least {PacketSize} bytes.", nameof(buffer));
        }

        if (!TryParse(buffer, out TouchPacket packet))
        {
            throw new ArgumentOutOfRangeException(nameof(buffer), buffer[0], "Unknown touch event type.");
        }

        return packet;
    }

    public static void Write(in TouchPacket packet, Span<byte> destination)
    {
        if (destination.Length < PacketSize)
        {
            throw new ArgumentException($"Destination buffer must be at least {PacketSize} bytes.", nameof(destination));
        }

        if ((byte)packet.Type > (byte)TouchEventType.Up)
        {
            throw new ArgumentOutOfRangeException(nameof(packet), packet.Type, "Unknown touch event type.");
        }

        destination[0] = (byte)packet.Type;
        destination[1] = packet.PointerId;
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(2, 2), packet.X);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(4, 2), packet.Y);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(6, 2), packet.Pressure);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), packet.TimestampMs);
    }
}

/// <summary>
/// Allocation-free buffered stream reader for fixed 12-byte packets.
/// Handles partial TCP reads, coalesced multi-packet reads, and clean/truncated EOF.
/// </summary>
public sealed class PacketStreamReader
{
    public const int DefaultBufferSize = 4096;

    private readonly Stream _stream;
    private readonly byte[] _buffer;
    private int _offset;
    private int _count;

    public PacketStreamReader(Stream stream, int bufferSize = DefaultBufferSize)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, PacketParser.PacketSize);

        _stream = stream;
        _buffer = new byte[bufferSize];
    }

    public PacketStreamReader(Stream stream, byte[] reusableBuffer)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reusableBuffer);
        ArgumentOutOfRangeException.ThrowIfLessThan(reusableBuffer.Length, PacketParser.PacketSize, nameof(reusableBuffer));

        _stream = stream;
        _buffer = reusableBuffer;
    }

    /// <summary>Number of unread bytes currently buffered.</summary>
    public int BufferedBytes => _count;

    public ReadPacketResult ReadNext(out TouchPacket packet)
    {
        while (_count < PacketParser.PacketSize)
        {
            if (_offset > 0)
            {
                if (_count > 0)
                {
                    Buffer.BlockCopy(_buffer, _offset, _buffer, 0, _count);
                }

                _offset = 0;
            }

            int writeOffset = _offset + _count;
            int bytesRead = _stream.Read(_buffer, writeOffset, _buffer.Length - writeOffset);
            if (bytesRead == 0)
            {
                packet = default;
                return _count == 0
                    ? ReadPacketResult.EndOfStream
                    : ReadPacketResult.TruncatedStream;
            }

            _count += bytesRead;
        }

        ReadOnlySpan<byte> slice = _buffer.AsSpan(_offset, PacketParser.PacketSize);
        _offset += PacketParser.PacketSize;
        _count -= PacketParser.PacketSize;

        if (!PacketParser.TryParse(slice, out packet))
        {
            return ReadPacketResult.InvalidPacket;
        }

        return ReadPacketResult.Ok;
    }
}
