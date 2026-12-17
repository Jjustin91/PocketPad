using OsuTouchpad.Receiver;
using Xunit;

namespace OsuTouchpad.Tests;

public sealed class AdbManagerTests
{
    [Fact]
    public void ParseDevicesOutput_ParsesAuthorizedUnauthorizedOfflineAndIgnoresDaemonNoise()
    {
        const string sample = """
        * daemon not running; starting now at tcp:5037
        * daemon started successfully
        List of devices attached
        R5CT12345AB	device
        9876543210	unauthorized
        emulator-5554	offline

        """;

        IReadOnlyList<AdbDeviceInfo> devices = AdbManager.ParseDevicesOutput(sample);

        Assert.Equal(3, devices.Count);
        Assert.Equal(new AdbDeviceInfo("R5CT12345AB", "device"), devices[0]);
        Assert.Equal(new AdbDeviceInfo("9876543210", "unauthorized"), devices[1]);
        Assert.Equal(new AdbDeviceInfo("emulator-5554", "offline"), devices[2]);
    }

    [Fact]
    public void ParseDevicesOutput_ReturnsEmpty_WhenNoDevicesAttached()
    {
        const string sample = """
        List of devices attached

        """;

        Assert.Empty(AdbManager.ParseDevicesOutput(sample));
        Assert.Empty(AdbManager.ParseDevicesOutput(string.Empty));
    }
}
