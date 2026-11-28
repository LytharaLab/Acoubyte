namespace Acoubyte.Modem;

internal readonly record struct FrameFormat(byte Profile, FrameFormat.Signal SignalKind = FrameFormat.Signal.Legacy,
    bool AlternateCarrier = false, bool Differential = false, bool FixedTone = false)
{
    public const int LengthMask = 0x7ff;

    public enum Signal : byte
    {
        Legacy,
        AnswerTone,
        CallerLine,
        AnswerLine,
        CallerTraining,
        AnswerTraining,
        Data,
    }

    public bool IsLine => SignalKind is Signal.CallerLine or Signal.AnswerLine;

    public bool IsAnswerer => SignalKind is Signal.AnswerLine or Signal.AnswerTraining;

    public ModemProfile Mode => ModemProfile.All[Profile];

    public int PrefixLength => SignalKind == Signal.AnswerTone ? V34Signals.AnswerLength : IsLine ? V34Signals.LineLength : 0;

    public byte Marker => FixedTone ? (byte)(0xc0 | (byte)SignalKind)
        : SignalKind == Signal.Legacy ? (byte)(0xa0 | Profile) : (byte)(0xb0 | (byte)SignalKind);

    public ushort SizeField(int length) => SignalKind == Signal.Legacy && !FixedTone ? (ushort)length
        : (ushort)(length | (Profile << 11) | (AlternateCarrier ? 0x4000 : 0) | (Differential ? 0x8000 : 0));

    public bool IsValid => Profile < ModemProfile.All.Count && SignalKind switch
    {
        Signal.Legacy => Profile <= ModemProfile.LegacyCeiling && !AlternateCarrier && !Differential,
        Signal.AnswerTone => Profile == 0 && !AlternateCarrier && !Differential,
        Signal.CallerLine or Signal.AnswerLine => Profile == 0 && !AlternateCarrier,
        Signal.CallerTraining or Signal.AnswerTraining or Signal.Data => Profile > 0 && !Differential
            && (!AlternateCarrier || Mode.HasAlternateCarrier),
        _ => false,
    };

    public static bool TryRead(byte marker, ushort size, bool fixedTone, out FrameFormat format, out int length)
    {
        byte low = (byte)(marker & 0x0f);
        switch (marker & 0xf0)
        {
            case 0xa0 when !fixedTone:
                format = new FrameFormat(low);
                length = size;
                break;
            case 0xb0 when !fixedTone && low != 0:
            case 0xc0 when fixedTone:
                format = new FrameFormat((byte)((size >> 11) & 7), (Signal)low, (size & 0x4000) != 0, (size & 0x8000) != 0,
                    fixedTone);
                length = size & LengthMask;
                break;
            default:
                format = default;
                length = 0;
                return false;
        }

        return length is > 0 and <= ModemProfile.MaxFrameBytes && format.IsValid;
    }
}
