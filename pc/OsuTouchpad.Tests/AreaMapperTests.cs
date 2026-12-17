using OsuTouchpad.Receiver;
using Xunit;

namespace OsuTouchpad.Tests;

public sealed class AreaMapperTests
{
    private static readonly ScreenRect FullHd = new(0, 0, 1920, 1080);

    [Fact]
    public void Map_FullSourceRect_MapsCornersAndCenterToTargetMonitor()
    {
        var mapper = new AreaMapper(new AreaMappingOptions(), FullHd);

        mapper.Map(0.0, 0.0, out double x0, out double y0);
        mapper.Map(0.5, 0.5, out double xc, out double yc);
        mapper.Map(1.0, 1.0, out double x1, out double y1);

        Assert.Equal(0.0, x0, precision: 4);
        Assert.Equal(0.0, y0, precision: 4);
        Assert.Equal(959.5, xc, precision: 4);
        Assert.Equal(539.5, yc, precision: 4);
        Assert.Equal(1919.0, x1, precision: 4);
        Assert.Equal(1079.0, y1, precision: 4);
    }

    [Fact]
    public void Map_SubArea_MapsInteriorAndClampsOutsideTouchesToEdges()
    {
        var options = new AreaMappingOptions(SrcX: 0.2, SrcY: 0.25, SrcW: 0.5, SrcH: 0.5);
        var mapper = new AreaMapper(options, new ScreenRect(0, 0, 1001, 1001));

        // Inside sub-area boundaries & center
        mapper.Map(0.2, 0.25, out double tlX, out double tlY);
        mapper.Map(0.45, 0.50, out double midX, out double midY);
        mapper.Map(0.7, 0.75, out double brX, out double brY);

        Assert.Equal(0.0, tlX, precision: 4);
        Assert.Equal(0.0, tlY, precision: 4);
        Assert.Equal(500.0, midX, precision: 4);
        Assert.Equal(500.0, midY, precision: 4);
        Assert.Equal(1000.0, brX, precision: 4);
        Assert.Equal(1000.0, brY, precision: 4);

        // Touches outside the sub-area must clamp to the edges
        mapper.Map(0.0, 0.1, out double outLowX, out double outLowY);
        mapper.Map(0.95, 0.99, out double outHighX, out double outHighY);

        Assert.Equal(0.0, outLowX, precision: 4);
        Assert.Equal(0.0, outLowY, precision: 4);
        Assert.Equal(1000.0, outHighX, precision: 4);
        Assert.Equal(1000.0, outHighY, precision: 4);
    }

    [Theory]
    // Top-left phone touch (0, 0) under 0 / 90 / 180 / 270 deg clockwise rotation
    [InlineData(0, 0.0, 0.0, 0.0, 0.0)]
    [InlineData(90, 0.0, 0.0, 1000.0, 0.0)]
    [InlineData(180, 0.0, 0.0, 1000.0, 1000.0)]
    [InlineData(270, 0.0, 0.0, 0.0, 1000.0)]
    // Top-right phone touch (1, 0) under 0 / 90 / 180 / 270 deg clockwise rotation
    [InlineData(0, 1.0, 0.0, 1000.0, 0.0)]
    [InlineData(90, 1.0, 0.0, 1000.0, 1000.0)]
    [InlineData(180, 1.0, 0.0, 0.0, 1000.0)]
    [InlineData(270, 1.0, 0.0, 0.0, 0.0)]
    // Bottom-right phone touch (1, 1) under 0 / 90 / 180 / 270 deg clockwise rotation
    [InlineData(0, 1.0, 1.0, 1000.0, 1000.0)]
    [InlineData(90, 1.0, 1.0, 0.0, 1000.0)]
    [InlineData(180, 1.0, 1.0, 0.0, 0.0)]
    [InlineData(270, 1.0, 1.0, 1000.0, 0.0)]
    public void Map_Rotations_MapCornersClockwiseCorrectly(
        int rotationDegrees,
        double rawX,
        double rawY,
        double expectedX,
        double expectedY)
    {
        var mapper = new AreaMapper(
            new AreaMappingOptions(RotationDegrees: rotationDegrees),
            new ScreenRect(0, 0, 1001, 1001));

        mapper.Map(rawX, rawY, out double actualX, out double actualY);

        Assert.Equal(expectedX, actualX, precision: 4);
        Assert.Equal(expectedY, actualY, precision: 4);
    }

    [Fact]
    public void Map_InvertAxes_FlipsOutputIndependently()
    {
        var target = new ScreenRect(0, 0, 1001, 1001);

        var invertX = new AreaMapper(new AreaMappingOptions(InvertX: true), target);
        invertX.Map(0.2, 0.3, out double x1, out double y1);
        Assert.Equal(800.0, x1, precision: 4);
        Assert.Equal(300.0, y1, precision: 4);

        var invertY = new AreaMapper(new AreaMappingOptions(InvertY: true), target);
        invertY.Map(0.2, 0.3, out double x2, out double y2);
        Assert.Equal(200.0, x2, precision: 4);
        Assert.Equal(700.0, y2, precision: 4);

        var invertBoth = new AreaMapper(new AreaMappingOptions(InvertX: true, InvertY: true), target);
        invertBoth.Map(0.2, 0.3, out double x3, out double y3);
        Assert.Equal(800.0, x3, precision: 4);
        Assert.Equal(700.0, y3, precision: 4);
    }

    [Fact]
    public void LockAspectRatio_ShrinksExcessWidthCentered_For20By9PhoneOn16By9Monitor()
    {
        // 20:9 phone (2.222...) mapped to 16:9 monitor (1.777...):
        // effective width should shrink to (16/9) / (20/9) = 0.80, centered at [0.10 .. 0.90].
        var mapper = new AreaMapper(
            new AreaMappingOptions(LockAspectRatio: true, PhoneAspectRatio: 20.0 / 9.0),
            FullHd);

        Assert.Equal(0.10, mapper.EffectiveSrcX, precision: 4);
        Assert.Equal(0.00, mapper.EffectiveSrcY, precision: 4);
        Assert.Equal(0.80, mapper.EffectiveSrcW, precision: 4);
        Assert.Equal(1.00, mapper.EffectiveSrcH, precision: 4);

        // Edge at x=0.10 maps to pixel 0; x=0.90 maps to pixel 1919; x=0.05 clamps to pixel 0.
        mapper.Map(0.10, 0.0, out double leftX, out _);
        mapper.Map(0.90, 0.0, out double rightX, out _);
        mapper.Map(0.05, 0.0, out double clampedLeftX, out _);

        Assert.Equal(0.0, leftX, precision: 4);
        Assert.Equal(1919.0, rightX, precision: 4);
        Assert.Equal(0.0, clampedLeftX, precision: 4);
    }

    [Fact]
    public void LockAspectRatio_ShrinksExcessHeightCentered_WhenSubAreaIsTooTall()
    {
        // On a 16:9 phone mapped to a 16:9 monitor, srcW=0.4 srcH=0.8 is twice as tall as target aspect.
        // Effective height shrinks to 0.4 centered inside [0.1 .. 0.9] -> [0.3 .. 0.7].
        var mapper = new AreaMapper(
            new AreaMappingOptions(
                SrcX: 0.2,
                SrcY: 0.1,
                SrcW: 0.4,
                SrcH: 0.8,
                LockAspectRatio: true,
                PhoneAspectRatio: 16.0 / 9.0),
            FullHd);

        Assert.Equal(0.2, mapper.EffectiveSrcX, precision: 4);
        Assert.Equal(0.3, mapper.EffectiveSrcY, precision: 4);
        Assert.Equal(0.4, mapper.EffectiveSrcW, precision: 4);
        Assert.Equal(0.4, mapper.EffectiveSrcH, precision: 4);
    }

    [Fact]
    public void LockAspectRatio_With90DegreeRotation_ProducesExactTargetPhysicalAspect()
    {
        double phoneAspect = 16.0 / 9.0;
        double targetAspect = 16.0 / 9.0;

        var mapper = new AreaMapper(
            new AreaMappingOptions(
                LockAspectRatio: true,
                PhoneAspectRatio: phoneAspect,
                RotationDegrees: 90),
            FullHd);

        // Post-90-deg width corresponds to phone Y (EffectiveSrcH * 1),
        // post-90-deg height corresponds to phone X (EffectiveSrcW * phoneAspect).
        double rotatedPhysicalAspect = mapper.EffectiveSrcH / (mapper.EffectiveSrcW * phoneAspect);
        Assert.Equal(targetAspect, rotatedPhysicalAspect, precision: 4);
    }

    [Fact]
    public void ComputeOsuPlayfieldRect_ReturnsCentered4By3PlayfieldOn1080p()
    {
        ScreenRect playfield = AreaMapper.ComputeOsuPlayfieldRect(FullHd);

        // 512x384 scaled by min(1920/640, 1080/480) = 2.25 -> 1152x864 centered at (384, 108)
        Assert.Equal(new ScreenRect(384, 108, 1152, 864), playfield);
    }

    [Fact]
    public void Config_MultiMonitorSelectionAndOsuPlayfieldAndCustomTargetRect()
    {
        MonitorInfo[] monitors =
        [
            new MonitorInfo(0, @"\\.\DISPLAY1", new ScreenRect(0, 0, 1920, 1080), IsPrimary: true),
            new MonitorInfo(1, @"\\.\DISPLAY2", new ScreenRect(-1920, 0, 1920, 1080), IsPrimary: false),
        ];

        // Select secondary left monitor (index 1)
        var secondaryConfig = new ReceiverConfig { Monitor = 1 };
        AreaMapper secondaryMapper = secondaryConfig.CreateMapper(monitors, monitors[0].Bounds, out MonitorInfo mon1, out bool fallback1);
        Assert.False(fallback1);
        Assert.Equal(1, mon1.Index);
        secondaryMapper.Map(0.0, 0.0, out double sx0, out double sy0);
        secondaryMapper.Map(1.0, 1.0, out double sx1, out double sy1);
        Assert.Equal(-1920.0, sx0, precision: 4);
        Assert.Equal(0.0, sy0, precision: 4);
        Assert.Equal(-1.0, sx1, precision: 4);
        Assert.Equal(1079.0, sy1, precision: 4);

        // Out-of-range monitor index falls back to primary monitor 0
        var invalidMonitorConfig = new ReceiverConfig { Monitor = 9 };
        AreaMapper fallbackMapper = invalidMonitorConfig.CreateMapper(monitors, monitors[0].Bounds, out MonitorInfo mon0, out bool fallback2);
        Assert.True(fallback2);
        Assert.Equal(0, mon0.Index);
        Assert.Equal(monitors[0].Bounds, fallbackMapper.TargetRect);

        // osu! playfield preset on secondary left monitor
        var playfieldConfig = new ReceiverConfig { Monitor = 1, UseOsuPlayfield = true };
        AreaMapper playfieldMapper = playfieldConfig.CreateMapper(monitors, monitors[0].Bounds, out _, out _);
        Assert.Equal(new ScreenRect(-1920 + 384, 108, 1152, 864), playfieldMapper.TargetRect);

        // Explicit custom targetRect overrides monitor/osuPlayfield
        var customConfig = new ReceiverConfig
        {
            Monitor = 0,
            UseOsuPlayfield = true,
            TargetRect = new TargetRectConfig { X = 100, Y = 200, Width = 800, Height = 600 },
        };
        AreaMapper customMapper = customConfig.CreateMapper(monitors, monitors[0].Bounds, out _, out _);
        Assert.Equal(new ScreenRect(100, 200, 800, 600), customMapper.TargetRect);
    }

    [Theory]
    [InlineData("""{"port": 0}""")]
    [InlineData("""{"area": {"rotationDegrees": 45}}""")]
    [InlineData("""{"area": {"srcX": 0.6, "srcW": 0.6}}""")]
    [InlineData("""{"area": {"srcW": 0.0}}""")]
    [InlineData("""{"targetRect": {"x": 0, "y": 0, "width": 0, "height": 100}}""")]
    public void ConfigLoader_RejectsInvalidConfigs(string invalidJson)
    {
        Assert.Throws<InvalidDataException>(() => ConfigLoader.ParseJson(invalidJson));
    }

    [Fact]
    public void ConfigWatcher_HotReloadsValidUpdates_AndReportsErrorsOnInvalidJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"osu-touchpad-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string configPath = Path.Combine(tempDir, "config.json");

        try
        {
            ConfigLoader.Save(configPath, new ReceiverConfig());

            ReceiverConfig? reloaded = null;
            string? reloadError = null;
            using var reloadedSignal = new ManualResetEventSlim(false);
            using var errorSignal = new ManualResetEventSlim(false);

            using var watcher = new ConfigWatcher(
                configPath,
                onReloaded: cfg =>
                {
                    reloaded = cfg;
                    reloadedSignal.Set();
                },
                onError: err =>
                {
                    reloadError = err;
                    errorSignal.Set();
                },
                debounceMs: 50);

            // Write a valid sub-area update
            var updated = new ReceiverConfig
            {
                Monitor = 1,
                Area = new AreaConfig { SrcX = 0.25, SrcY = 0.25, SrcW = 0.5, SrcH = 0.5, RotationDegrees = 180 },
            };
            ConfigLoader.Save(configPath, updated);

            Assert.True(reloadedSignal.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting for config hot reload.");
            Assert.NotNull(reloaded);
            Assert.Equal(1, reloaded!.Monitor);
            Assert.Equal(0.25, reloaded.Area.SrcX, precision: 4);
            Assert.Equal(0.5, reloaded.Area.SrcW, precision: 4);
            Assert.Equal(180, reloaded.Area.RotationDegrees);

            // Write broken JSON and confirm onError fires without throwing
            File.WriteAllText(configPath, "{ invalid json");
            Assert.True(errorSignal.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting for invalid config error callback.");
            Assert.False(string.IsNullOrWhiteSpace(reloadError));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TouchCursorController_HotSwapsAreaMapperMidSession()
    {
        var fakeOutput = new FakeOutput(new ScreenRect(0, 0, 1001, 1001));
        var initialMapper = new AreaMapper(new AreaMappingOptions(), fakeOutput.PrimaryMonitor);
        var controller = new TouchCursorController(fakeOutput, initialMapper);

        // Center touch (0.5, 0.5) on full area -> (500, 500)
        controller.HandlePacket(new TouchPacket(TouchEventType.Down, 0, 32768, 32768, 100, 10));

        // Hot-swap to right-half sub-area [0.5 .. 1.0]: center touch (0.5, 0.5) now maps to left edge x=0!
        var subMapper = new AreaMapper(
            new AreaMappingOptions(SrcX: 0.5, SrcY: 0.0, SrcW: 0.5, SrcH: 1.0),
            fakeOutput.PrimaryMonitor);
        controller.UpdateMapper(subMapper);

        controller.HandlePacket(new TouchPacket(TouchEventType.Move, 0, 32768, 32768, 100, 18));

        Assert.Equal(2, fakeOutput.Moves.Count);
        Assert.InRange(fakeOutput.Moves[0].X, 499.9, 500.1);
        Assert.InRange(fakeOutput.Moves[1].X, 0.0, 0.1);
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
