using OsuTouchpad.Receiver;
using Xunit;

namespace OsuTouchpad.Tests;

public sealed class OneEuroFilterTests
{
    [Fact]
    public void Filter_FirstSampleAndFirstAfterReset_PassThroughUnchanged()
    {
        var filter = new OneEuroFilter2D(new OneEuroFilterOptions(Enabled: true, MinCutoff: 1.5, Beta: 0.05, DCutoff: 1.0));

        filter.Filter(250.5, 750.25, timestampMs: 1000, out double x1, out double y1);
        Assert.Equal(250.5, x1, precision: 6);
        Assert.Equal(750.25, y1, precision: 6);

        // Move a bit, then reset (simulating a new touch-down across the screen)
        filter.Filter(260.0, 760.0, timestampMs: 1008, out _, out _);
        filter.Reset();

        filter.Filter(1850.0, 990.0, timestampMs: 1200, out double x2, out double y2);
        Assert.Equal(1850.0, x2, precision: 6);
        Assert.Equal(990.0, y2, precision: 6);
    }

    [Fact]
    public void Filter_ReducesHighFrequencyJitterAtSlowSpeeds()
    {
        var filter = new OneEuroFilter2D(new OneEuroFilterOptions(Enabled: true, MinCutoff: 1.5, Beta: 0.05, DCutoff: 1.0));

        const double center = 500.0;
        const double jitterAmplitude = 5.0;

        double rawSqErrSum = 0.0;
        double filteredSqErrSum = 0.0;
        int samples = 120; // 1 second at 120 Hz (8 ms step)

        for (int i = 0; i < samples; i++)
        {
            double noise = (i % 2 == 0 ? 1.0 : -1.0) * jitterAmplitude;
            double raw = center + noise;
            uint ts = (uint)(1000 + i * 8);

            filter.Filter(raw, raw, ts, out double fx, out _);

            if (i >= 10)
            {
                rawSqErrSum += (raw - center) * (raw - center);
                filteredSqErrSum += (fx - center) * (fx - center);
            }
        }

        double rawRms = Math.Sqrt(rawSqErrSum / (samples - 10));
        double filteredRms = Math.Sqrt(filteredSqErrSum / (samples - 10));

        Assert.Equal(jitterAmplitude, rawRms, precision: 3);
        Assert.True(filteredRms < rawRms * 0.25, $"Expected strong jitter attenuation, got filteredRms={filteredRms:F3} vs rawRms={rawRms:F3}");
    }

    [Fact]
    public void Filter_TracksFastFlickWithMuchLessLagThanFixedLowPass()
    {
        // Compare adaptive 1€ filter (beta = 0.05) against fixed low-pass (beta = 0.0)
        // on a fast linear flick at 6000 px/s (~50 px per 8.33 ms step).
        var adaptive = new OneEuroFilter2D(new OneEuroFilterOptions(Enabled: true, MinCutoff: 1.5, Beta: 0.05, DCutoff: 1.0));
        var fixedLowPass = new OneEuroFilter2D(new OneEuroFilterOptions(Enabled: true, MinCutoff: 1.5, Beta: 0.0, DCutoff: 1.0));

        double adaptiveLag = 0.0;
        double fixedLag = 0.0;

        for (int i = 0; i < 30; i++)
        {
            double x = i * 50.0; // 1500 px over 240 ms (~6250 px/s)
            uint ts = (uint)(1000 + i * 8);

            adaptive.Filter(x, 500.0, ts, out double ax, out _);
            fixedLowPass.Filter(x, 500.0, ts, out double fx, out _);

            adaptiveLag = x - ax;
            fixedLag = x - fx;
        }

        Assert.True(adaptiveLag < 15.0, $"Expected low lag on fast flick, got {adaptiveLag:F2} px");
        Assert.True(adaptiveLag < fixedLag * 0.1, $"Expected adaptive lag ({adaptiveLag:F2}) << fixed low-pass lag ({fixedLag:F2})");
    }

    [Fact]
    public void Filter_UsesPacketTimestampsNotWallClockTime()
    {
        var filterA = new OneEuroFilter2D(new OneEuroFilterOptions(Enabled: true, MinCutoff: 1.5, Beta: 0.05, DCutoff: 1.0));
        var filterB = new OneEuroFilter2D(new OneEuroFilterOptions(Enabled: true, MinCutoff: 1.5, Beta: 0.05, DCutoff: 1.0));

        (double X, double Y, uint Ts)[] sequence =
        [
            (100.0, 200.0, 5000u),
            (130.0, 210.0, 5008u),
            (190.0, 250.0, 5016u),
            (205.0, 260.0, 5024u),
        ];

        double ax = 0, ay = 0, bx = 0, by = 0;
        foreach (var s in sequence)
        {
            filterA.Filter(s.X, s.Y, s.Ts, out ax, out ay);
        }

        foreach (var s in sequence)
        {
            Thread.Sleep(5); // Different PC arrival timing, identical packet timestamps
            filterB.Filter(s.X, s.Y, s.Ts, out bx, out by);
        }

        Assert.Equal(ax, bx, precision: 12);
        Assert.Equal(ay, by, precision: 12);
    }

    [Fact]
    public void Filter_HandlesZeroDeltaBackwardAnd32BitTimestampWraparound()
    {
        var filter = new OneEuroFilter2D(new OneEuroFilterOptions(Enabled: true, MinCutoff: 1.5, Beta: 0.05, DCutoff: 1.0));

        // Near uint.MaxValue wrap-around: 0xFFFFFFFC -> 0x00000004 is exactly +8 ms.
        filter.Filter(100.0, 100.0, 0xFFFF_FFFCu, out double x0, out double y0);
        filter.Filter(120.0, 140.0, 0x0000_0004u, out double x1, out double y1);
        // Same timestamp (delta == 0)
        filter.Filter(125.0, 145.0, 0x0000_0004u, out double x2, out double y2);
        // Out-of-order slightly backward timestamp
        filter.Filter(130.0, 150.0, 0x0000_0001u, out double x3, out double y3);

        Assert.Equal(100.0, x0, precision: 6);
        Assert.True(double.IsFinite(x1) && double.IsFinite(y1));
        Assert.InRange(x1, 100.0, 120.0);
        Assert.InRange(y1, 100.0, 140.0);
        Assert.True(double.IsFinite(x2) && double.IsFinite(y2));
        Assert.True(double.IsFinite(x3) && double.IsFinite(y3));
    }

    [Fact]
    public void Filter_DisabledPassesThroughUnchanged()
    {
        var filter = new OneEuroFilter2D(new OneEuroFilterOptions(Enabled: false, MinCutoff: 1.5, Beta: 0.05, DCutoff: 1.0));

        filter.Filter(100.0, 200.0, 100, out double x1, out double y1);
        filter.Filter(110.5, 220.25, 108, out double x2, out double y2);

        Assert.Equal(100.0, x1);
        Assert.Equal(200.0, y1);
        Assert.Equal(110.5, x2);
        Assert.Equal(220.25, y2);
    }

    [Theory]
    [InlineData(0.0, 0.05, 1.0)]
    [InlineData(-1.0, 0.05, 1.0)]
    [InlineData(1.5, -0.01, 1.0)]
    [InlineData(1.5, 0.05, 0.0)]
    [InlineData(double.NaN, 0.05, 1.0)]
    public void Filter_ValidatesParameters(double minCutoff, double beta, double dCutoff)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OneEuroFilter1D(minCutoff, beta, dCutoff));
    }

    [Fact]
    public void TouchCursorController_ResetsFilterOnTouchDown_AndFiltersMoves()
    {
        var fakeOutput = new FakeOutput(new ScreenRect(0, 0, 1001, 1001));
        var mapper = new AreaMapper(new AreaMappingOptions(), fakeOutput.PrimaryMonitor);
        var filter = new OneEuroFilter2D(new OneEuroFilterOptions(Enabled: true, MinCutoff: 1.0, Beta: 0.0, DCutoff: 1.0));
        var controller = new TouchCursorController(fakeOutput, mapper, filter);

        // Stroke 1: Down at (0, 0), Move slightly right (100, 0), Up
        controller.HandlePacket(new TouchPacket(TouchEventType.Down, 0, 0, 0, 100, 100));
        controller.HandlePacket(new TouchPacket(TouchEventType.Move, 0, 6554, 0, 100, 108)); // ~100 px
        controller.HandlePacket(new TouchPacket(TouchEventType.Up, 0, 6554, 0, 0, 116));

        // Stroke 2: Down at opposite corner (1000, 1000) — MUST jump directly there with zero glide!
        controller.HandlePacket(new TouchPacket(TouchEventType.Down, 0, 65535, 65535, 100, 200));

        Assert.Equal(3, fakeOutput.Moves.Count);
        // Stroke 1 Down: exact (0, 0)
        Assert.Equal(0.0, fakeOutput.Moves[0].X, precision: 4);
        Assert.Equal(0.0, fakeOutput.Moves[0].Y, precision: 4);
        // Stroke 1 Move: filtered (strictly between 0 and ~100)
        Assert.InRange(fakeOutput.Moves[1].X, 0.5, 95.0);
        // Stroke 2 Down: reset on down -> exact (1000, 1000), zero glide from stroke 1
        Assert.Equal(1000.0, fakeOutput.Moves[2].X, precision: 4);
        Assert.Equal(1000.0, fakeOutput.Moves[2].Y, precision: 4);

        // Toggle filter off via hot swap and confirm raw pass-through
        controller.UpdateFilter(new OneEuroFilter2D(new OneEuroFilterOptions(Enabled: false)));
        controller.HandlePacket(new TouchPacket(TouchEventType.Move, 0, 32768, 32768, 100, 208));
        Assert.InRange(fakeOutput.Moves[3].X, 499.9, 500.1);
        Assert.InRange(fakeOutput.Moves[3].Y, 499.9, 500.1);
    }

    private sealed class FakeOutput : ICursorOutput
    {
        public FakeOutput(ScreenRect primary)
        {
            PrimaryMonitor = primary;
            VirtualDesktop = primary;
            Monitors = [new MonitorInfo(0, "PRIMARY", primary, IsPrimary: true)];
        }

        public ScreenRect PrimaryMonitor { get; }
        public ScreenRect VirtualDesktop { get; }
        public IReadOnlyList<MonitorInfo> Monitors { get; }
        public List<(double X, double Y)> Moves { get; } = [];
        public void RefreshMetrics() { }
        public void MoveToPixel(double pixelX, double pixelY) => Moves.Add((pixelX, pixelY));
    }
}
