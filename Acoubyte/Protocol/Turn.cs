using System.Buffers.Binary;

namespace Acoubyte.Protocol;

internal sealed record Turn(ulong Number, ulong Acknowledgment, Turn.Flags State, byte ReplyProfile, byte[] Chunk)
{
    public const int Header = 18;
    private const ulong BurstOffer = 0x41434F5542595401;
    private const ulong DuplexOffer = 0x41434F5542595402;

    // Older peers accept both flags but never emit them together. Use the pair only on turn one.
    public const Flags CancellationCapability = Flags.Queued | Flags.Drained;

    // Finish has no closing meaning on the initial turn without Closing.
    public const Flags FileCapability = CancellationCapability | Flags.Finish;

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

    public bool AdvertisesCancellation => Number == 1 && State.HasFlag(CancellationCapability);

    public bool AdvertisesFiles => Number == 1 && State.HasFlag(FileCapability);

    // In the empty first round there is no message sequence to acknowledge.
    public bool AdvertisesBurst => Number == 1 && Chunk.Length == 0 && Acknowledgment is BurstOffer or DuplexOffer;

    public bool AdvertisesDuplex => AdvertisesBurst && Acknowledgment == DuplexOffer;

    public static ulong FirstAcknowledgment(bool burst, bool duplex) => burst ? duplex ? DuplexOffer : BurstOffer : 0;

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
