using KionController.Core.Protocol;

namespace KionController.Core.Tests;

public class TelemetryTests
{
    [Fact]
    public void Telemetry_RoundTrip_ThroughCodec()
    {
        var t = new AgvTelemetry(72.5, AgvErrors.LowBattery | AgvErrors.AgvFault);
        var buf = new byte[FrameCodec.FrameSize];
        FrameCodec.Encode(t.ToFrame(1), buf);

        Assert.True(FrameCodec.TryDecode(buf, out var f));
        Assert.Equal(FrameType.Telemetry, f.Type);
        var back = AgvTelemetry.FromFrame(f);
        Assert.Equal(72.5, back.BatteryPercent, 1);
        Assert.Equal(t.Errors, back.Errors);
        Assert.Equal(2, back.ActiveErrorTexts().Count());
    }

    [Theory]
    [InlineData("1234", true)]
    [InlineData("123", false)]
    [InlineData("12a4", false)]
    [InlineData("", false)]
    public void Pin_Parsing(string pin, bool ok) => Assert.Equal(ok, AuthFrames.TryParsePin(pin, out _));

    [Fact]
    public void Auth_PinTravelsInTimestamp()
    {
        var buf = new byte[FrameCodec.FrameSize];
        FrameCodec.Encode(AuthFrames.CreateAuth(4711), buf);
        Assert.True(FrameCodec.TryDecode(buf, out var f));
        Assert.Equal(FrameType.Auth, f.Type);
        Assert.Equal(4711, f.TimestampMs);
    }
}
