using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Acoubyte.Protocol;

internal static class Wire
{
    public const int PairHeader = 17;
    public const byte Direction = 0x80;
    public const ulong V34Discovery = 0xAC0B000034560001UL;

    public enum Kind : byte
    {
        Call = 1,
        Offer,
        Select,
        Key,
        Cancel,
        Reject,
        Confirm = 16,
        Confirmed,
        Probe,
        Measure,
        Report,
        Configure,
        Ready,
        Poll,
        Reply,
        PollPart,
        ReplyPart,
        Duplex,
        DuplexPart,
        RescueNotice,
    }

    public static byte[] Plain(Kind kind, ulong caller, ulong answerer, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[PairHeader + payload.Length];
        packet[0] = (byte)kind;
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(1), caller);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(9), answerer);
        payload.CopyTo(packet.AsSpan(PairHeader));
        return packet;
    }

    public static ulong FreshId()
    {
        Span<byte> raw = stackalloc byte[8];
        ulong id;
        do
        {
            RandomNumberGenerator.Fill(raw);
            id = BinaryPrimitives.ReadUInt64LittleEndian(raw);
        }
        while (id is 0 or V34Discovery);
        return id;
    }

    public static byte[] ProbeData(byte profile)
    {
        var result = new byte[profile switch { 1 => 90, 2 => 178, 3 => 370, 4 => 620, 5 => 800, _ => 1120 }];
        result[0] = profile;
        uint value = 0x42e70ab3;
        for (int i = 1; i < result.Length; i++)
        {
            value ^= value << 13;
            value ^= value >> 17;
            value ^= value << 5;
            result[i] = (byte)value;
        }

        return result;
    }
}
