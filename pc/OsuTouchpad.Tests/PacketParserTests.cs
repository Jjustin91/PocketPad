using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using OsuTouchpad.Receiver;
using Xunit;

namespace OsuTouchpad.Tests;

public sealed class PacketParserTests
{
    [Fact]
    public void TryParse_DecodesLittleEndianWireLayoutExactly()
    {
        // Offset 0: type      = 1 (Move)
        // Offset 1: pointerId = 7
        // Offset 2: x         = 0x1234 (little-endian: 0x34, 0x12)
        // Offset 4: y         = 0x5678 (little-endian: 0x78, 0x56)
        // Offset 6: pressure  = 0x9ABC (little-endian: 0xBC, 0x9A)
        // Offset 8: timestamp = 0xDEADBEEF (little-endian: 0xEF, 0xBE, 0xAD, 0xDE)
        byte[] raw =
        [
            0x01,
            0x07,
            0x34, 0x12,
            0x78, 0x56,
            0xBC, 0x9A,
            0xEF, 0xBE, 0xAD, 0xDE,
        ];

        bool ok = PacketParser.TryParse(raw, out TouchPacket packet);

        Assert.True(ok);
        Assert.Equal(TouchEventType.Move, packet.Type);
        Assert.Equal((byte)7, packet.PointerId);
        Assert.Equal((ushort)0x1234, packet.X);
        Assert.Equal((ushort)0x5678, packet.Y);
        Assert.Equal((ushort)0x9ABC, packet.Pressure);
        Assert.Equal(0xDEADBEEFu, packet.TimestampMs);
    }

    [Theory]
    [InlineData(TouchEventType.Down, (byte)0, (ushort)0, (ushort)0, (ushort)0, 0u)]
    [InlineData(TouchEventType.Move, (byte)1, (ushort)32768, (ushort)16384, (ushort)4096, 123456789u)]
    [InlineData(TouchEventType.Up, (byte)255, (ushort)65535, (ushort)65535, (ushort)65535, uint.MaxValue)]
    public void WriteAndTryParse_RoundTripsAllEventTypesAndBoundaries(
        TouchEventType type,
        byte pointerId,
        ushort x,
        ushort y,
        ushort pressure,
        uint timestampMs)
    {
        var original = new TouchPacket(type, pointerId, x, y, pressure, timestampMs);
        Span<byte> buffer = stackalloc byte[PacketParser.PacketSize];

        PacketParser.Write(in original, buffer);
        bool ok = PacketParser.TryParse(buffer, out TouchPacket parsed);

        Assert.True(ok);
        Assert.Equal(original, parsed);
        Assert.Equal(original, PacketParser.Parse(buffer));
    }

    [Fact]
    public void Write_ProducesExactLittleEndianBytes()
    {
        var packet = new TouchPacket(
            TouchEventType.Up,
            PointerId: 3,
            X: 0x0102,
            Y: 0x0304,
            Pressure: 0x0506,
            TimestampMs: 0x0708090Au);

        byte[] buffer = new byte[PacketParser.PacketSize];
        PacketParser.Write(in packet, buffer);

        byte[] expected =
        [
            0x02,
            0x03,
            0x02, 0x01,
            0x04, 0x03,
            0x06, 0x05,
            0x0A, 0x09, 0x08, 0x07,
        ];

        Assert.Equal(expected, buffer);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(11)]
    public void TryParse_ReturnsFalse_WhenBufferIsTooShort(int length)
    {
        byte[] buffer = new byte[length];

        bool ok = PacketParser.TryParse(buffer, out TouchPacket packet);

        Assert.False(ok);
        Assert.Equal(default(TouchPacket), packet);
    }

    [Theory]
    [InlineData((byte)3)]
    [InlineData((byte)127)]
    [InlineData((byte)255)]
    public void TryParse_ReturnsFalse_WhenEventTypeIsUnknown(byte rawType)
    {
        byte[] buffer = new byte[PacketParser.PacketSize];
        buffer[0] = rawType;

        bool ok = PacketParser.TryParse(buffer, out TouchPacket packet);

        Assert.False(ok);
        Assert.Equal(default(TouchPacket), packet);
    }

    [Fact]
    public void Parse_Throws_OnShortBufferOrInvalidType()
    {
        Assert.Throws<ArgumentException>(() => PacketParser.Parse(new byte[11]));

        byte[] badType = new byte[PacketParser.PacketSize];
        badType[0] = 99;
        Assert.Throws<ArgumentOutOfRangeException>(() => PacketParser.Parse(badType));
    }

    [Fact]
    public void Write_Throws_OnShortDestinationOrInvalidType()
    {
        var valid = new TouchPacket(TouchEventType.Down, 0, 100, 200, 0, 1);
        Assert.Throws<ArgumentException>(() => PacketParser.Write(in valid, new byte[11]));

        var invalid = new TouchPacket((TouchEventType)42, 0, 100, 200, 0, 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => PacketParser.Write(in invalid, new byte[12]));
    }

    [Fact]
    public void TryParse_UsesOnlyFirst12Bytes_WhenSpanIsLarger()
    {
        var expected = new TouchPacket(TouchEventType.Down, 2, 1000, 2000, 3000, 4000);
        byte[] buffer = new byte[20];
        PacketParser.Write(in expected, buffer);
        buffer[12] = 0xFF;
        buffer[19] = 0xAA;

        bool ok = PacketParser.TryParse(buffer, out TouchPacket parsed);

        Assert.True(ok);
        Assert.Equal(expected, parsed);
    }

    [Fact]
    public void NormalizedCoordinates_MapFullUInt16RangeToZeroThroughOne()
    {
        var min = new TouchPacket(TouchEventType.Down, 0, 0, 0, 0, 0);
        var max = new TouchPacket(TouchEventType.Up, 0, 65535, 65535, 0, 1);

        Assert.Equal(0f, min.NormalizedX);
        Assert.Equal(0f, min.NormalizedY);
        Assert.Equal(1f, max.NormalizedX);
        Assert.Equal(1f, max.NormalizedY);
    }

    [Fact]
    public void StreamReader_ReassemblesPacketDeliveredOneByteAtATime()
    {
        TouchPacket[] expected =
        [
            new TouchPacket(TouchEventType.Down, 0, 1111, 2222, 3333, 100),
            new TouchPacket(TouchEventType.Move, 0, 4444, 5555, 6666, 108),
            new TouchPacket(TouchEventType.Up, 0, 7777, 8888, 0, 116),
        ];

        byte[] payload = SerializeAll(expected);
        using var stream = new ChunkedStream(payload, [1]);
        var reader = new PacketStreamReader(stream);

        foreach (TouchPacket want in expected)
        {
            Assert.Equal(ReadPacketResult.Ok, reader.ReadNext(out TouchPacket actual));
            Assert.Equal(want, actual);
        }

        Assert.Equal(ReadPacketResult.EndOfStream, reader.ReadNext(out _));
        Assert.Equal(0, reader.BufferedBytes);
    }

    [Theory]
    [InlineData(new[] { 5, 7 })]
    [InlineData(new[] { 3, 4, 5 })]
    [InlineData(new[] { 1, 10, 1 })]
    [InlineData(new[] { 11, 1 })]
    public void StreamReader_ReassemblesArbitrarySplitReads(int[] chunkSizes)
    {
        var expected = new TouchPacket(TouchEventType.Move, 4, 54321, 12345, 9876, 555666);
        byte[] payload = SerializeAll([expected]);

        using var stream = new ChunkedStream(payload, chunkSizes);
        var reader = new PacketStreamReader(stream);

        Assert.Equal(ReadPacketResult.Ok, reader.ReadNext(out TouchPacket actual));
        Assert.Equal(expected, actual);
        Assert.Equal(ReadPacketResult.EndOfStream, reader.ReadNext(out _));
    }

    [Fact]
    public void StreamReader_DrainsMultipleCoalescedPacketsFromSingleRead()
    {
        TouchPacket[] expected =
        [
            new TouchPacket(TouchEventType.Down, 0, 10, 20, 30, 1),
            new TouchPacket(TouchEventType.Move, 0, 11, 21, 31, 2),
            new TouchPacket(TouchEventType.Move, 0, 12, 22, 32, 3),
            new TouchPacket(TouchEventType.Move, 0, 13, 23, 33, 4),
            new TouchPacket(TouchEventType.Up, 0, 14, 24, 0, 5),
        ];

        byte[] payload = SerializeAll(expected);
        using var stream = new ChunkedStream(payload, [payload.Length]);
        var reader = new PacketStreamReader(stream);

        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(ReadPacketResult.Ok, reader.ReadNext(out TouchPacket actual));
            Assert.Equal(expected[i], actual);
        }

        // All 5 packets should have been served from a single underlying Stream.Read call.
        Assert.Equal(1, stream.ReadCallCount);
        Assert.Equal(ReadPacketResult.EndOfStream, reader.ReadNext(out _));
    }

    [Theory]
    [InlineData(12)]
    [InlineData(16)]
    [InlineData(4096)]
    public void StreamReader_HandlesMixedCoalescedAndPartialReadsWithCompaction(int bufferSize)
    {
        TouchPacket[] expected =
        [
            new TouchPacket(TouchEventType.Down, 0, 100, 200, 1000, 10),
            new TouchPacket(TouchEventType.Move, 0, 300, 400, 1000, 18),
            new TouchPacket(TouchEventType.Move, 0, 500, 600, 1000, 26),
            new TouchPacket(TouchEventType.Move, 0, 700, 800, 1000, 34),
            new TouchPacket(TouchEventType.Up, 0, 900, 1000, 0, 42),
        ];

        byte[] payload = SerializeAll(expected); // 60 bytes total
        // Split across irregular boundaries: 17 + 7 (=24) + 1 + 25 (=50) + 10 (=60)
        using var stream = new ChunkedStream(payload, [17, 7, 1, 25, 10]);
        var reader = new PacketStreamReader(stream, bufferSize);

        foreach (TouchPacket want in expected)
        {
            Assert.Equal(ReadPacketResult.Ok, reader.ReadNext(out TouchPacket actual));
            Assert.Equal(want, actual);
        }

        Assert.Equal(ReadPacketResult.EndOfStream, reader.ReadNext(out _));
    }

    [Fact]
    public void StreamReader_ReturnsEndOfStream_OnEmptyStream()
    {
        using var stream = new MemoryStream();
        var reader = new PacketStreamReader(stream);

        Assert.Equal(ReadPacketResult.EndOfStream, reader.ReadNext(out TouchPacket packet));
        Assert.Equal(default(TouchPacket), packet);
        Assert.Equal(0, reader.BufferedBytes);
    }

    [Fact]
    public void StreamReader_ReturnsTruncatedStream_WhenEofOccursMidPacket()
    {
        var first = new TouchPacket(TouchEventType.Down, 0, 1234, 5678, 0, 42);
        byte[] payload = new byte[PacketParser.PacketSize + 7];
        PacketParser.Write(in first, payload);
        // 7 incomplete trailing bytes
        payload[12] = 0x01;
        payload[18] = 0x99;

        using var stream = new ChunkedStream(payload, [15, 4]);
        var reader = new PacketStreamReader(stream);

        Assert.Equal(ReadPacketResult.Ok, reader.ReadNext(out TouchPacket parsedFirst));
        Assert.Equal(first, parsedFirst);

        Assert.Equal(ReadPacketResult.TruncatedStream, reader.ReadNext(out TouchPacket truncated));
        Assert.Equal(default(TouchPacket), truncated);
        Assert.Equal(7, reader.BufferedBytes);
    }

    [Fact]
    public void StreamReader_ReportsInvalidPacket_AndConsumesThose12Bytes()
    {
        var validAfter = new TouchPacket(TouchEventType.Move, 1, 10000, 20000, 500, 999);
        byte[] payload = new byte[PacketParser.PacketSize * 2];
        payload[0] = 0xFE; // invalid event type
        PacketParser.Write(in validAfter, payload.AsSpan(PacketParser.PacketSize));

        using var stream = new ChunkedStream(payload, [5, 19]);
        var reader = new PacketStreamReader(stream);

        Assert.Equal(ReadPacketResult.InvalidPacket, reader.ReadNext(out _));
        Assert.Equal(ReadPacketResult.Ok, reader.ReadNext(out TouchPacket actual));
        Assert.Equal(validAfter, actual);
        Assert.Equal(ReadPacketResult.EndOfStream, reader.ReadNext(out _));
    }

    [Fact]
    public void StreamReader_ValidatesConstructorArguments()
    {
        using var stream = new MemoryStream();

        Assert.Throws<ArgumentNullException>(() => new PacketStreamReader(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PacketStreamReader(stream, bufferSize: 11));
        Assert.Throws<ArgumentNullException>(() => new PacketStreamReader(stream, reusableBuffer: null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PacketStreamReader(stream, new byte[11]));
    }

    [Fact]
    public void TcpServer_ReceivesSplitPacketsAndHandlesReconnectOverLoopback()
    {
        TouchPacket[] firstBatch =
        [
            new TouchPacket(TouchEventType.Down, 0, 1000, 2000, 32768, 100),
            new TouchPacket(TouchEventType.Move, 0, 30000, 40000, 32768, 108),
            new TouchPacket(TouchEventType.Up, 0, 60000, 65000, 0, 116),
        ];
        var secondBatchPacket = new TouchPacket(TouchEventType.Down, 0, 32768, 32768, 0, 500);

        var received = new ConcurrentQueue<TouchPacket>();
        using var firstBatchDone = new CountdownEvent(firstBatch.Length);
        using var firstClientDisconnected = new ManualResetEventSlim(false);
        using var secondClientDone = new ManualResetEventSlim(false);
        int count = 0;

        using var server = new TcpServer(
            port: 0, // ephemeral loopback port
            onPacket: (in TouchPacket packet) =>
            {
                received.Enqueue(packet);
                int seen = Interlocked.Increment(ref count);
                if (seen <= firstBatch.Length)
                {
                    firstBatchDone.Signal();
                }
                else
                {
                    secondClientDone.Set();
                }
            },
            onClientDisconnected: _ => firstClientDisconnected.Set());

        server.Start();
        Assert.True(server.BoundPort > 0);

        // Client 1: send 3 packets split across awkward byte boundaries (5 + 7 + 15 + 9 = 36 bytes).
        using (var client1 = new TcpClient())
        {
            client1.Connect(IPAddress.Loopback, server.BoundPort);
            client1.NoDelay = true;
            using NetworkStream stream1 = client1.GetStream();

            byte[] raw = SerializeAll(firstBatch);
            int[] splits = [5, 7, 15, 9];
            int offset = 0;
            foreach (int len in splits)
            {
                stream1.Write(raw, offset, len);
                stream1.Flush();
                offset += len;
            }

            Assert.True(firstBatchDone.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting for first batch of split packets.");
        }

        Assert.True(firstClientDisconnected.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting for first client disconnect.");

        // Client 2: reconnect after client 1 disconnects to verify sequential single-client accept loop.
        using (var client2 = new TcpClient())
        {
            client2.Connect(IPAddress.Loopback, server.BoundPort);
            client2.NoDelay = true;
            using NetworkStream stream2 = client2.GetStream();

            byte[] raw = SerializeAll([secondBatchPacket]);
            stream2.Write(raw, 0, raw.Length);
            stream2.Flush();

            Assert.True(secondClientDone.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting for reconnected client packet.");
        }

        server.Stop();

        TouchPacket[] expected = [.. firstBatch, secondBatchPacket];
        TouchPacket[] actual = received.ToArray();
        Assert.Equal(expected, actual);
    }

    private static byte[] SerializeAll(ReadOnlySpan<TouchPacket> packets)
    {
        byte[] bytes = new byte[packets.Length * PacketParser.PacketSize];
        for (int i = 0; i < packets.Length; i++)
        {
            PacketParser.Write(in packets[i], bytes.AsSpan(i * PacketParser.PacketSize, PacketParser.PacketSize));
        }

        return bytes;
    }

    /// <summary>
    /// Deterministic read-only stream that returns exact configured chunk sizes on each Read call
    /// to simulate partial TCP segments and coalesced bursts.
    /// </summary>
    private sealed class ChunkedStream : Stream
    {
        private readonly byte[] _data;
        private readonly int[] _chunkSizes;
        private int _position;
        private int _chunkIndex;

        public ChunkedStream(byte[] data, int[] chunkSizes)
        {
            _data = data;
            _chunkSizes = chunkSizes;
        }

        public int ReadCallCount { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCallCount++;

            if (_position >= _data.Length || count == 0)
            {
                return 0;
            }

            int configuredChunk = _chunkSizes.Length == 0
                ? count
                : _chunkSizes[Math.Min(_chunkIndex, _chunkSizes.Length - 1)];

            if (_chunkIndex < _chunkSizes.Length)
            {
                _chunkIndex++;
            }

            int remaining = _data.Length - _position;
            int toCopy = Math.Min(Math.Min(configuredChunk, count), remaining);
            Buffer.BlockCopy(_data, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
