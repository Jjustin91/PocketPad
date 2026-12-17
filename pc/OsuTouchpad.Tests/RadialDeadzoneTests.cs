using OsuTouchpad.Receiver;
using Xunit;

namespace OsuTouchpad.Tests;

public sealed class RadialDeadzoneTests
{
    [Fact]
    public void Filter_HoldsCursorDeadStill_DuringFingertipRollInsideRadius()
    {
        var dz = new RadialDeadzoneFilter(new RadialDeadzoneOptions(
            Enabled: true,
            RadiusPx: 20.0,
            ReleaseSpeedPxPerSec: 1200.0));

        // Initial touch-down at (500, 500)
        dz.Filter(500.0, 500.0, 1000, out double x0, out double y0);
        Assert.Equal(500.0, x0, precision: 6);
        Assert.Equal(500.0, y0, precision: 6);

        // Slow fingertip roll wobbling ±12 px around (500, 500) (well inside 20 px radius)
        uint ts = 1000;
        for (int i = 1; i <= 40; i++)
        {
            ts += 4; // 250 Hz
            double angle = i * 0.12;
            double rawX = 500.0 + 12.0 * Math.Cos(angle);
            double rawY = 500.0 + 12.0 * Math.Sin(angle);

            dz.Filter(rawX, rawY, ts, out double ox, out double oy);
            Assert.Equal(500.0, ox, precision: 6);
            Assert.Equal(500.0, oy, precision: 6);
        }
    }

    [Fact]
    public void Filter_PullsSmoothlyWithoutSnap_WhenExitingDeadzoneSlowly()
    {
        // Fixed leash (releaseSpeed = 0) with radius 20 px
        var dz = new RadialDeadzoneFilter(new RadialDeadzoneOptions(
            Enabled: true,
            RadiusPx: 20.0,
            ReleaseSpeedPxPerSec: 0.0));

        dz.Filter(500.0, 500.0, 1000, out _, out _);

        // Move 1 px at a time rightwards: stays locked through 520, then glides 1 px per step (zero 20-px jump!)
        dz.Filter(520.0, 500.0, 1004, out double atEdgeX, out _);
        dz.Filter(521.0, 500.0, 1008, out double past1X, out _);
        dz.Filter(525.0, 500.0, 1012, out double past5X, out _);

        Assert.Equal(500.0, atEdgeX, precision: 6);
        Assert.Equal(501.0, past1X, precision: 6);
        Assert.Equal(505.0, past5X, precision: 6);
    }

    [Fact]
    public void Filter_ReleasesDeadzoneOnFastFlick_SoJumpLandsWithZeroUndershoot_ThenRelocks()
    {
        var dz = new RadialDeadzoneFilter(new RadialDeadzoneOptions(
            Enabled: true,
            RadiusPx: 25.0,
            ReleaseSpeedPxPerSec: 1000.0));

        // Start at (100, 500)
        dz.Filter(100.0, 500.0, 1000, out _, out _);

        // Fast jump flick across 800 px in 160 ms (5000 px/s >> 1000 px/s release speed)
        uint ts = 1000;
        double lastOutX = 100.0;
        for (int i = 1; i <= 40; i++)
        {
            ts += 4;
            double rawX = 100.0 + i * 20.0; // ends at 900.0
            dz.Filter(rawX, 500.0, ts, out lastOutX, out _);
        }

        // Effective radius should have collapsed to 0 -> cursor lands right at 900.0 (zero 25px undershoot!)
        Assert.Equal(0.0, dz.CurrentEffectiveRadiusPx, precision: 3);
        Assert.Equal(900.0, lastOutX, precision: 3);

        // Hold still at 900.0 for ~300 ms so deadzone re-engages right at (900, 500)
        for (int i = 0; i < 80; i++)
        {
            ts += 4;
            dz.Filter(900.0, 500.0, ts, out lastOutX, out _);
        }

        Assert.True(dz.CurrentEffectiveRadiusPx > 20.0, $"Expected deadzone to re-engage, got {dz.CurrentEffectiveRadiusPx:F2} px");

        // Now fingertip wobble of ±10 px around 900.0 stays locked dead-still at 900.0!
        dz.Filter(910.0, 505.0, ts + 4, out double lockedX, out double lockedY);
        Assert.Equal(900.0, lockedX, precision: 3);
        Assert.Equal(500.0, lockedY, precision: 3);
    }

    [Fact]
    public void Filter_ResetOnDown_JumpsDirectlyToNewPosition()
    {
        var dz = new RadialDeadzoneFilter(new RadialDeadzoneOptions(Enabled: true, RadiusPx: 30.0));

        dz.Filter(100.0, 100.0, 1000, out _, out _);
        dz.Reset();
        dz.Filter(115.0, 110.0, 1200, out double x, out double y);

        // Even though (115, 110) is within 30 px of old (100, 100), Reset() makes Down jump directly there.
        Assert.Equal(115.0, x, precision: 6);
        Assert.Equal(110.0, y, precision: 6);
    }

    [Fact]
    public void Config_CreateDeadzone_ScalesMmToExactScreenPixelsForActiveArea()
    {
        // 30 x 16.875 mm area on 1920 x 1080 monitor -> exact 64 px/mm.
        // 0.40 mm deadzone -> 25.6 px radius!
        var cfg = new ReceiverConfig
        {
            Area = new AreaConfig
            {
                UseMm = true,
                PhoneWidthMm = 160.0,
                PhoneHeightMm = 74.0,
                WidthMm = 30.0,
                HeightMm = 16.875,
                CenterXMm = 80.0,
                CenterYMm = 37.0,
            },
            Deadzone = new DeadzoneConfig
            {
                Enabled = true,
                RadiusMm = 0.40,
                ReleaseSpeedPxPerSec = 1200.0,
            },
        };

        MonitorInfo[] monitors = [new MonitorInfo(0, "PRIMARY", new ScreenRect(0, 0, 1920, 1080), true)];
        AreaMapper mapper = cfg.CreateMapper(monitors, monitors[0].Bounds, out _, out _);
        RadialDeadzoneFilter dz = cfg.CreateDeadzone(mapper);

        Assert.True(dz.Enabled);
        Assert.Equal(25.6, dz.Options.RadiusPx, precision: 2);
        Assert.Equal(1200.0, dz.Options.ReleaseSpeedPxPerSec, precision: 2);
    }
}
