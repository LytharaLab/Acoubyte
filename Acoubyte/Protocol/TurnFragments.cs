using System.Buffers.Binary;
using Acoubyte.Modem;

namespace Acoubyte.Protocol;

internal sealed class TurnFragments
{
    public const int Frames = 3;
    private const int PartHeader = 4;
    public const int SingleBody = ModemProfile.MaxFrameBytes - SessionCipher.PacketOverhead;
    public const int PartBody = SingleBody - PartHeader;

    private byte[]? buffer;
    private int written;

    public static byte[] Pack(byte[] body, int offset)
    {
        int count = Math.Min(PartBody, body.Length - offset);
        var part = new byte[PartHeader + count];
        BinaryPrimitives.WriteUInt16LittleEndian(part, (ushort)body.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(part.AsSpan(2), (ushort)offset);
        body.AsSpan(offset, count).CopyTo(part.AsSpan(PartHeader));
        return part;
    }

    public byte[]? Accept(ReadOnlySpan<byte> part)
    {
        if (part.Length <= PartHeader)
            return null;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(part);
        int offset = BinaryPrimitives.ReadUInt16LittleEndian(part[2..]);
        ReadOnlySpan<byte> data = part[PartHeader..];
        if (length <= SingleBody || length > Frames * PartBody || offset >= length || offset % PartBody != 0
            || data.Length != Math.Min(PartBody, length - offset))
            return null;

        if (offset == 0)
        {
            buffer = new byte[length];
            written = 0;
        }

        if (buffer?.Length != length || offset != written)
            return null;
        data.CopyTo(buffer.AsSpan(written));
        written += data.Length;
        if (written != length)
            return null;
        byte[] complete = buffer;
        Clear();
        return complete;
    }

    public void Clear()
    {
        buffer = null;
        written = 0;
    }
}
