using System.Diagnostics;
using System.Globalization;
using System.Net;

namespace OsuTouchpad.Receiver;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (!TryParseArgs(args, out int? portOverride, out string? configPathArg, out bool printPackets, out bool enableCursor, out bool forceDisableFilter, out bool latencyMode, out bool showHelp))
        {
            PrintUsage();
            return 1;
        }

        if (showHelp)
        {
            PrintUsage();
            return 0;
        }

        string configPath = string.IsNullOrWhiteSpace(configPathArg)
            ? ConfigLoader.ResolveDefaultConfigPath()
            : Path.GetFullPath(configPathArg);

        ReceiverConfig initialConfig;
        try
        {
            initialConfig = ConfigLoader.LoadOrCreate(configPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to load config '{configPath}': {ex.Message}");
            return 1;
        }

        int listenPort = portOverride ?? initialConfig.Port;

        CursorOutput.EnsureDpiAware();
        var cursorOutput = new CursorOutput();

        AreaMapper initialMapper = initialConfig.CreateMapper(
            cursorOutput.Monitors,
            cursorOutput.PrimaryMonitor,
            out MonitorInfo initialMonitor,
            out bool initialMonitorFallback);
        OneEuroFilter2D initialFilter = initialConfig.CreateFilter(forceDisableFilter);
        RadialDeadzoneFilter initialDeadzone = initialConfig.CreateDeadzone(initialMapper);

        TouchCursorController? cursorController = enableCursor
            ? new TouchCursorController(cursorOutput, initialMapper, initialFilter, initialDeadzone)
            : null;

        var diagnostics = new ReceiverDiagnostics();
        var logQueue = printPackets ? new PacketRingBuffer(4096) : null;
        var latencyTracker = latencyMode ? new LatencyTracker() : null;
        var latencyQueue = latencyMode ? new LatencyRingBuffer(4096) : null;

        using var stopSignal = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopSignal.Set();
        };

        using var configWatcher = new ConfigWatcher(
            configPath,
            onReloaded: updatedConfig =>
            {
                cursorOutput.RefreshMetrics();
                AreaMapper updatedMapper = updatedConfig.CreateMapper(
                    cursorOutput.Monitors,
                    cursorOutput.PrimaryMonitor,
                    out MonitorInfo selectedMonitor,
                    out bool monitorFallback);
                OneEuroFilter2D updatedFilter = updatedConfig.CreateFilter(forceDisableFilter);
                RadialDeadzoneFilter updatedDeadzone = updatedConfig.CreateDeadzone(updatedMapper);

                cursorController?.UpdateMapper(updatedMapper);
                cursorController?.UpdateFilter(updatedFilter);
                cursorController?.UpdateDeadzone(updatedDeadzone);

                Console.WriteLine($"[Config] Reloaded: {FormatMappingSummary(updatedConfig, updatedMapper, selectedMonitor)} | {FormatFilterSummary(updatedFilter.Options)} | {FormatDeadzoneSummary(updatedConfig.Deadzone, updatedDeadzone.Options)}");
                if (monitorFallback)
                {
                    Console.WriteLine($"[Config] Warning: monitor index {updatedConfig.Monitor} not found; using [{selectedMonitor.Index}] {selectedMonitor.DeviceName}.");
                }

                if (portOverride is null && updatedConfig.Port != listenPort)
                {
                    Console.WriteLine($"[Config] Note: port changed ({listenPort} -> {updatedConfig.Port}); restart receiver to rebind.");
                }
            },
            onError: message =>
            {
                Console.Error.WriteLine($"[Config] Reload failed (keeping previous config): {message}");
            });

        using var server = new TcpServer(
            listenPort,
            onPacket: (in TouchPacket packet) =>
            {
                long arrivalTicks = latencyTracker is not null ? Stopwatch.GetTimestamp() : 0L;
                cursorController?.HandlePacket(in packet);
                diagnostics.Record(in packet);
                if (latencyTracker is not null)
                {
                    latencyTracker.Record(in packet, arrivalTicks, out LatencySample sample);
                    latencyQueue!.TryEnqueue(in sample);
                }

                logQueue?.TryEnqueue(in packet);
            },
            onClientConnected: endpoint =>
            {
                cursorController?.Reset();
                diagnostics.OnClientConnected();
                latencyTracker?.ResetBaseline();
                Console.WriteLine($"[TCP] Client connected: {endpoint}");
            },
            onClientDisconnected: reason =>
            {
                cursorController?.Reset();
                diagnostics.OnClientDisconnected();
                latencyTracker?.ResetBaseline();
                Console.WriteLine($"[TCP] Client disconnected ({reason}). Waiting for next client...");
            });

        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to start TCP receiver on 127.0.0.1:{listenPort}: {ex.Message}");
            return 1;
        }

        ScreenRect vd = cursorOutput.VirtualDesktop;

        Console.WriteLine($"PocketPad Receiver listening on {IPAddress.Loopback}:{server.BoundPort}");
        Console.WriteLine($"Config: {configWatcher.ConfigPath} (hot-reload active)");
        Console.WriteLine($"Virtual desktop: ({vd.X}, {vd.Y}) {vd.Width}x{vd.Height}");
        Console.WriteLine("Monitors:");
        foreach (MonitorInfo mon in cursorOutput.Monitors)
        {
            string primaryTag = mon.IsPrimary ? " (primary)" : string.Empty;
            Console.WriteLine($"  [{mon.Index}] {mon.DeviceName}{primaryTag}: ({mon.Bounds.X}, {mon.Bounds.Y}) {mon.Bounds.Width}x{mon.Bounds.Height}");
        }

        Console.WriteLine($"Active mapping: {FormatMappingSummary(initialConfig, initialMapper, initialMonitor)}");
        Console.WriteLine($"Smoothing:      {FormatFilterSummary(initialFilter.Options)}");
        Console.WriteLine($"Deadzone:       {FormatDeadzoneSummary(initialConfig.Deadzone, initialDeadzone.Options)}");
        if (initialMonitorFallback)
        {
            Console.WriteLine($"Warning: monitor index {initialConfig.Monitor} not found; using [{initialMonitor.Index}] {initialMonitor.DeviceName}.");
        }

        Console.WriteLine(enableCursor
            ? "Cursor output: ENABLED (SendInput absolute virtual desktop)."
            : "Cursor output: DISABLED (--no-cursor dry-run mode).");
        Console.WriteLine(latencyMode
            ? "Diagnostics:   LATENCY MODE (--latency: logging touch timestamp vs PC receive time)."
            : printPackets
                ? "Logging:       every packet + 1 Hz stats."
                : "Logging:       1 Hz stats (pass --print-packets or --latency for detailed logs).");
        Console.WriteLine("Press Ctrl+C to stop.");

        long lastStatsTicks = Stopwatch.GetTimestamp();
        long statsIntervalTicks = Stopwatch.Frequency; // 1 second

        while (!stopSignal.IsSet)
        {
            bool drainedAny = DrainLogQueue(logQueue) | DrainLatencyQueue(latencyQueue);

            long nowTicks = Stopwatch.GetTimestamp();
            long elapsedTicks = nowTicks - lastStatsTicks;
            if (elapsedTicks >= statsIntervalTicks)
            {
                double elapsedSeconds = (double)elapsedTicks / Stopwatch.Frequency;
                lastStatsTicks = nowTicks;

                if (diagnostics.TryConsumeInterval(out DiagnosticsSnapshot snapshot))
                {
                    LatencySummary? latencySummary = latencyTracker is not null && latencyTracker.TryConsumeInterval(out LatencySummary ls)
                        ? ls
                        : null;
                    long droppedLines = (logQueue?.ConsumeDroppedCount() ?? 0) + (latencyQueue?.ConsumeDroppedCount() ?? 0);
                    PrintStats(in snapshot, elapsedSeconds, droppedLines, latencySummary);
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
        DrainLatencyQueue(latencyQueue);
        long finalElapsedTicks = Math.Max(1, Stopwatch.GetTimestamp() - lastStatsTicks);
        if (diagnostics.TryConsumeInterval(out DiagnosticsSnapshot finalSnapshot))
        {
            LatencySummary? finalLatency = latencyTracker is not null && latencyTracker.TryConsumeInterval(out LatencySummary fls)
                ? fls
                : null;
            long droppedLines = (logQueue?.ConsumeDroppedCount() ?? 0) + (latencyQueue?.ConsumeDroppedCount() ?? 0);
            PrintStats(
                in finalSnapshot,
                (double)finalElapsedTicks / Stopwatch.Frequency,
                droppedLines,
                finalLatency);
        }

        return 0;
    }

    private static string FormatMappingSummary(ReceiverConfig config, AreaMapper mapper, MonitorInfo monitor)
    {
        ScreenRect t = mapper.TargetRect;
        string targetMode = config.TargetRect is not null
            ? "custom"
            : config.UseOsuPlayfield
                ? $"osuPlayfield on mon[{monitor.Index}]"
                : $"mon[{monitor.Index}]";

        string areaDesc = mapper.UseMm
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"mm=({mapper.EffectiveWidth:F1}x{mapper.EffectiveHeight:F1} @ {mapper.CenterX:F1},{mapper.CenterY:F1} on {mapper.PhoneWidth:F1}x{mapper.PhoneHeight:F1})")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"src=({mapper.EffectiveSrcX:F3},{mapper.EffectiveSrcY:F3} {mapper.EffectiveSrcW:F3}x{mapper.EffectiveSrcH:F3})");

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{areaDesc} -> {targetMode} ({t.X},{t.Y} {t.Width}x{t.Height}) | rot={mapper.RotationDegrees:F1}deg | lockAspect={config.Area.LockAspectRatio} | invX={mapper.InvertX} invY={mapper.InvertY}");
    }

    private static string FormatFilterSummary(OneEuroFilterOptions options)
    {
        if (!options.Enabled)
        {
            return "Smoothing Filter OFF";
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Smoothing Filter ON (minCutoff={options.MinCutoff:F2}, beta={options.Beta:F3}, dCutoff={options.DCutoff:F2})");
    }

    private static string FormatDeadzoneSummary(DeadzoneConfig cfg, RadialDeadzoneOptions options)
    {
        if (!options.Enabled || options.RadiusPx <= 0.0)
        {
            return "PinpointDeadzone OFF";
        }

        string release = options.ReleaseSpeedPxPerSec > 0.0
            ? string.Create(CultureInfo.InvariantCulture, $"release={options.ReleaseSpeedPxPerSec:F0} px/s")
            : "fixed leash";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"PinpointDeadzone ON (radius={cfg.RadiusMm:F2} mm ≈ {options.RadiusPx:F1} px, {release})");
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

    private static bool DrainLatencyQueue(LatencyRingBuffer? queue)
    {
        if (queue is null)
        {
            return false;
        }

        bool drainedAny = false;
        while (queue.TryDequeue(out LatencySample sample))
        {
            drainedAny = true;
            string typeLabel = sample.Type switch
            {
                TouchEventType.Down => "DOWN",
                TouchEventType.Move => "MOVE",
                TouchEventType.Up => "UP  ",
                _ => "????",
            };

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[Latency] {typeLabel}  touchTs={sample.TouchTimestampMs,10} ms (+{sample.TouchElapsedMs,8:F1} ms) | pcRecv=+{sample.PcElapsedMs,8:F1} ms | excess=+{sample.ExcessDelayMs,5:F2} ms | dtTouch={sample.DtTouchMs,5:F1} ms dtPc={sample.DtPcMs,5:F2} ms"));
        }

        return drainedAny;
    }

    private static void PrintStats(
        in DiagnosticsSnapshot snapshot,
        double elapsedSeconds,
        long droppedLogLines,
        LatencySummary? latencySummary)
    {
        double packetsPerSec = snapshot.IntervalPackets / Math.Max(0.001, elapsedSeconds);
        string gapSummary = snapshot.GapCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"avg={snapshot.AvgGapMs:F2} ms max={snapshot.MaxGapMs:F2} ms")
            : "n/a";
        string latencySuffix = latencySummary is { } ls
            ? string.Create(
                CultureInfo.InvariantCulture,
                $" | transit +avg={ls.AvgExcessDelayMs:F2} ms +max={ls.MaxExcessDelayMs:F2} ms dtDriftMax={ls.MaxAbsDtDriftMs:F2} ms")
            : string.Empty;
        string droppedSuffix = droppedLogLines > 0
            ? string.Create(CultureInfo.InvariantCulture, $" | droppedDisplay={droppedLogLines}")
            : string.Empty;

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[Stats] {packetsPerSec,6:F1} pkt/s | gap {gapSummary}{latencySuffix} | last={snapshot.LastPacket.Type} ({snapshot.LastPacket.X}, {snapshot.LastPacket.Y}) [{snapshot.LastPacket.NormalizedX:F3}, {snapshot.LastPacket.NormalizedY:F3}] | total={snapshot.TotalPackets}{droppedSuffix}"));
    }

    private static bool TryParseArgs(
        string[] args,
        out int? portOverride,
        out string? configPath,
        out bool printPackets,
        out bool enableCursor,
        out bool forceDisableFilter,
        out bool latencyMode,
        out bool showHelp)
    {
        portOverride = null;
        configPath = null;
        printPackets = false;
        enableCursor = true;
        forceDisableFilter = false;
        latencyMode = false;
        showHelp = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "-h" or "--help")
            {
                showHelp = true;
                return true;
            }

            if (arg is "-v" or "--print-packets")
            {
                printPackets = true;
                continue;
            }

            if (arg is "-q" or "--stats-only")
            {
                printPackets = false;
                continue;
            }

            if (arg == "--no-cursor")
            {
                enableCursor = false;
                continue;
            }

            if (arg == "--no-filter")
            {
                forceDisableFilter = true;
                continue;
            }

            if (arg is "-l" or "--latency")
            {
                latencyMode = true;
                continue;
            }

            if (arg is "-c" or "--config")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    Console.Error.WriteLine("Missing value for --config.");
                    return false;
                }

                configPath = args[++i];
                continue;
            }

            if (arg is "-p" or "--port")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort) || parsedPort is < 1 or > 65535)
                {
                    Console.Error.WriteLine("Invalid value for --port (expected 1..65535).");
                    return false;
                }

                portOverride = parsedPort;
                continue;
            }

            Console.Error.WriteLine($"Unknown argument: {arg}");
            return false;
        }

        return true;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: OsuTouchpad.Receiver [--config <path>] [--port <1..65535>] [--print-packets] [--latency] [--no-cursor] [--no-filter]");
        Console.WriteLine("  -c, --config <path>   Path to config.json (default: ./config.json or pc/OsuTouchpad.Receiver/config.json)");
        Console.WriteLine("  -p, --port <port>     Override TCP port from config.json (1..65535)");
        Console.WriteLine("  -v, --print-packets   Print every received packet in addition to 1 Hz stats");
        Console.WriteLine("  -q, --stats-only      Print only 1 Hz diagnostics (default)");
        Console.WriteLine("  -l, --latency         Diagnostic mode: log phone touch timestamp vs PC receive time");
        Console.WriteLine("      --no-cursor       Disable SendInput cursor movement (dry-run)");
        Console.WriteLine("      --no-filter       Force OneEuroFilter off regardless of config.json");
        Console.WriteLine("  -h, --help            Show this help");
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

internal sealed class LatencyRingBuffer
{
    private readonly LatencySample[] _buffer;
    private readonly int _mask;
    private long _head;
    private long _tail;
    private long _dropped;

    public LatencyRingBuffer(int powerOfTwoCapacity)
    {
        if (powerOfTwoCapacity <= 0 || (powerOfTwoCapacity & (powerOfTwoCapacity - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(powerOfTwoCapacity), "Capacity must be a power of two.");
        }

        _buffer = new LatencySample[powerOfTwoCapacity];
        _mask = powerOfTwoCapacity - 1;
    }

    public bool TryEnqueue(in LatencySample sample)
    {
        long tail = Volatile.Read(ref _tail);
        long head = _head;

        if (head - tail >= _buffer.Length)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        _buffer[head & _mask] = sample;
        Volatile.Write(ref _head, head + 1);
        return true;
    }

    public bool TryDequeue(out LatencySample sample)
    {
        long head = Volatile.Read(ref _head);
        long tail = _tail;

        if (tail == head)
        {
            sample = default;
            return false;
        }

        sample = _buffer[tail & _mask];
        Volatile.Write(ref _tail, tail + 1);
        return true;
    }

    public long ConsumeDroppedCount() => Interlocked.Exchange(ref _dropped, 0);
}
