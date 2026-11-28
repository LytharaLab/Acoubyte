using System.Buffers.Binary;

namespace Acoubyte.Protocol;

internal sealed record Turn(ulong Number, ulong Acknowledgment, Turn.Flags State, byte ReplyProfile, byte[] Chunk)
{
    private const int Header = 18;

    [Flags]
    public enum Flags : byte
    {
        None = 0,
        Closing = 1,
        Drained = 2,
        Finish = 4,
        Release = 8,
        Queued = 16,
    }

    public byte[] Encode()
    {
        var result = new byte[Header + Chunk.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(result, Number);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(8), Acknowledgment);
        result[16] = (byte)State;
        result[17] = ReplyProfile;
        Chunk.CopyTo(result, Header);
        return result;
    }

    public static Turn? Read(ReadOnlySpan<byte> body)
    {
        if (body.Length < Header || body[16] >= 32 || body[17] >= Modem.ModemProfile.All.Count)
            return null;
        return new Turn(BinaryPrimitives.ReadUInt64LittleEndian(body), BinaryPrimitives.ReadUInt64LittleEndian(body[8..]),
            (Flags)body[16], body[17], body[Header..].ToArray());
    }
}
