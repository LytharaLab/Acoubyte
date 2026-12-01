namespace Acoubyte.Modem;

internal static class RescueFraming
{
    public const int SamplesPerSymbol = 2 * FrequencyShift.SamplesPerSymbol;
    public const int WarmupLength = 8 * SamplesPerSymbol;
    public const int SyncLength = 24 * SamplesPerSymbol;
    public const int HeaderSamples = (AcousticModem.HeaderLength * 16 + 12) * SamplesPerSymbol;
    private const int Mark = 1;  // 1000 Hz
    private const int Space = 4; // 1600 Hz
    private const int Tracking = 10;
    private const int DriftPartsPerThousand = 1;
    private static ReadOnlySpan<byte> Sync => [1, 0, 1, 1, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 1, 0, 1, 0, 0, 1, 1, 0, 1, 0];

    public readonly record struct Levels(float MarkPower, float SpacePower);

    public static int ClockMargin(int bodySamples) => ((HeaderSamples + bodySamples) * DriftPartsPerThousand + 999) / 1000;

    public static void WriteLead(Span<float> samples)
    {
        for (int i = 0; i < WarmupLength; i += SamplesPerSymbol)
            WriteSymbol(samples[i..], 0);
        WriteBits(samples[WarmupLength..], Sync);
    }

    public static void WriteBits(Span<float> samples, ReadOnlySpan<byte> bits)
    {
        for (int i = 0; i < bits.Length; i++)
            WriteSymbol(samples[(i * SamplesPerSymbol)..], bits[i]);
    }

    public static bool HasLead(ReadOnlySpan<float> samples, int start)
    {
        const int Chip = FrequencyShift.SamplesPerSymbol;
        return start >= 3 * SamplesPerSymbol
            && FrequencyShift.Coherence(samples.Slice(start - 3 * SamplesPerSymbol, Chip), Mark) >= 0.24f
            && FrequencyShift.Coherence(samples.Slice(start - 2 * SamplesPerSymbol, Chip), Mark) >= 0.24f
            && FrequencyShift.Coherence(samples.Slice(start + Chip / 2, Chip), Space) >= 0.18f;
    }

    public static double Score(ReadOnlySpan<float> samples, int start, out Levels levels)
    {
        float mark = 0;
        float space = 0;
        for (int i = 0; i < Sync.Length; i++)
        {
            var window = samples.Slice(start + i * SamplesPerSymbol, SamplesPerSymbol);
            Power(window, out float a, out float b, out float energy);
            if (Sync[i] == 0)
                mark += (a - b) / energy;
            else
                space += (b - a) / energy;
        }

        levels = new Levels(mark / 12, space / 12);
        return Math.Min(levels.MarkPower, levels.SpacePower);
    }

    public static float[] ReadBits(ReadOnlySpan<float> samples, int start, int count, Levels levels, ref double timing,
        out double impairment)
    {
        var soft = new float[count];
        double noise = 0;
        for (int i = 0; i < count; i++)
        {
            int center = Math.Clamp(start + i * SamplesPerSymbol + (int)Math.Round(timing), Tracking,
                samples.Length - SamplesPerSymbol - Tracking);
            soft[i] = Metric(samples.Slice(center, SamplesPerSymbol), levels, out float coherence);
            noise += 1 - coherence;
            float early = Metric(samples.Slice(center - Tracking, SamplesPerSymbol), levels, out _);
            float late = Metric(samples.Slice(center + Tracking, SamplesPerSymbol), levels, out _);
            timing += Math.Clamp((late - early) * Math.Clamp(soft[i], -1, 1) * 2.5, -1, 1);
        }

        impairment = noise / count;
        return soft;
    }

    private static void WriteSymbol(Span<float> samples, byte bit)
    {
        int tone = bit == 0 ? Mark : Space;
        for (int i = 0; i < SamplesPerSymbol; i++)
            samples[i] = 0.57f * FrequencyShift.SampleTone(tone, i % FrequencyShift.SamplesPerSymbol);
    }

    private static float Metric(ReadOnlySpan<float> window, Levels levels, out float coherence)
    {
        Power(window, out float mark, out float space, out float energy);
        coherence = Math.Clamp((mark + space) / energy, 0, 1);
        return Math.Clamp((mark / levels.MarkPower - space / levels.SpacePower) / energy, -2, 2);
    }

    private static void Power(ReadOnlySpan<float> window, out float mark, out float space, out float energy)
    {
        mark = FrequencyShift.DoubleWindowPower(window, Mark);
        space = FrequencyShift.DoubleWindowPower(window, Space);
        energy = Math.Max(1e-6f, (FrequencyShift.SignalEnergy(window)
            + FrequencyShift.SignalEnergy(window[FrequencyShift.SamplesPerSymbol..])) * (SamplesPerSymbol / 2));
    }
}
