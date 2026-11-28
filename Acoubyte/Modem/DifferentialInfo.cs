using System.Numerics;

namespace Acoubyte.Modem;

internal static class DifferentialInfo
{
    private const int SamplesPerSymbol = ModemProfile.SampleRate / 600;
    private const int Gap = 6 * SamplesPerSymbol;
    private static readonly Complex[][] Carrier = [CreateCarrier(1200), CreateCarrier(2400)];
    private static readonly Complex[] Guard = CreateCarrier(1800);
    private static ReadOnlySpan<byte> Sync => [1, 1, 1, 1, 0, 1, 1, 1, 0, 0, 1, 0];

    public static int WaveLength(int bits) => Gap + (1 + Sync.Length + bits) * SamplesPerSymbol;

    public static void Write(Span<float> output, ReadOnlySpan<byte> bits, bool answerer)
    {
        int sign = 1;
        var carrier = Carrier[answerer ? 1 : 0];
        for (int i = 0; i <= Sync.Length + bits.Length; i++)
        {
            byte bit = i == 0 ? (byte)0 : i <= Sync.Length ? Sync[i - 1] : bits[i - Sync.Length - 1];
            if (bit != 0)
                sign = -sign;
            var symbol = output.Slice(Gap + i * SamplesPerSymbol, SamplesPerSymbol);
            for (int j = 0; j < SamplesPerSymbol; j++)
            {
                double tone = sign * (answerer ? 0.36 : 0.40) * carrier[j].Imaginary;
                symbol[j] = (float)(tone + (answerer ? 0.18 * Guard[j].Imaginary : 0));
            }
        }
    }

    public static float[] Read(ReadOnlySpan<float> samples, int start, int bits, bool answerer, double hint,
        out double impairment)
    {
        var carrier = Carrier[answerer ? 1 : 0];
        int nominal = start + Gap + (int)Math.Round(hint);
        int origin = nominal;
        double best = double.NegativeInfinity;
        for (int offset = -8; offset <= 8; offset++)
        {
            int index = nominal + offset;
            Complex previous = Demodulate(samples.Slice(index, SamplesPerSymbol), carrier, out _);
            double score = 0;
            for (int i = 0; i < Sync.Length; i++)
            {
                Complex current = Demodulate(samples.Slice(index + (i + 1) * SamplesPerSymbol, SamplesPerSymbol), carrier, out _);
                score += (Sync[i] == 0 ? 1 : -1) * (current * Complex.Conjugate(previous)).Real;
                previous = current;
            }

            if (score > best)
            {
                origin = index;
                best = score;
            }
        }

        var soft = new float[bits];
        origin += Sync.Length * SamplesPerSymbol;
        Complex last = Demodulate(samples.Slice(origin, SamplesPerSymbol), carrier, out double lastPower);
        double error = 0;
        for (int i = 0; i < bits; i++)
        {
            int index = origin + (i + 1) * SamplesPerSymbol;
            Complex next = Demodulate(samples.Slice(index, SamplesPerSymbol), carrier, out double power);
            double normalization = Math.Max(1e-8, SamplesPerSymbol * Math.Sqrt(power * lastPower) / 2);
            double projection = (next * Complex.Conjugate(last)).Real;
            soft[i] = (float)Math.Clamp(projection / normalization, -1, 1);
            double amplitude = next.Magnitude * last.Magnitude;
            error += 1 - Math.Clamp(Math.Abs(projection) / Math.Max(1e-8, amplitude), 0, 1);
            last = next;
            lastPower = power;
        }

        impairment = error / bits;
        return soft;
    }

    private static Complex[] CreateCarrier(int frequency) => Enumerable.Range(0, SamplesPerSymbol)
        .Select(i => Complex.FromPolarCoordinates(1, 2 * Math.PI * frequency * i / ModemProfile.SampleRate)).ToArray();

    private static Complex Demodulate(ReadOnlySpan<float> samples, Complex[] carrier, out double power)
    {
        Complex value = default;
        power = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            value += samples[i] * carrier[i];
            power += samples[i] * samples[i];
        }

        return value;
    }
}
