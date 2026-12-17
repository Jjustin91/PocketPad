using OsuTouchpad.Receiver;
using Xunit;

namespace OsuTouchpad.Tests;

public sealed class CursorOutputTests
{
    [Fact]
    public void NativeInputStructSize_MatchesWin32Abi()
    {
        int expectedSize = IntPtr.Size == 8 ? 40 : 28;
        Assert.Equal(expectedSize, CursorOutput.NativeInputStructSize);
    }

    [Theory]
    [InlineData(0, 1920)]
    [InlineData(0, 2560)]
    [InlineData(0, 3840)]
    [InlineData(-1920, 3840)]
    [InlineData(-1080, 2160)]
    public void ToVirtualDesktopCoord_RoundTripsEveryIntegerPixelWithoutOffByOne(int virtualOrigin, int virtualSize)
    {
        // Verify Windows' virtual-desktop mapping: pixel = virtualOrigin + ((coord * virtualSize) >> 16)
        for (int pixel = virtualOrigin; pixel < virtualOrigin + virtualSize; pixel++)
        {
            int coord = CursorOutput.ToVirtualDesktopCoord(pixel, virtualOrigin, virtualSize);
            Assert.InRange(coord, 0, 65535);

            int reconstructedPixel = virtualOrigin + (int)(((long)coord * virtualSize) >> 16);
            Assert.Equal(pixel, reconstructedPixel);
        }
    }

    [Fact]
    public void ToVirtualDesktopCoord_ClampsOutOfRangeValues()
    {
        int low = CursorOutput.ToVirtualDesktopCoord(-5000, virtualOrigin: 0, virtualSize: 1920);
        int high = CursorOutput.ToVirtualDesktopCoord(99999, virtualOrigin: 0, virtualSize: 1920);

        Assert.Equal(0, (int)(((long)low * 1920) >> 16));
        Assert.Equal(1919, (int)(((long)high * 1920) >> 16));
    }

    [Fact]
    public void TouchCursorController_MapsDownAndMove_AndSendsNothingOnUp()
    {
        var fakeOutput = new FakeCursorOutput(new ScreenRect(0, 0, 1920, 1080));
        var controller = new TouchCursorController(fakeOutput);

        // Down at top-left (0, 0)
        controller.HandlePacket(new TouchPacket(TouchEventType.Down, 0, 0, 0, 32768, 100));
        // Move to bottom-right (65535, 65535)
        controller.HandlePacket(new TouchPacket(TouchEventType.Move, 0, 65535, 65535, 32768, 108));
        // Up at different coordinates: must hold last position and send nothing
        controller.HandlePacket(new TouchPacket(TouchEventType.Up, 0, 1000, 1000, 0, 116));

        Assert.Equal(1, fakeOutput.RefreshCount);
        Assert.Equal(2, fakeOutput.Moves.Count);
        Assert.Equal(0.0, fakeOutput.Moves[0].X, precision: 3);
        Assert.Equal(0.0, fakeOutput.Moves[0].Y, precision: 3);
        Assert.Equal(1919.0, fakeOutput.Moves[1].X, precision: 3);
        Assert.Equal(1079.0, fakeOutput.Moves[1].Y, precision: 3);
        Assert.Equal(-1, controller.ActivePointerId);
    }

    [Fact]
    public void TouchCursorController_TracksOnlyFirstActivePointer()
    {
        var fakeOutput = new FakeCursorOutput(new ScreenRect(0, 0, 1001, 1001));
        var controller = new TouchCursorController(fakeOutput);

        // Pointer 0 down at center (0.5, 0.5) -> (500, 500)
        controller.HandlePacket(new TouchPacket(TouchEventType.Down, 0, 32768, 32768, 100, 10));
        // Secondary pointer 1 down/move/up should be completely ignored
        controller.HandlePacket(new TouchPacket(TouchEventType.Down, 1, 0, 0, 100, 12));
        controller.HandlePacket(new TouchPacket(TouchEventType.Move, 1, 65535, 65535, 100, 14));
        controller.HandlePacket(new TouchPacket(TouchEventType.Up, 1, 65535, 65535, 0, 16));
        // Pointer 0 still active -> move to (0, 1.0) -> (0, 1000)
        controller.HandlePacket(new TouchPacket(TouchEventType.Move, 0, 0, 65535, 100, 18));
        // Pointer 0 lifts
        controller.HandlePacket(new TouchPacket(TouchEventType.Up, 0, 0, 65535, 0, 20));
        // Stray move with no active pointer is ignored
        controller.HandlePacket(new TouchPacket(TouchEventType.Move, 0, 65535, 0, 100, 22));
        // Now pointer 2 touches down -> becomes new active pointer at (1.0, 0.0) -> (1000, 0)
        controller.HandlePacket(new TouchPacket(TouchEventType.Down, 2, 65535, 0, 100, 24));

        Assert.Equal(3, fakeOutput.Moves.Count);
        Assert.InRange(fakeOutput.Moves[0].X, 499.9, 500.1);
        Assert.InRange(fakeOutput.Moves[0].Y, 499.9, 500.1);
        Assert.Equal(0.0, fakeOutput.Moves[1].X, precision: 3);
        Assert.Equal(1000.0, fakeOutput.Moves[1].Y, precision: 3);
        Assert.Equal(1000.0, fakeOutput.Moves[2].X, precision: 3);
        Assert.Equal(0.0, fakeOutput.Moves[2].Y, precision: 3);
        Assert.Equal(2, controller.ActivePointerId);

        controller.Reset();
        Assert.Equal(-1, controller.ActivePointerId);
    }

    private sealed class FakeCursorOutput : ICursorOutput
    {
        public FakeCursorOutput(ScreenRect primaryMonitor)
        {
            PrimaryMonitor = primaryMonitor;
            VirtualDesktop = primaryMonitor;
            Monitors = [new MonitorInfo(0, "PRIMARY", primaryMonitor, IsPrimary: true)];
        }

        public ScreenRect PrimaryMonitor { get; }
        public ScreenRect VirtualDesktop { get; }
        public IReadOnlyList<MonitorInfo> Monitors { get; }
        public int RefreshCount { get; private set; }
        public List<(double X, double Y)> Moves { get; } = [];

        public void RefreshMetrics() => RefreshCount++;

        public void MoveToPixel(double pixelX, double pixelY) => Moves.Add((pixelX, pixelY));
    }
}
