using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using OsuTouchpad.Receiver;

namespace OsuTouchpad.TestClient;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (!TryParseArgs(args, out ClientOptions options, out bool showHelp))
        {
            PrintUsage();
            return 1;
        }

        if (showHelp)
        {
            PrintUsage();
            return 0;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Connecting to {options.Host}:{options.Port}..."));

        using var client = new TcpClient();
        try
        {
            client.Connect(options.Host, options.Port);
            client.NoDelay = true;
        }
        catch (SocketException ex)
        {
            Console.Error.WriteLine($"Could not connect to {options.Host}:{options.Port}: {ex.Message}");
            Console.Error.WriteLine("Make sure OsuTouchpad.Receiver is running first.");
            return 1;
        }

        using NetworkStream stream = client.GetStream();

        int moveSteps = Math.Max(1, (int)Math.Round(options.DurationSeconds * options.RateHz));
        double periodTicks = Stopwatch.Frequency / options.RateHz;

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Connected. Sending circular motion: {options.RateHz:F0} Hz, {options.DurationSeconds:F1} s, {options.Revolutions:F1} rev(s), radius={options.Radius:F2}, chunk={options.ChunkSize} B"));

        byte[] packetBuffer = new byte[PacketParser.PacketSize];
        Stopwatch clock = Stopwatch.StartNew();
        long startTicks = Stopwatch.GetTimestamp();

        int sentPackets = 0;
        ushort lastX = 0;
        ushort lastY = 0;

        try
        {
            // Initial touch-down at angle 0 (rightmost point of the circle).
            ComputeCirclePoint(0.0, options.Radius, out lastX, out lastY);
            SendPacket(
                stream,
                packetBuffer,
                new TouchPacket(TouchEventType.Down, PointerId: 0, lastX, lastY, Pressure: 32768, TimestampMs: 0),
                options.ChunkSize);
            sentPackets++;

            // Circular move samples.
            for (int step = 1; step <= moveSteps; step++)
            {
                if (cts.IsCancellationRequested)
                {
                    break;
                }

                long targetTicks = startTicks + (long)Math.Round(step * periodTicks);
                WaitUntil(targetTicks, cts.Token);
                if (cts.IsCancellationRequested)
                {
                    break;
                }

                double progress = (double)step / moveSteps;
                double angle = 2.0 * Math.PI * options.Revolutions * progress;
                ComputeCirclePoint(angle, options.Radius, out lastX, out lastY);

                uint timestampMs = (uint)clock.ElapsedMilliseconds;
                SendPacket(
                    stream,
                    packetBuffer,
                    new TouchPacket(TouchEventType.Move, PointerId: 0, lastX, lastY, Pressure: 32768, timestampMs),
                    options.ChunkSize);
                sentPackets++;
            }

            // Final touch-up at the last position.
            uint upTimestampMs = (uint)clock.ElapsedMilliseconds;
            SendPacket(
                stream,
                packetBuffer,
                new TouchPacket(TouchEventType.Up, PointerId: 0, lastX, lastY, Pressure: 0, upTimestampMs),
                options.ChunkSize);
            sentPackets++;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"Connection lost after {sentPackets} packets: {ex.Message}");
            return 1;
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Done. Sent {sentPackets} packets in {clock.Elapsed.TotalSeconds:F2} s."));
        return 0;
    }

    private static void ComputeCirclePoint(double angleRadians, double radius, out ushort x, out ushort y)
    {
        double normX = Math.Clamp(0.5 + radius * Math.Cos(angleRadians), 0.0, 1.0);
        double normY = Math.Clamp(0.5 + radius * Math.Sin(angleRadians), 0.0, 1.0);
        x = (ushort)Math.Round(normX * 65535.0);
        y = (ushort)Math.Round(normY * 65535.0);
    }

    private static void SendPacket(NetworkStream stream, byte[] packetBuffer, in TouchPacket packet, int chunkSize)
    {
        PacketParser.Write(in packet, packetBuffer);

        if (chunkSize >= PacketParser.PacketSize)
        {
            stream.Write(packetBuffer, 0, PacketParser.PacketSize);
            return;
        }

        int offset = 0;
        while (offset < PacketParser.PacketSize)
        {
            int count = Math.Min(chunkSize, PacketParser.PacketSize - offset);
            stream.Write(packetBuffer, offset, count);
            stream.Flush();
            offset += count;
        }
    }

    private static void WaitUntil(long targetTicks, CancellationToken token)
    {
        long sleepThresholdTicks = (long)(Stopwatch.Frequency * 0.016); // ~16 ms
        while (!token.IsCancellationRequested)
        {
            long remaining = targetTicks - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                return;
            }

            if (remaining > sleepThresholdTicks)
            {
                Thread.Sleep(1);
            }
            else
            {
                Thread.SpinWait(64);
            }
        }
    }

    private static bool TryParseArgs(string[] args, out ClientOptions options, out bool showHelp)
    {
        string host = "127.0.0.1";
        int port = TcpServer.DefaultPort;
        double rateHz = 120.0;
        double durationSeconds = 3.0;
        double revolutions = 2.0;
        double radius = 0.35;
        int chunkSize = PacketParser.PacketSize;
        showHelp = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "-h" or "--help")
            {
                showHelp = true;
                options = new ClientOptions(host, port, rateHz, durationSeconds, revolutions, radius, chunkSize);
                return true;
            }

            if (arg == "--host")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    Console.Error.WriteLine("Missing value for --host.");
                    options = default;
                    return false;
                }

                host = args[++i];
                continue;
            }

            if (arg is "-p" or "--port")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
                {
                    Console.Error.WriteLine("Invalid value for --port (expected 1..65535).");
                    options = default;
                    return false;
                }

                continue;
            }

            if (arg == "--rate")
            {
                if (i + 1 >= args.Length || !double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out rateHz) || rateHz is <= 0 or > 10000)
                {
                    Console.Error.WriteLine("Invalid value for --rate (expected 0 < hz <= 10000).");
                    options = default;
                    return false;
                }

                continue;
            }

            if (arg == "--duration")
            {
                if (i + 1 >= args.Length || !double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out durationSeconds) || durationSeconds <= 0)
                {
                    Console.Error.WriteLine("Invalid value for --duration (expected > 0 seconds).");
                    options = default;
                    return false;
                }

                continue;
            }

            if (arg == "--revolutions")
            {
                if (i + 1 >= args.Length || !double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out revolutions) || revolutions <= 0)
                {
                    Console.Error.WriteLine("Invalid value for --revolutions (expected > 0).");
                    options = default;
                    return false;
                }

                continue;
            }

            if (arg == "--radius")
            {
                if (i + 1 >= args.Length || !double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out radius) || radius is <= 0 or > 0.5)
                {
                    Console.Error.WriteLine("Invalid value for --radius (expected 0 < r <= 0.5).");
                    options = default;
                    return false;
                }

                continue;
            }

            if (arg == "--chunk-size")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out chunkSize) || chunkSize is < 1 or > PacketParser.PacketSize)
                {
                    Console.Error.WriteLine($"Invalid value for --chunk-size (expected 1..{PacketParser.PacketSize}).");
                    options = default;
                    return false;
                }

                continue;
            }

            Console.Error.WriteLine($"Unknown argument: {arg}");
            options = default;
            return false;
        }

        options = new ClientOptions(host, port, rateHz, durationSeconds, revolutions, radius, chunkSize);
        return true;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: OsuTouchpad.TestClient [options]");
        Console.WriteLine("  --host <ip>            Receiver host (default: 127.0.0.1)");
        Console.WriteLine("  -p, --port <port>      Receiver port (default: 5005)");
        Console.WriteLine("  --rate <hz>            Packet rate in Hz (default: 120)");
        Console.WriteLine("  --duration <sec>       Motion duration in seconds (default: 3.0)");
        Console.WriteLine("  --revolutions <n>      Number of full circles (default: 2.0)");
        Console.WriteLine("  --radius <0..0.5>      Normalized circle radius (default: 0.35)");
        Console.WriteLine("  --chunk-size <1..12>   Bytes per write to test split TCP reads (default: 12)");
        Console.WriteLine("  -h, --help             Show this help");
    }

    private readonly record struct ClientOptions(
        string Host,
        int Port,
        double RateHz,
        double DurationSeconds,
        double Revolutions,
        double Radius,
        int ChunkSize);
}
