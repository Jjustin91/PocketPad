using System.Diagnostics;

namespace OsuTouchpad.Receiver;

public readonly record struct LatencySample(
    TouchEventType Type,
    uint TouchTimestampMs,
    double TouchElapsedMs,
    double PcElapsedMs,
    double ExcessDelayMs,
    double DtTouchMs,
    double DtPcMs);

public readonly record struct LatencySummary(
    long SampleCount,
    double AvgExcessDelayMs,
    double MaxExcessDelayMs,
    double MaxAbsDtDriftMs);

/// <summary>
/// Compares phone hardware touch timestamps (MotionEvent.getEventTime()) against PC receive
/// timestamps (Stopwatch) to surface USB/TCP/batching jitter and excess transit delay.
/// Allocation-free on the hot path.
/// </summary>
public sealed class LatencyTracker
{
    private readonly object _lock = new();
    private readonly double _ticksToMs;

    private bool _initialized;
    private uint _prevTouchMs;
    private long _firstPcTicks;
    private long _prevPcTicks;
    private double _touchElapsedMs;
    private double _minOffsetMs;

    private long _intervalCount;
    private double _intervalExcessSumMs;
    private double _intervalExcessMaxMs;
    private double _intervalMaxAbsDtDriftMs;

    public LatencyTracker(long? stopwatchFrequency = null)
    {
        long freq = stopwatchFrequency ?? Stopwatch.Frequency;
        if (freq <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stopwatchFrequency), "Frequency must be positive.");
        }

        _ticksToMs = 1000.0 / freq;
    }

    /// <summary>Resets baseline clock tracking for a new connection while preserving pending interval stats.</summary>
    public void ResetBaseline()
    {
        lock (_lock)
        {
            _initialized = false;
            _prevTouchMs = 0;
            _firstPcTicks = 0;
            _prevPcTicks = 0;
            _touchElapsedMs = 0.0;
            _minOffsetMs = 0.0;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _initialized = false;
            _prevTouchMs = 0;
            _firstPcTicks = 0;
            _prevPcTicks = 0;
            _touchElapsedMs = 0.0;
            _minOffsetMs = 0.0;
            _intervalCount = 0;
            _intervalExcessSumMs = 0.0;
            _intervalExcessMaxMs = 0.0;
            _intervalMaxAbsDtDriftMs = 0.0;
        }
    }

    public void Record(in TouchPacket packet, long pcArrivalTicks, out LatencySample sample)
    {
        lock (_lock)
        {
            if (!_initialized)
            {
                _initialized = true;
                _prevTouchMs = packet.TimestampMs;
                _firstPcTicks = pcArrivalTicks;
                _prevPcTicks = pcArrivalTicks;
                _touchElapsedMs = 0.0;
                _minOffsetMs = 0.0;

                sample = new LatencySample(
                    packet.Type,
                    packet.TimestampMs,
                    TouchElapsedMs: 0.0,
                    PcElapsedMs: 0.0,
                    ExcessDelayMs: 0.0,
                    DtTouchMs: 0.0,
                    DtPcMs: 0.0);

                _intervalCount++;
                return;
            }

            uint rawTouchDelta = unchecked(packet.TimestampMs - _prevTouchMs);
            double dtTouchMs = rawTouchDelta <= 0x8000_0000u ? rawTouchDelta : 0.0;
            if (rawTouchDelta <= 0x8000_0000u)
            {
                _prevTouchMs = packet.TimestampMs;
                _touchElapsedMs += dtTouchMs;
            }

            double pcElapsedMs = (pcArrivalTicks - _firstPcTicks) * _ticksToMs;
            double dtPcMs = Math.Max(0.0, (pcArrivalTicks - _prevPcTicks) * _ticksToMs);
            _prevPcTicks = pcArrivalTicks;

            double offsetMs = pcElapsedMs - _touchElapsedMs;
            if (offsetMs < _minOffsetMs)
            {
                _minOffsetMs = offsetMs;
            }

            double excessDelayMs = Math.Max(0.0, offsetMs - _minOffsetMs);

            _intervalCount++;
            _intervalExcessSumMs += excessDelayMs;
            if (excessDelayMs > _intervalExcessMaxMs)
            {
                _intervalExcessMaxMs = excessDelayMs;
            }

            // Only compare inter-packet dt drift within an active stroke (skip idle gap before Down).
            if (packet.Type != TouchEventType.Down)
            {
                double absDrift = Math.Abs(dtPcMs - dtTouchMs);
                if (absDrift > _intervalMaxAbsDtDriftMs)
                {
                    _intervalMaxAbsDtDriftMs = absDrift;
                }
            }

            sample = new LatencySample(
                packet.Type,
                packet.TimestampMs,
                _touchElapsedMs,
                pcElapsedMs,
                excessDelayMs,
                dtTouchMs,
                dtPcMs);
        }
    }

    public bool TryConsumeInterval(out LatencySummary summary)
    {
        lock (_lock)
        {
            if (_intervalCount == 0)
            {
                summary = default;
                return false;
            }

            summary = new LatencySummary(
                _intervalCount,
                _intervalExcessSumMs / _intervalCount,
                _intervalExcessMaxMs,
                _intervalMaxAbsDtDriftMs);

            _intervalCount = 0;
            _intervalExcessSumMs = 0.0;
            _intervalExcessMaxMs = 0.0;
            _intervalMaxAbsDtDriftMs = 0.0;
            return true;
        }
    }
}
