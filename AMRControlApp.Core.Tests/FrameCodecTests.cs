using KionController.Core.Protocol;
using Xunit;

namespace KionController.Core.Tests;

public class FrameCodecTests
{
    [Fact]
    public void RoundTrip_PreservesFields()
    {
        var f = new AgvFrame(FrameType.Command, 123456, 1_700_000_000_123, -500, 750, (ushort)(CommandFlags.Enable | CommandFlags.EStop));
        var buf = new byte[FrameCodec.FrameSize];
        FrameCodec.Encode(f, buf);

        Assert.True(FrameCodec.TryDecode(buf, out var d));
        Assert.Equal(f, d);
    }

    [Fact]
    public void CorruptedFrame_IsRejected()
    {
        var buf = new byte[FrameCodec.FrameSize];
        FrameCodec.Encode(new AgvFrame(FrameType.Status, 1, 2, 3, 4, 5), buf);
        buf[10] ^= 0xFF;

        Assert.False(FrameCodec.TryDecode(buf, out _));
    }

    [Fact]
    public void Encode_IsBigEndian()
    {
        var buf = new byte[FrameCodec.FrameSize];
        FrameCodec.Encode(new AgvFrame(FrameType.Command, 0x01020304, 0, 0, 0, 0), buf);

        Assert.Equal(0x4B, buf[0]);
        Assert.Equal(0x43, buf[1]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, buf[4..8]);
    }

    [Fact]
    public void Crc16_KnownVector()
    {
        // CRC-16/MODBUS of "123456789" = 0x4B37
        Assert.Equal(0x4B37, FrameCodec.Crc16("123456789"u8));
    }
}
