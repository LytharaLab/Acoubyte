using System.Buffers.Binary;

namespace Acoubyte.Modem;

public sealed class AcousticReceiver
{
    private const int Stride = 5;
    private const int ScanMargin = 7;
    private const int TailMargin = 132;
    private const int Symbol = AcousticModem.FskSymbol;

    private float[] buffer = new float[16384];
    private int available;
    private int cursor;
    private int candidate = -1;
    private int start;
    private int length;
    private double timing;
    private bool fixedTone;
    private bool rescue;
    private ToneFraming.Levels levels;
    private RescueFraming.Levels rescueLevels;
    private FrameFormat? pendingFormat;

    public sealed record Frame(byte[]? Packet, byte Profile, double Impairment, int CorrectedBits)
    {
        internal FrameFormat Format { get; init; }

        internal bool DetectedAnswer { get; init; }

        internal bool MeasuredLine { get; init; }

        internal byte LinePlan { get; init; }
    }

    public event Action<Frame>? Received;

    public void Push(ReadOnlySpan<float> samples)
    {
        if (available + samples.Length > buffer.Length)
            Array.Resize(ref buffer, Math.Max(available + samples.Length, buffer.Length * 2));
        samples.CopyTo(buffer.AsSpan(available));
        available += samples.Length;

        while (true)
        {
            if (candidate < 0 && !FindSync())
                break;

            if (pendingFormat is null)
            {
                int header = candidate + (rescue ? RescueFraming.SyncLength : AcousticModem.SyncLength(fixedTone));
                int headerSamples = rescue ? RescueFraming.HeaderSamples : AcousticModem.HeaderSamples(fixedTone);
                if (available < header + headerSamples + ScanMargin)
                    break;

                timing = 0;
                var wave = buffer.AsSpan(0, available);
                float[] soft = rescue ? RescueFraming.ReadBits(wave, header, headerSamples / RescueFraming.SamplesPerSymbol,
                    rescueLevels, ref timing, out _) : fixedTone
                    ? ToneFraming.ReadBits(wave, header, headerSamples / ToneFraming.SamplesPerSymbol, levels, ref timing, out _)
                    : FrequencyShift.ReadBits(wave, header, headerSamples / Symbol, ref timing, out _);
                byte[] data = TrellisCode.Decode(soft, AcousticModem.HeaderLength, false, out _);
                ushort size = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1));
                if (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(3)) != Checksums.Crc16(data.AsSpan(0, 3))
                    || !FrameFormat.TryRead(data[0], size, fixedTone, rescue, out FrameFormat parsed, out length))
                {
                    cursor = candidate + Symbol / 2;
                    candidate = -1;
                    continue;
                }

                start = header + headerSamples;
                pendingFormat = parsed;
            }

            FrameFormat format = pendingFormat.Value;
            int bodySamples = AcousticModem.BodyLength(length, format);
            int end = start + bodySamples;
            int clockMargin = format.IsRescue ? RescueFraming.ClockMargin(bodySamples) : 0;
            if (available < end + TailMargin + clockMargin)
                break;

            byte[]? packet = AcousticModem.Decode(buffer.AsSpan(0, available), start, length, format, levels, rescueLevels, timing,
                out double impairment, out int corrected);
            Frame frame = ObservePrefix(new Frame(packet, format.Profile, impairment, corrected) { Format = format });
            cursor = packet is null ? start : end - TailMargin - clockMargin;
            candidate = -1;
            pendingFormat = null;
            Received?.Invoke(frame);
        }

        Compact();
    }

    private Frame ObservePrefix(Frame frame)
    {
        int prefix = frame.Format.PrefixLength;
        int prefixStart = candidate - AcousticModem.BeforeSync(fixedTone) - prefix;
        if (frame.Packet is null || prefix == 0 || prefixStart < -ScanMargin)
            return frame;

        var wave = buffer.AsSpan(Math.Max(prefixStart, 0), prefix);
        if (frame.Format.SignalKind == FrameFormat.Signal.AnswerTone)
            return frame with { DetectedAnswer = V34Signals.DetectAnswer(wave) };
        var (measured, plan) = V34Signals.MeasureLine(wave, frame.Format.IsAnswerer);
        return frame with { MeasuredLine = measured, LinePlan = plan };
    }

    private bool FindSync()
    {
        int last = available - Math.Max(AcousticModem.SyncLength(false), ToneFraming.SyncLength) - ScanMargin;
        cursor = Math.Max(cursor, ScanMargin);
        for (; cursor <= last; cursor += Stride)
        {
            if (RescueFraming.HasLead(buffer.AsSpan(0, available), cursor))
            {
                if (cursor + RescueFraming.SyncLength + 3 * Stride > available)
                    return false;
                if (SearchRescue())
                    return true;
            }

            if (cursor <= last - 3 * Stride && SearchFixedTone())
                return true;

            // Hold the final few offsets until the complete tone synchronization window is available.
            if (cursor > last - 3 * Stride && ToneFraming.HasLead(buffer.AsSpan(0, available), cursor))
                return false;

            int votes = (MatchTone(cursor, 0) >= 0.30 ? 1 : 0) + (MatchTone(cursor, 7) >= 0.30 ? 1 : 0)
                + (MatchTone(cursor, 13) >= 0.30 ? 1 : 0) + (MatchTone(cursor, 21) >= 0.30 ? 1 : 0);
            if (votes < 2)
                continue;

            double coarse = SyncScore(cursor);
            if (coarse < 0.53)
                continue;

            int bestPosition = cursor;
            double best = coarse;
            for (int shift = -Stride; shift <= Math.Min(3 * Stride, last - cursor + ScanMargin); shift++)
            {
                double score = SyncScore(cursor + shift);
                if (score > best)
                {
                    best = score;
                    bestPosition = cursor + shift;
                }
            }

            // An early candidate can already correlate. Finish the local peak search before locking.
            while (bestPosition < last && bestPosition <= cursor + Symbol / 3)
            {
                double later = SyncScore(bestPosition + 1);
                if (later <= best)
                    break;
                best = later;
                bestPosition++;
            }

            candidate = bestPosition;
            fixedTone = false;
            rescue = false;
            return true;
        }

        return false;
    }

    private bool SearchFixedTone()
    {
        var samples = buffer.AsSpan(0, available);
        if (!ToneFraming.HasLead(samples, cursor))
            return false;

        double best = ToneFraming.Score(samples, cursor, out ToneFraming.Levels selected);
        if (best < 0.72)
            return false;

        int onset = cursor;
        for (int shift = -Stride; shift <= 3 * Stride; shift++)
        {
            double candidateScore = ToneFraming.Score(samples, cursor + shift, out var candidateLevels);
            if (candidateScore <= best)
                continue;
            onset = cursor + shift;
            selected = candidateLevels;
            best = candidateScore;
        }

        candidate = onset;
        levels = selected;
        fixedTone = true;
        rescue = false;
        return true;
    }

    private bool SearchRescue()
    {
        var samples = buffer.AsSpan(0, available);
        double best = RescueFraming.Score(samples, cursor, out var selected);
        if (best < 0.32)
            return false;

        int onset = cursor;
        for (int shift = -Stride; shift <= 3 * Stride; shift++)
        {
            double score = RescueFraming.Score(samples, cursor + shift, out var measured);
            if (score <= best)
                continue;
            best = score;
            onset = cursor + shift;
            selected = measured;
        }

        // The first lead match can be early by almost half a symbol. Follow the local correlation peak.
        while (onset < cursor + RescueFraming.SamplesPerSymbol / 2
            && onset + RescueFraming.SyncLength < available)
        {
            double score = RescueFraming.Score(samples, onset + 1, out var measured);
            if (score <= best)
                break;
            best = score;
            onset++;
            selected = measured;
        }

        candidate = onset;
        rescueLevels = selected;
        fixedTone = false;
        rescue = true;
        return true;
    }

    private float MatchTone(int position, int symbol) => FrequencyShift.Coherence(
        buffer.AsSpan(position + symbol * Symbol, Symbol), AcousticModem.Sync[symbol]);

    private double SyncScore(int position)
    {
        double score = 0;
        for (int symbol = 0; symbol < AcousticModem.Sync.Length; symbol++)
            score += MatchTone(position, symbol);
        return score / AcousticModem.Sync.Length;
    }

    private void Compact()
    {
        int history = V34Signals.HistoryLength + Math.Max(AcousticModem.BeforeSync(false), AcousticModem.BeforeSync(true)) + ScanMargin;
        int skip = (candidate < 0 ? cursor : candidate) - history;
        if (skip < 4096)
            return;
        buffer.AsSpan(skip, available - skip).CopyTo(buffer);
        available -= skip;
        cursor -= skip;
        if (candidate >= 0)
            candidate -= skip;
        start -= skip;
    }
}
