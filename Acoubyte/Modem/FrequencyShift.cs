using System.Numerics;

namespace Acoubyte.Modem;

internal static class FrequencyShift
{
    public const int SamplesPerSymbol = 60;
    public const int BitsPerSymbol = 3;
    private const float Amplitude = 0.51f;
    private static readonly float[][] Cos = new float[8][];
    private static readonly float[][] Sin = new float[8][];

    static FrequencyShift()
    {
        for (int tone = 0; tone < 8; tone++)
        {
            int cycles = tone + 4;
            Cos[tone] = new float[SamplesPerSymbol];
            Sin[tone] = new float[SamplesPerSymbol];
            for (int i = 0; i < SamplesPerSymbol; i++)
            {
                double phase = 2 * Math.PI * cycles * i / SamplesPerSymbol;
                Cos[tone][i] = (float)Math.Cos(phase);
                Sin[tone][i] = (float)Math.Sin(phase);
            }
        }
    }

    public static int Symbols(int codedBits) => (codedBits + BitsPerSymbol - 1) / BitsPerSymbol;

    public static void WriteTone(Span<float> target, int tone)
    {
        for (int i = 0; i < SamplesPerSymbol; i++)
            target[i] = Sin[tone][i] * Amplitude;
    }

    public static void WriteBits(Span<float> target, ReadOnlySpan<byte> bits)
    {
        for (int position = 0; position < bits.Length; position += BitsPerSymbol)
        {
            int tone = 0;
            for (int bit = 0; bit < BitsPerSymbol; bit++)
                tone = (tone << 1) | (position + bit < bits.Length ? bits[position + bit] : 0);
            WriteTone(target, tone);
            target = target[SamplesPerSymbol..];
        }
    }

    public static float Coherence(ReadOnlySpan<float> samples, int tone)
    {
        float power = Dot(samples, samples);
        return power < 1e-8f ? 0 : Math.Clamp(Power(samples, tone) * (2f / SamplesPerSymbol) / power, 0, 1);
    }

    public static float[] ReadBits(ReadOnlySpan<float> samples, int start, int symbols, ref double offset,
        out double impairment)
    {
        var soft = new float[symbols * BitsPerSymbol];
        Span<float> energies = stackalloc float[8];
        double error = 0;
        for (int symbol = 0; symbol < symbols; symbol++)
        {
            int center = Math.Clamp(start + symbol * SamplesPerSymbol + (int)Math.Round(offset), 3,
                samples.Length - SamplesPerSymbol - 3);
            var window = samples.Slice(center, SamplesPerSymbol);
            int winner = 0;
            for (int tone = 0; tone < 8; tone++)
            {
                energies[tone] = Power(window, tone);
                if (energies[tone] > energies[winner])
                    winner = tone;
            }

            float energy = Math.Max(1e-6f, Dot(window, window) * SamplesPerSymbol / 2);

            for (int bit = 0; bit < BitsPerSymbol; bit++)
            {
                float zero = 0;
                float one = 0;
                for (int tone = 0; tone < 8; tone++)
                {
                    if ((tone & (4 >> bit)) == 0)
                        zero = Math.Max(zero, energies[tone]);
                    else
                        one = Math.Max(one, energies[tone]);
                }

                soft[symbol * BitsPerSymbol + bit] = (zero - one) / energy;
            }

            float coherence = Math.Clamp(energies[winner] / energy, 0, 1);
            error += 1 - coherence;
            var early = samples.Slice(center - 3, SamplesPerSymbol);
            var late = samples.Slice(center + 3, SamplesPerSymbol);
            offset += Math.Clamp((Coherence(late, winner) - Coherence(early, winner)) * 1.1, -0.55, 0.55);
        }

        impairment = error / symbols;
        return soft;
    }

    public static float SampleTone(int tone, int index) => Sin[tone][index];

    public static float SignalEnergy(ReadOnlySpan<float> samples) => Dot(samples, samples);

    public static float Power(ReadOnlySpan<float> samples, int tone)
    {
        var i = Dot(samples, Cos[tone]);
        var q = Dot(samples, Sin[tone]);
        return i * i + q * q;
    }

    public static float DoubleWindowPower(ReadOnlySpan<float> samples, int tone)
    {
        var second = samples[SamplesPerSymbol..];
        float i = Dot(samples, Cos[tone]) + Dot(second, Cos[tone]);
        float q = Dot(samples, Sin[tone]) + Dot(second, Sin[tone]);
        return i * i + q * q;
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int width = Vector<float>.Count;
        int index = 0;
        Vector<float> vector = Vector<float>.Zero;
        for (; index <= SamplesPerSymbol - width; index += width)
            vector += new Vector<float>(a[index..]) * new Vector<float>(b[index..]);
        float result = Vector.Sum(vector);
        for (; index < SamplesPerSymbol; index++)
            result += a[index] * b[index];
        return result;
    }
}
