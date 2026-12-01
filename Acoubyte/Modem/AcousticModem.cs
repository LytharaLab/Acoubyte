using System.Buffers.Binary;
using System.Numerics;

namespace Acoubyte.Modem;

public static class AcousticModem
{
    internal const int HeaderLength = 5;
    internal const int FskSymbol = FrequencyShift.SamplesPerSymbol;
    internal const int FskHeader = ((HeaderLength * 16 + 12 + 2) / 3) * FskSymbol;
    internal const int ToneHeader = ((HeaderLength * 16 + 12 + 1) / 2) * ToneFraming.SamplesPerSymbol;
    internal const int QamGap = 180;
    internal const int Tail = 420;
    internal static ReadOnlySpan<byte> Sync => [0, 5, 2, 7, 1, 6, 3, 4, 7, 2, 0, 6, 5, 1, 4, 3, 2, 7, 3, 0, 5, 2, 6, 4];
    private static ReadOnlySpan<byte> Warmup => [3, 4, 5, 3, 4, 4, 3, 5, 4, 3, 5, 3, 4, 5, 4, 3];
    private const int Lead = 240;

    internal static int BeforeSync(bool tone) => Lead + (tone ? ToneFraming.WarmupLength : Warmup.Length * FskSymbol);

    private static int ToneWarmup(FrameFormat format) => format.SignalKind == FrameFormat.Signal.Data
        ? ToneFraming.ShortWarmupLength : ToneFraming.WarmupLength;

    internal static int SyncLength(bool tone) => tone ? ToneFraming.SyncLength : Sync.Length * FskSymbol;

    internal static int HeaderSamples(bool tone) => tone ? ToneHeader : FskHeader;

    public static float[] Encode(ReadOnlySpan<byte> packet, byte profileId) => Encode(packet, DefaultFormat(profileId));

    internal static float[] Encode(ReadOnlySpan<byte> packet, FrameFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(packet.Length, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(packet.Length, ModemProfile.MaxFrameBytes);
        if (!format.IsValid)
            throw new ArgumentOutOfRangeException(nameof(format));
        ModemProfile profile = format.Mode;
        var audio = new float[WaveLength(packet.Length, format)];
        V34Signals.Wave(format.SignalKind).CopyTo(audio);
        int offset = format.PrefixLength + Lead;
        if (format.IsRescue)
        {
            RescueFraming.WriteLead(audio.AsSpan(offset));
            offset += RescueFraming.WarmupLength + RescueFraming.SyncLength;
        }
        else if (format.FixedTone)
        {
            int warmup = ToneWarmup(format);
            ToneFraming.WriteLead(audio.AsSpan(offset), warmup);
            offset += warmup + ToneFraming.SyncLength;
        }
        else
        {
            foreach (byte tone in Warmup)
            {
                FrequencyShift.WriteTone(audio.AsSpan(offset), tone);
                offset += FskSymbol;
            }

            foreach (byte tone in Sync)
            {
                FrequencyShift.WriteTone(audio.AsSpan(offset), tone);
                offset += FskSymbol;
            }
        }

        Span<byte> header = stackalloc byte[HeaderLength];
        header[0] = format.Marker;
        BinaryPrimitives.WriteUInt16LittleEndian(header[1..], format.SizeField(packet.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(header[3..], Checksums.Crc16(header[..3]));
        byte[] headerBits = TrellisCode.Encode(header, false);
        if (format.IsRescue)
            RescueFraming.WriteBits(audio.AsSpan(offset), headerBits);
        else if (format.FixedTone)
            ToneFraming.WriteBits(audio.AsSpan(offset), headerBits, header: true);
        else
            FrequencyShift.WriteBits(audio.AsSpan(offset), headerBits);
        offset += format.IsRescue ? RescueFraming.HeaderSamples : HeaderSamples(format.FixedTone);

        var body = new byte[packet.Length + 4];
        packet.CopyTo(body);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(packet.Length), Checksums.Crc32(packet));
        Whiten(body);
        byte[] bits = TrellisCode.Encode(body, profile.Punctured);
        if (format.IsRescue)
            RescueFraming.WriteBits(audio.AsSpan(offset), bits);
        else if (format.Differential)
            DifferentialInfo.Write(audio.AsSpan(offset), bits, format.IsAnswerer);
        else if (format.Profile == 0 && format.FixedTone)
            ToneFraming.WriteBits(audio.AsSpan(offset), bits, header: false);
        else if (format.Profile == 0)
            FrequencyShift.WriteBits(audio.AsSpan(offset), bits);
        else
            Quadrature.For(format).Write(audio.AsSpan(offset + QamGap, BodyLength(packet.Length, format) - QamGap), bits,
                format.SignalKind);
        return audio;
    }

    public static int WaveLength(int length, byte profileId) => WaveLength(length, DefaultFormat(profileId));

    private static FrameFormat DefaultFormat(byte profileId) => profileId == ModemProfile.Rescue ? FrameFormat.Rescue : profileId <= ModemProfile.LegacyCeiling
        ? new FrameFormat(profileId) : new FrameFormat(profileId, FrameFormat.Signal.Data);

    internal static int WaveLength(int length, FrameFormat format)
    {
        int body = BodyLength(length, format);
        if (format.IsRescue)
        {
            // Leave enough silence to capture both an expanded and a shortened frame at the nominal clock.
            return BodyStart(format) + body + Tail + 2 * RescueFraming.ClockMargin(body);
        }

        return BodyStart(format) + body + Tail;
    }

    internal static int BodyStart(FrameFormat format) => format.IsRescue
        ? Lead + RescueFraming.WarmupLength + RescueFraming.SyncLength + RescueFraming.HeaderSamples
        : format.PrefixLength + (format.FixedTone ? Lead + ToneWarmup(format) : BeforeSync(false))
            + SyncLength(format.FixedTone) + HeaderSamples(format.FixedTone);

    internal static int BodyLength(int length, FrameFormat format)
    {
        int bits = TrellisCode.CodedLength(length + 4, format.Mode.Punctured);
        if (format.IsRescue)
            return bits * RescueFraming.SamplesPerSymbol;
        if (format.Differential)
            return DifferentialInfo.WaveLength(bits);
        if (format.FixedTone && format.Profile == 0)
            return ToneFraming.Symbols(bits) * ToneFraming.SamplesPerSymbol;
        return format.Profile == 0 ? FrequencyShift.Symbols(bits) * FskSymbol
            : QamGap + Quadrature.For(format).WaveLength(bits, format.SignalKind);
    }

    internal static byte[]? Decode(ReadOnlySpan<float> samples, int start, int length,
        FrameFormat format, ToneFraming.Levels levels, RescueFraming.Levels rescueLevels, double timing,
        out double impairment, out int corrected)
    {
        bool punctured = format.Mode.Punctured;
        int codedBits = TrellisCode.CodedLength(length + 4, punctured);
        Complex[]? symbols = null;
        impairment = 0;
        float[] soft;
        if (format.IsRescue)
        {
            soft = RescueFraming.ReadBits(samples, start, codedBits, rescueLevels, ref timing, out impairment);
        }
        else if (format.Differential)
        {
            soft = DifferentialInfo.Read(samples, start, codedBits, format.IsAnswerer, timing, out impairment);
        }
        else if (format.Profile == 0 && format.FixedTone)
        {
            soft = ToneFraming.ReadBits(samples, start, ToneFraming.Symbols(codedBits), levels, ref timing, out impairment);
        }
        else if (format.Profile == 0)
        {
            soft = FrequencyShift.ReadBits(samples, start, FrequencyShift.Symbols(codedBits), ref timing, out impairment);
        }
        else
        {
            const int Margin = 60;
            int nominal = start + QamGap + (int)Math.Round(timing);
            int from = nominal - Margin;
            Quadrature modem = Quadrature.For(format);
            int count = Math.Min(samples.Length - from, modem.WaveLength(codedBits, format.SignalKind) + 2 * Margin);
            soft = modem.Read(samples.Slice(from, count), Margin, codedBits, format.SignalKind, out symbols);
        }

        byte[] data = TrellisCode.Decode(soft, length + 4, punctured, out corrected);
        if (symbols is not null)
            impairment = Quadrature.For(format).Impairment(symbols, TrellisCode.Encode(data, punctured));
        Whiten(data);
        return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(length)) == Checksums.Crc32(data.AsSpan(0, length))
            ? data.AsSpan(0, length).ToArray() : null;
    }

    private static void Whiten(Span<byte> data)
    {
        uint state = 0x617b4e2d;
        for (int i = 0; i < data.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            data[i] ^= (byte)state;
        }
    }
}
