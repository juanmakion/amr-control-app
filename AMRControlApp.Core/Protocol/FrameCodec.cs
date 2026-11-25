using System.Buffers.Binary;

namespace KionController.Core.Protocol;

public static class FrameCodec
{
    public const int FrameSize = 24;
    public const ushort Magic = 0x4B43;
    public const byte Version = 1;

    public static void Encode(in AgvFrame f, Span<byte> buf)
    {
        if (buf.Length < FrameSize) throw new ArgumentException("Buffer too small", nameof(buf));
        BinaryPrimitives.WriteUInt16BigEndian(buf[0..], Magic);
        buf[2] = Version;
        buf[3] = (byte)f.Type;
        BinaryPrimitives.WriteUInt32BigEndian(buf[4..], f.Seq);
        BinaryPrimitives.WriteInt64BigEndian(buf[8..], f.TimestampMs);
        BinaryPrimitives.WriteInt16BigEndian(buf[16..], f.A);
        BinaryPrimitives.WriteInt16BigEndian(buf[18..], f.B);
        BinaryPrimitives.WriteUInt16BigEndian(buf[20..], f.Flags);
        BinaryPrimitives.WriteUInt16BigEndian(buf[22..], Crc16(buf[..22]));
    }

    public static bool TryDecode(ReadOnlySpan<byte> buf, out AgvFrame frame)
    {
        frame = default;
        if (buf.Length < FrameSize) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(buf[0..]) != Magic) return false;
        if (buf[2] != Version) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(buf[22..]) != Crc16(buf[..22])) return false;

        frame = new AgvFrame(
            (FrameType)buf[3],
            BinaryPrimitives.ReadUInt32BigEndian(buf[4..]),
            BinaryPrimitives.ReadInt64BigEndian(buf[8..]),
            BinaryPrimitives.ReadInt16BigEndian(buf[16..]),
            BinaryPrimitives.ReadInt16BigEndian(buf[18..]),
            BinaryPrimitives.ReadUInt16BigEndian(buf[20..]));
        return true;
    }

    /// <summary>CRC-16/MODBUS.</summary>
    public static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
        }
        return crc;
    }
}
