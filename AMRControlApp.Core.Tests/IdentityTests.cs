using KionController.Core.Protocol;

namespace KionController.Core.Tests;

public class IdentityTests
{
    [Theory]
    [InlineData("AGV-0042")]
    [InlineData("1234ABC")]
    [InlineData("ABCDEFGHIJKLMNOPQR")]
    public void Plate_RoundTrip_ThroughCodec(string plate)
    {
        var buf = new byte[FrameCodec.FrameSize];
        FrameCodec.Encode(new AgvIdentity(plate).ToFrame(), buf);

        Assert.True(FrameCodec.TryDecode(buf, out var f));
        Assert.Equal(FrameType.Identity, f.Type);
        Assert.Equal(plate, AgvIdentity.FromFrame(f).Plate);
    }
}
