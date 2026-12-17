using OsuTouchpad.Receiver;
using Xunit;

namespace OsuTouchpad.Tests;

public sealed class LatencyTrackerTests
{
    private const long FreqPerMs = 1_000; // 1 tick = 1 ms when frequency = 1_000_000 / 1000
    private const long FakeFrequency = 1_000_000; // 1000 ticks per millisecond

    [Fact]
    public void Record_ComputesExcessTransitDelayAndDtDriftAccurately()
    {
        var tracker = new LatencyTracker(FakeFrequency);

        // Packet 0 (Down): touchTs=1000, pcTicks=50_000_000 (0 ms elapsed)
        tracker.Record(new TouchPacket(TouchEventType.Down, 0, 0, 0, 0, 1000), 50_000_000, out LatencySample s0);
        // Packet 1 (Move): +8 ms phone, +8.5 ms PC -> excess = +0.5 ms, dtDrift = 0.5 ms
        tracker.Record(new TouchPacket(TouchEventType.Move, 0, 100, 100, 0, 1008), 50_000_000 + (long)(8.5 * FreqPerMs), out LatencySample s1);
        // Packet 2 (Move): +16 ms phone, +19.0 ms PC -> excess = +3.0 ms, dtTouch=8.0, dtPc=10.5 (drift=2.5 ms)
        tracker.Record(new TouchPacket(TouchEventType.Move, 0, 200, 200, 0, 1016), 50_000_000 + (long)(19.0 * FreqPerMs), out LatencySample s2);

        Assert.Equal(0.0, s0.ExcessDelayMs, precision: 3);
        Assert.Equal(0.5, s1.ExcessDelayMs, precision: 3);
        Assert.Equal(8.0, s1.DtTouchMs, precision: 3);
        Assert.Equal(8.5, s1.DtPcMs, precision: 3);

        Assert.Equal(3.0, s2.ExcessDelayMs, precision: 3);
        Assert.Equal(8.0, s2.DtTouchMs, precision: 3);
        Assert.Equal(10.5, s2.DtPcMs, precision: 3);

        Assert.True(tracker.TryConsumeInterval(out LatencySummary summary));
        Assert.Equal(3, summary.SampleCount);
        Assert.Equal((0.0 + 0.5 + 3.0) / 3.0, summary.AvgExcessDelayMs, precision: 3);
        Assert.Equal(3.0, summary.MaxExcessDelayMs, precision: 3);
        Assert.Equal(2.5, summary.MaxAbsDtDriftMs, precision: 3);
    }

    [Fact]
    public void Record_RebaselinesWhenFasterPacketArrives_AndHandles32BitWraparound()
    {
        var tracker = new LatencyTracker(FakeFrequency);

        // First packet arrived slightly delayed (say +2 ms), second packet arrives 6 ms later on PC for an 8 ms phone step (2 ms faster -> new min baseline!)
        tracker.Record(new TouchPacket(TouchEventType.Down, 0, 0, 0, 0, 0xFFFF_FFFCu), 10_000_000, out _);
        tracker.Record(new TouchPacket(TouchEventType.Move, 0, 10, 10, 0, 0x0000_0004u), 10_000_000 + 6 * FreqPerMs, out LatencySample faster);
        // Third packet arrives 8 ms later on both clocks -> stays at 0 excess delay relative to new min baseline
        tracker.Record(new TouchPacket(TouchEventType.Move, 0, 20, 20, 0, 0x0000_000Cu), 10_000_000 + 14 * FreqPerMs, out LatencySample steady);

        Assert.Equal(8.0, faster.TouchElapsedMs, precision: 3);
        Assert.Equal(0.0, faster.ExcessDelayMs, precision: 3);
        Assert.Equal(16.0, steady.TouchElapsedMs, precision: 3);
        Assert.Equal(0.0, steady.ExcessDelayMs, precision: 3);

        tracker.Reset();
        Assert.False(tracker.TryConsumeInterval(out _));
    }
}
