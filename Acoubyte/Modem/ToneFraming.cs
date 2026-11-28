namespace Acoubyte.Modem;

internal static class ToneFraming
{
    public const int SamplesPerSymbol = FrequencyShift.SamplesPerSymbol;
    public const int WarmupLength = 16 * SamplesPerSymbol;
    public const int ShortWarmupLength = 5 * SamplesPerSymbol;
    public const int SyncSymbols = 24;
    public const int SyncLength = SyncSymbols * SamplesPerSymbol;
    private const int Ramp = 8;
    private const int CallerTone = 2;  // 1200 Hz, the V.34 calling tone.
    private const int Lower = 0;       // 800 Hz.
    private const int Pilot = CallerTone;
    private const int Upper = 4;       // 1600 Hz.
    private const float Quiet = 0.068f;
    private const float Loud = 0.32f;
    private const float Reference = 0.21f;
    private static ReadOnlySpan<byte> Sync => [3, 0, 1, 2, 0, 3, 2, 3, 1, 0, 2, 2, 3, 1, 1, 0, 3, 3, 0, 1, 2, 1, 2, 0];

    public readonly record struct Levels(float LowerCenter, float UpperCenter, float LowerSpan, float UpperSpan);

    public static int Symbols(int bits) => (bits + 1) / 2;

    public static void WriteLead(Span<float> samples, int warmup)
    {
        for (int i = 0; i < warmup; i++)
        {
            float edge = Math.Min(1, Math.Min(i, warmup - 1 - i) / 48f);
            samples[i] = 0.42f * edge * FrequencyShift.SampleTone(CallerTone, i % SamplesPerSymbol);
        }

        byte previous = 0;
        for (int i = 0; i < SyncSymbols; i++)
        {
            WriteSymbol(samples.Slice(warmup + i * SamplesPerSymbol), Sync[i], previous);
            previous = Sync[i];
        }
    }

    public static void WriteBits(Span<float> samples, ReadOnlySpan<byte> bits, bool header)
    {
        byte previous = header ? Sync[^1] : (byte)0;
        for (int i = 0; i < bits.Length; i += 2)
        {
            byte pair = (byte)((bits[i] << 1) | (i + 1 < bits.Length ? bits[i + 1] : 0));
            WriteSymbol(samples[(i / 2 * SamplesPerSymbol)..], pair, previous);
            previous = pair;
        }
    }

    public static bool HasLead(ReadOnlySpan<float> samples, int start)
    {
        int lead = start - 3 * SamplesPerSymbol;
        return lead >= 0 && FrequencyShift.Coherence(samples.Slice(lead, SamplesPerSymbol), CallerTone) > 0.56f;
    }

    public static double Score(ReadOnlySpan<float> samples, int start, out Levels levels)
    {
        double lowerLow = 0;
        double lowerHigh = 0;
        double upperLow = 0;
        double upperHigh = 0;
        double lowerSquares = 0;
        double upperSquares = 0;
        for (int i = 0; i < SyncSymbols; i++)
        {
            ReadSymbol(samples.Slice(start + i * SamplesPerSymbol, SamplesPerSymbol), out float lower, out float upper, out _);
            if ((Sync[i] & 2) == 0)
                lowerLow += lower;
            else
                lowerHigh += lower;
            if ((Sync[i] & 1) == 0)
                upperLow += upper;
            else
                upperHigh += upper;
            lowerSquares += lower * lower;
            upperSquares += upper * upper;
        }

        double lowerCenter = (lowerLow + lowerHigh) / SyncSymbols;
        double upperCenter = (upperLow + upperHigh) / SyncSymbols;
        double lowerSpan = (lowerHigh - lowerLow) / SyncSymbols;
        double upperSpan = (upperHigh - upperLow) / SyncSymbols;
        levels = new Levels((float)lowerCenter, (float)upperCenter, (float)lowerSpan, (float)upperSpan);
        if (lowerSpan < 0.34 || upperSpan < 0.34)
            return 0;

        double lowerCorrelation = lowerSpan / Math.Sqrt(Math.Max(0.01, lowerSquares / SyncSymbols - lowerCenter * lowerCenter));
        double upperCorrelation = upperSpan / Math.Sqrt(Math.Max(0.01, upperSquares / SyncSymbols - upperCenter * upperCenter));
        return (lowerCorrelation + upperCorrelation) * 0.5;
    }

    public static float[] ReadBits(ReadOnlySpan<float> samples, int start, int symbols, Levels levels, ref double timing,
        out double impairment)
    {
        var soft = new float[symbols * 2];
        double error = 0;
        for (int symbol = 0; symbol < symbols; symbol++)
        {
            int index = Math.Clamp(start + symbol * SamplesPerSymbol + (int)Math.Round(timing), 3,
                samples.Length - SamplesPerSymbol - 3);
            ReadSymbol(samples.Slice(index, SamplesPerSymbol), out float lower, out float upper, out float coherence);
            soft[symbol * 2] = Metric(lower, levels.LowerCenter, levels.LowerSpan);
            soft[symbol * 2 + 1] = Metric(upper, levels.UpperCenter, levels.UpperSpan);
            error += 1 - coherence;

            ReadSymbol(samples.Slice(index - 3, SamplesPerSymbol), out _, out _, out float early);
            ReadSymbol(samples.Slice(index + 3, SamplesPerSymbol), out _, out _, out float late);
            timing += Math.Clamp((late - early) * 2, -0.42, 0.42);
        }

        impairment = error / symbols;
        return soft;
    }

    private static float Metric(float value, float center, float span) => Math.Clamp((center - value) / span, -2, 2);

    private static void WriteSymbol(Span<float> samples, byte bits, byte previous)
    {
        float lower = (bits & 2) != 0 ? Loud : Quiet;
        float upper = (bits & 1) != 0 ? Loud : Quiet;
        float oldLower = (previous & 2) != 0 ? Loud : Quiet;
        float oldUpper = (previous & 1) != 0 ? Loud : Quiet;
        for (int i = 0; i < SamplesPerSymbol; i++)
        {
            float blend = Math.Min(1, (float)i / Ramp);
            samples[i] = FrequencyShift.SampleTone(Lower, i) * (oldLower + blend * (lower - oldLower))
                + FrequencyShift.SampleTone(Upper, i) * (oldUpper + blend * (upper - oldUpper))
                + FrequencyShift.SampleTone(Pilot, i) * Reference;
        }
    }

    private static void ReadSymbol(ReadOnlySpan<float> samples, out float lower, out float upper, out float coherence)
    {
        float a = FrequencyShift.Power(samples, Lower);
        float b = FrequencyShift.Power(samples, Upper);
        float pilot = FrequencyShift.Power(samples, Pilot);
        float power = a + b + pilot;
        float reference = Math.Max(1e-6f, power);
        lower = MathF.Log(Math.Max(1e-5f, a / reference));
        upper = MathF.Log(Math.Max(1e-5f, b / reference));
        coherence = Math.Clamp(power * (2f / SamplesPerSymbol) / Math.Max(1e-6f, FrequencyShift.SignalEnergy(samples)), 0, 1);
    }
}
