using System.Buffers.Binary;
using System.Text;

namespace KionController.Core.Protocol;

/// <summary>
/// Identity frame (PLC to app, type 6): AGV plate / registration as up to 18 ASCII characters,
/// packed big-endian into Seq (4), TimestampMs (8), A (2), B (2) and Flags (2). Unused bytes are 0.
/// </summary>
public readonly record struct AgvIdentity(string Plate)
{
    public const int MaxLength = 18;

    public AgvFrame ToFrame()
    {
        Span<byte> b = stackalloc byte[MaxLength];
        var text = Plate.Length > MaxLength ? Plate[..MaxLength] : Plate;
        Encoding.ASCII.GetBytes(text, b);
        return new AgvFrame(FrameType.Identity,
            BinaryPrimitives.ReadUInt32BigEndian(b[0..]),
            BinaryPrimitives.ReadInt64BigEndian(b[4..]),
            BinaryPrimitives.ReadInt16BigEndian(b[12..]),
            BinaryPrimitives.ReadInt16BigEndian(b[14..]),
            BinaryPrimitives.ReadUInt16BigEndian(b[16..]));
    }

    public static AgvIdentity FromFrame(in AgvFrame f)
    {
        Span<byte> b = stackalloc byte[MaxLength];
        BinaryPrimitives.WriteUInt32BigEndian(b[0..], f.Seq);
        BinaryPrimitives.WriteInt64BigEndian(b[4..], f.TimestampMs);
        BinaryPrimitives.WriteInt16BigEndian(b[12..], f.A);
        BinaryPrimitives.WriteInt16BigEndian(b[14..], f.B);
        BinaryPrimitives.WriteUInt16BigEndian(b[16..], f.Flags);
        var len = b.IndexOf((byte)0);
        if (len < 0) len = MaxLength;
        return new AgvIdentity(Encoding.ASCII.GetString(b[..len]).Trim());
    }
}
