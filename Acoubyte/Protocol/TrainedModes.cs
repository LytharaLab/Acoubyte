using System.Numerics;
using Acoubyte.Modem;

namespace Acoubyte.Protocol;

internal readonly record struct TrainedModes(byte Mask, byte AlternateCarriers)
{
    public static TrainedModes Fsk => new(1, 0);

    public byte Highest => (byte)BitOperations.Log2(Mask);

    public bool Has(byte profile) => profile < ModemProfile.All.Count && (Mask & (1 << profile)) != 0;

    public bool Alternate(byte profile) => (AlternateCarriers & (1 << profile)) != 0;

    public byte[] Encode(bool enhanced) => enhanced ? [Mask, AlternateCarriers] : [Highest];

    public byte AtMost(byte profile) => (byte)BitOperations.Log2((uint)(Mask & Legacy(profile).Mask));

    public byte Next(byte profile)
    {
        uint higher = (uint)(Mask & ~Legacy(profile).Mask);
        return higher == 0 ? profile : (byte)BitOperations.TrailingZeroCount(higher);
    }

    public static TrainedModes Legacy(byte highest) => new((byte)((1 << (highest + 1)) - 1), 0);

    public static TrainedModes? Read(ReadOnlySpan<byte> body, bool enhanced, byte ceiling, byte linePlan)
    {
        if (!enhanced)
            return body.Length == 1 && body[0] <= ceiling ? Legacy(body[0]) : null;

        byte maximum = V34Signals.Ceiling(ceiling, linePlan);
        if (body.Length != 2 || (body[0] & 1) == 0 || (body[0] & ~Legacy(maximum).Mask) != 0 || (body[1] & ~body[0]) != 0)
            return null;

        for (byte profile = 0; profile <= maximum; profile++)
        {
            if ((body[1] & (1 << profile)) != 0 && !V34Signals.Alternate(ModemProfile.All[profile], linePlan))
                return null;
        }

        return new TrainedModes(body[0], body[1]);
    }
}
