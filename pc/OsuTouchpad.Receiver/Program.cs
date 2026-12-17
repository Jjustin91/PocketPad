using System.Diagnostics;
using System.Globalization;
using System.Net;

namespace OsuTouchpad.Receiver;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (!TryParseArgs(args, out int port, out bool printPackets, out bool showHelp))
        {
            PrintUsage();
            return 1;
        }

        if (showHelp)
        {
            PrintUsage();
            return 0;
        }

        var diagnostics = new ReceiverDiagnostics();
        var logQueue = printPackets ? new PacketRingBuffer(4096) : null;

        using var stopSignal = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopSignal.Set();
        };

        using var server = new TcpServer(
            port,
            onPacket: (in TouchPacket packet) =>
            {
                diagnostics.Record(in packet);
                logQueue?.TryEnqueue(in packet);
            },
            onClientConnected: endpoint =>
            {
                diagnostics.OnClientConnected();
                Console.WriteLine($"[TCP] Client connected: {endpoint}");
            },
            onClientDisconnected: reason =>
            {
                diagnostics.OnClientDisconnected();
                Console.WriteLine($"[TCP] Client disconnected ({reason}). Waiting for next client...");
            });

        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to start TCP receiver on 127.0.0.1:{port}: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"osu! Touchpad Receiver (M1) listening on {IPAddress.Loopback}:{server.BoundPort}");
        Console.WriteLine(printPackets
            ? "Mode: printing every packet + 1 Hz stats (pass --stats-only to suppress per-packet lines)."
            : "Mode: 1 Hz stats only.");
        Console.WriteLine("Press Ctrl+C to stop.");

        long lastStatsTicks = Stopwatch.GetTimestamp();
        long statsIntervalTicks = Stopwatch.Frequency; // 1 second

        while (!stopSignal.IsSet)
        {
            bool drainedAny = DrainLogQueue(logQueue);

            long nowTicks = Stopwatch.GetTimestamp();
            long elapsedTicks = nowTicks - lastStatsTicks;
            if (elapsedTicks >= statsIntervalTicks)
            {
                double elapsedSeconds = (double)elapsedTicks / Stopwatch.Frequency;
                lastStatsTicks = nowTicks;

                if (diagnostics.TryConsumeInterval(out DiagnosticsSnapshot snapshot))
                {
                    PrintStats(in snapshot, elapsedSeconds, logQueue?.ConsumeDroppedCount() ?? 0);
                }
            }

            if (!drainedAny)
            {
                stopSignal.Wait(5);
            }
        }

        Console.WriteLine("Shutting down...");
        server.Stop();

        // Flush any remaining packets/stats that arrived right before shutdown.
        DrainLogQueue(logQueue);
        long finalElapsedTicks = Math.Max(1, Stopwatch.GetTimestamp() - lastStatsTicks);
        if (diagnostics.TryConsumeInterval(out DiagnosticsSnapshot finalSnapshot))
        {
            PrintStats(
                in finalSnapshot,
                (double)finalElapsedTicks / Stopwatch.Frequency,
                logQueue?.ConsumeDroppedCount() ?? 0);
        }

        return 0;
    }

    private static bool DrainLogQueue(PacketRingBuffer? queue)
    {
        if (queue is null)
        {
            return false;
        }

        bool drainedAny = false;
        while (queue.TryDequeue(out TouchPacket packet))
        {
            drainedAny = true;
            string typeLabel = packet.Type switch
            {
                TouchEventType.Down => "DOWN",
                TouchEventType.Move => "MOVE",
                TouchEventType.Up => "UP  ",
                _ => "????",
            };

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{typeLabel}  ptr={packet.PointerId}  x={packet.X,5} ({packet.NormalizedX:F3})  y={packet.Y,5} ({packet.NormalizedY:F3})  p={packet.Pressure,5}  t={packet.TimestampMs,8} ms"));
        }

        return drainedAny;
    }

    private static void PrintStats(in DiagnosticsSnapshot snapshot, double elapsedSeconds, long droppedLogLines)
    {
        double packetsPerSec = snapshot.IntervalPackets / Math.Max(0.001, elapsedSeconds);
        string gapSummary = snapshot.GapCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"avg={snapshot.AvgGapMs:F2} ms max={snapshot.MaxGapMs:F2} ms")
            : "n/a";
        string droppedSuffix = droppedLogLines > 0
            ? string.Create(CultureInfo.InvariantCulture, $" | droppedDisplay={droppedLogLines}")
            : string.Empty;

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[Stats] {packetsPerSec,6:F1} pkt/s | gap {gapSummary} | last={snapshot.LastPacket.Type} ({snapshot.LastPacket.X}, {snapshot.LastPacket.Y}) [{snapshot.LastPacket.NormalizedX:F3}, {snapshot.LastPacket.NormalizedY:F3}] | total={snapshot.TotalPackets}{droppedSuffix}"));
    }

    private static bool TryParseArgs(string[] args, out int port, out bool printPackets, out bool showHelp)
    {
        port = TcpServer.DefaultPort;
        printPackets = true;
        showHelp = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "-h" or "--help")
            {
                showHelp = true;
                return true;
            }

            if (arg is "-q" or "--stats-only")
            {
                printPackets = false;
                continue;
            }

            if (arg is "-p" or "--port")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
                {
                    Console.Error.WriteLine("Invalid value for --port (expected 1..65535).");
                    return false;
                }

                continue;
            }

            Console.Error.WriteLine($"Unknown argument: {arg}");
            return false;
        }

        return true;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: OsuTouchpad.Receiver [--port <1..65535>] [--stats-only]");
        Console.WriteLine("  -p, --port <port>   TCP port on 127.0.0.1 to listen on (default: 5005)");
        Console.WriteLine("  -q, --stats-only    Print only 1 Hz diagnostics instead of every packet");
        Console.WriteLine("  -h, --help          Show this help");
    }
}

internal readonly record struct DiagnosticsSnapshot(
    long IntervalPackets,
    long TotalPackets,
    long GapCount,
    double AvgGapMs,
    double MaxGapMs,
    TouchPacket LastPacket);

/// <summary>
/// Allocation-free hot-path diagnostics tracker (packets/sec, inter-packet gap ms, last x/y).
/// </summary>
internal sealed class ReceiverDiagnostics
{
    private readonly object _lock = new();
    private long _intervalPackets;
    private long _totalPackets;
    private long _gapCount;
    private long _gapSumTicks;
    private long _gapMaxTicks;
    private long _lastArrivalTicks;
    private TouchPacket _lastPacket;

    public void OnClientConnected()
    {
        lock (_lock)
        {
            _lastArrivalTicks = 0;
        }
    }

    public void OnClientDisconnected()
    {
        lock (_lock)
        {
            _lastArrivalTicks = 0;
        }
    }

    public void Record(in TouchPacket packet)
    {
        long nowTicks = Stopwatch.GetTimestamp();

        lock (_lock)
        {
            _intervalPackets++;
            _totalPackets++;
            _lastPacket = packet;

            // Reset inter-packet gap tracking on touch-down so idle time between strokes
            // doesn't inflate max inter-packet gap.
            if (packet.Type == TouchEventType.Down || _lastArrivalTicks == 0)
            {
                _lastArrivalTicks = nowTicks;
                return;
            }

            long gapTicks = nowTicks - _lastArrivalTicks;
            _lastArrivalTicks = nowTicks;

            if (gapTicks >= 0)
            {
                _gapCount++;
                _gapSumTicks += gapTicks;
                if (gapTicks > _gapMaxTicks)
                {
                    _gapMaxTicks = gapTicks;
                }
            }
        }
    }

    public bool TryConsumeInterval(out DiagnosticsSnapshot snapshot)
    {
        lock (_lock)
        {
            if (_intervalPackets == 0)
            {
                snapshot = default;
                return false;
            }

            double ticksToMs = 1000.0 / Stopwatch.Frequency;
            double avgGapMs = _gapCount > 0 ? (_gapSumTicks / (double)_gapCount) * ticksToMs : 0.0;
            double maxGapMs = _gapCount > 0 ? _gapMaxTicks * ticksToMs : 0.0;

            snapshot = new DiagnosticsSnapshot(
                _intervalPackets,
                _totalPackets,
                _gapCount,
                avgGapMs,
                maxGapMs,
                _lastPacket);

            _intervalPackets = 0;
            _gapCount = 0;
            _gapSumTicks = 0;
            _gapMaxTicks = 0;
            return true;
        }
    }
}

/// <summary>
/// Lock-free single-producer/single-consumer ring buffer so console printing stays off
/// the high-priority TCP read thread with zero per-packet allocations.
/// </summary>
internal sealed class PacketRingBuffer
{
    private readonly TouchPacket[] _buffer;
    private readonly int _mask;
    private long _head;
    private long _tail;
    private long _dropped;

    public PacketRingBuffer(int powerOfTwoCapacity)
    {
        if (powerOfTwoCapacity <= 0 || (powerOfTwoCapacity & (powerOfTwoCapacity - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(powerOfTwoCapacity), "Capacity must be a power of two.");
        }

        _buffer = new TouchPacket[powerOfTwoCapacity];
        _mask = powerOfTwoCapacity - 1;
    }

    public bool TryEnqueue(in TouchPacket packet)
    {
        long tail = Volatile.Read(ref _tail);
        long head = _head;

        if (head - tail >= _buffer.Length)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        _buffer[head & _mask] = packet;
        Volatile.Write(ref _head, head + 1);
        return true;
    }

    public bool TryDequeue(out TouchPacket packet)
    {
        long head = Volatile.Read(ref _head);
        long tail = _tail;

        if (tail == head)
        {
            packet = default;
            return false;
        }

        packet = _buffer[tail & _mask];
        Volatile.Write(ref _tail, tail + 1);
        return true;
    }

    public long ConsumeDroppedCount() => Interlocked.Exchange(ref _dropped, 0);
}
