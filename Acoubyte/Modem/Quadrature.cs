using System.Numerics;

namespace Acoubyte.Modem;

internal sealed class Quadrature
{
    private const int LegacyTrainingLength = 112;
    private const int DataBetweenPilots = 32;
    private const int PilotCount = 3;
    private const int EqualizerRadius = 4;
    private const int Taps = EqualizerRadius * 2 + 1;
    private static readonly Complex[] LegacyTraining = MakeLegacyTraining();
    private static readonly Complex[] Pilots = [LegacyTraining[0], LegacyTraining[8], LegacyTraining[17]];
    private static readonly (Quadrature Primary, Quadrature? Alternate)[] Modems = ModemProfile.All.Skip(1).Take(ModemProfile.Fastest)
        .Select(p => (new Quadrature(p, false), p.HasAlternateCarrier ? new Quadrature(p, true) : null)).ToArray();

    private readonly int samplesPerSymbol;
    private readonly int bitsPerSymbol;
    private readonly int axisBits;
    private readonly int halfPulse;
    private readonly double[] pulse;
    private readonly double[] levels;
    private readonly Complex[] carrier;

    private Quadrature(ModemProfile profile, bool alternate)
    {
        samplesPerSymbol = profile.SamplesPerSymbol;
        bitsPerSymbol = profile.BitsPerSymbol;
        axisBits = bitsPerSymbol / 2;
        halfPulse = (profile.SymbolsPerSecond == 3000 ? 12 : 5) * samplesPerSymbol;
        double rollOff = profile.SymbolsPerSecond == 3000 ? 0.12 : 0.25;
        pulse = Enumerable.Range(-halfPulse, halfPulse * 2 + 1)
            .Select(sample => RootRaisedCosine((double)sample / samplesPerSymbol, rollOff)).ToArray();
        int frequency = profile.CarrierHz(alternate);
        int period = frequency switch { 1600 => 15, 2000 => 6, _ => 20 };
        carrier = Enumerable.Range(0, period).Select(i => Complex.FromPolarCoordinates(1,
            i * 2 * Math.PI * frequency / ModemProfile.SampleRate)).ToArray();
        int levelCount = 1 << axisBits;
        double scale = Math.Sqrt(2.0 * (levelCount * levelCount - 1) / 3);
        levels = new double[levelCount];
        for (int level = 0; level < levelCount; level++)
            levels[level ^ (level >> 1)] = (2 * level - levelCount + 1) / scale;
    }

    public static Quadrature For(FrameFormat format)
    {
        var modems = Modems[format.Profile - 1];
        return format.AlternateCarrier ? modems.Alternate! : modems.Primary;
    }

    public int WaveLength(int codedBits, FrameFormat.Signal signal)
    {
        int data = (codedBits + bitsPerSymbol - 1) / bitsPerSymbol;
        int training = Training(signal).Length;
        int slots = training + ((data + DataBetweenPilots - 1) / DataBetweenPilots + 1) * PilotCount + data;
        return (slots - 1) * samplesPerSymbol + 2 * halfPulse + 1;
    }

    public void Write(Span<float> target, ReadOnlySpan<byte> bits, FrameFormat.Signal signal)
    {
        int symbols = (bits.Length + bitsPerSymbol - 1) / bitsPerSymbol;
        var baseband = new Complex[target.Length];
        ReadOnlySpan<Complex> training = Training(signal);
        for (int i = 0; i < training.Length; i++)
            AddPulse(baseband, i, training[i]);

        int bit = 0;
        int sent = 0;
        int slot = training.Length;
        while (true)
        {
            for (int pilot = 0; pilot < PilotCount; pilot++)
                AddPulse(baseband, slot++, Pilots[pilot]);
            if (sent == symbols)
                break;

            int count = Math.Min(DataBetweenPilots, symbols - sent);
            for (int i = 0; i < count; i++, sent++)
            {
                int label = 0;
                for (int j = 0; j < bitsPerSymbol; j++, bit++)
                    label = (label << 1) | (bit < bits.Length ? bits[bit] : 0);
                AddPulse(baseband, slot++, Symbol(label));
            }
        }

        double power = 0;
        double peak = 0;
        for (int i = 0; i < target.Length; i++)
        {
            double sample = (baseband[i] * carrier[i % carrier.Length]).Real;
            target[i] = (float)sample;
            power += sample * sample;
            peak = Math.Max(peak, Math.Abs(sample));
        }

        float gain = (float)Math.Min(0.8 / peak, 0.27 / Math.Sqrt(power / target.Length));
        for (int i = 0; i < target.Length; i++)
            target[i] *= gain;
    }

    public float[] Read(ReadOnlySpan<float> samples, int nominal, int codedBits, FrameFormat.Signal signal, out Complex[] decoded)
    {
        var mixed = new Complex[samples.Length];
        for (int i = 0; i < mixed.Length; i++)
            mixed[i] = Complex.Conjugate(carrier[i % carrier.Length]) * samples[i];

        var matched = new Complex[mixed.Length];
        for (int i = halfPulse; i < matched.Length - halfPulse; i++)
        {
            Complex value = default;
            for (int tap = 0; tap < pulse.Length; tap++)
                value += pulse[tap] * mixed[i - halfPulse + tap];
            matched[i] = value;
        }

        ReadOnlySpan<Complex> training = Training(signal);
        int firstTraining = V34Signals.FirstTrainingSymbol(signal);
        int origin = Align(matched, nominal + halfPulse, training);
        Complex[] equalizer = Train(matched, origin, training, firstTraining);
        int dataSymbols = (codedBits + bitsPerSymbol - 1) / bitsPerSymbol;
        int groups = (dataSymbols + DataBetweenPilots - 1) / DataBetweenPilots;
        var sync = new (double Offset, Complex Gain)[groups + 1];
        for (int group = 0; group <= groups; group++)
        {
            double previous = group == 0 ? 0 : sync[group - 1].Offset;
            double predicted = group < 2 ? previous : previous + 0.55 * (previous - sync[group - 2].Offset);
            int slot = training.Length + group * PilotCount + Math.Min(group * DataBetweenPilots, dataSymbols);
            double center = origin + slot * samplesPerSymbol;
            sync[group] = Track(matched, equalizer, center, predicted);
        }

        var soft = new float[dataSymbols * bitsPerSymbol];
        decoded = new Complex[dataSymbols];
        for (int i = 0; i < dataSymbols; i++)
        {
            int group = i / DataBetweenPilots;
            int groupLength = Math.Min(DataBetweenPilots, dataSymbols - group * DataBetweenPilots);
            int within = i % DataBetweenPilots;
            double t = (within + PilotCount - 1.0) / (groupLength + PilotCount);
            double shift = sync[group].Offset * (1 - t) + sync[group + 1].Offset * t;
            Complex gain = sync[group].Gain * (1 - t) + sync[group + 1].Gain * t;
            double position = origin + (training.Length + (group + 1) * PilotCount + i) * samplesPerSymbol + shift;
            Complex measured = Equalize(matched, equalizer, position);
            decoded[i] = gain.Magnitude > 0.08 ? measured / gain : measured;
            ReadAxis(decoded[i].Real, soft.AsSpan(i * bitsPerSymbol, axisBits));
            ReadAxis(decoded[i].Imaginary, soft.AsSpan(i * bitsPerSymbol + axisBits, axisBits));
        }

        return soft;
    }

    public double Impairment(ReadOnlySpan<Complex> symbols, ReadOnlySpan<byte> bits)
    {
        double error = 0;
        double signal = 0;
        int bit = 0;
        foreach (Complex measured in symbols)
        {
            int label = 0;
            for (int j = 0; j < bitsPerSymbol; j++, bit++)
                label = (label << 1) | (bit < bits.Length ? bits[bit] : 0);
            Complex expected = Symbol(label);
            error += Square(measured - expected);
            signal += Square(expected);
        }

        return Math.Clamp(error / Math.Max(signal, 1e-6), 0, 1);
    }

    private static ReadOnlySpan<Complex> Training(FrameFormat.Signal signal) => signal == FrameFormat.Signal.Legacy
        ? LegacyTraining : V34Signals.Training(signal);

    private static double Square(Complex value) => value.Real * value.Real + value.Imaginary * value.Imaginary;

    private static Complex[] MakeLegacyTraining()
    {
        var result = new Complex[LegacyTrainingLength];
        uint seed = 0x2fae38e1;
        for (int i = 0; i < result.Length; i++)
        {
            seed ^= seed << 13;
            seed ^= seed >> 17;
            seed ^= seed << 5;
            result[i] = new Complex((seed & 1) == 0 ? -1 : 1, (seed & 2) == 0 ? -1 : 1) / Math.Sqrt(2);
        }

        return result;
    }

    private static double RootRaisedCosine(double t, double rollOff)
    {
        if (Math.Abs(t) < 1e-9)
            return 1 + rollOff * (4 / Math.PI - 1);
        if (Math.Abs(Math.Abs(t) - 1 / (4 * rollOff)) < 1e-9)
        {
            double angle = Math.PI / (4 * rollOff);
            return rollOff / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(angle) + (1 - 2 / Math.PI) * Math.Cos(angle));
        }

        return (Math.Sin(Math.PI * t * (1 - rollOff)) + 4 * rollOff * t * Math.Cos(Math.PI * t * (1 + rollOff)))
            / (Math.PI * t * (1 - Math.Pow(4 * rollOff * t, 2)));
    }

    private static Complex Sample(Complex[] input, double position)
    {
        int low = Math.Clamp((int)Math.Floor(position), 1, input.Length - 3);
        double t = Math.Clamp(position - low, 0, 1);
        // Cubic interpolation keeps the fractional equalizer taps usable at five samples per symbol.
        Complex a = input[low - 1];
        Complex b = input[low];
        Complex c = input[low + 1];
        Complex d = input[low + 2];
        return b + 0.5 * t * (c - a + t * (2 * a - 5 * b + 4 * c - d + t * (3 * (b - c) + d - a)));
    }

    private Complex Symbol(int label) => new(levels[label >> axisBits], levels[label & (levels.Length - 1)]);

    private void AddPulse(Complex[] target, int slot, Complex value)
    {
        int start = slot * samplesPerSymbol;
        for (int i = 0; i < pulse.Length; i++)
            target[start + i] += pulse[i] * value;
    }

    private int Align(Complex[] source, int expected, ReadOnlySpan<Complex> training)
    {
        double best = -1;
        int selected = expected;
        int radius = samplesPerSymbol * 2;
        for (int shift = -radius; shift <= radius; shift++)
        {
            Complex sum = default;
            double energy = 0;
            for (int i = 8; i < training.Length - 8; i++)
            {
                Complex sample = source[expected + shift + i * samplesPerSymbol];
                sum += sample * Complex.Conjugate(training[i]);
                energy += Square(sample);
            }

            double score = Square(sum) / Math.Max(energy, 1e-12);
            if (score > best)
            {
                best = score;
                selected = expected + shift;
            }
        }

        return selected;
    }

    private Complex[] Train(Complex[] source, int origin, ReadOnlySpan<Complex> training, int first)
    {
        var matrix = new Complex[Taps, Taps + 1];
        Span<Complex> row = stackalloc Complex[Taps];
        for (int i = first; i < training.Length - 5; i++)
        {
            double position = origin + i * samplesPerSymbol;
            for (int tap = 0; tap < Taps; tap++)
                row[tap] = Sample(source, position + (tap - EqualizerRadius) * samplesPerSymbol / 2.0);
            for (int a = 0; a < Taps; a++)
            {
                Complex conjugate = Complex.Conjugate(row[a]);
                for (int b = 0; b < Taps; b++)
                    matrix[a, b] += conjugate * row[b];
                matrix[a, Taps] += conjugate * training[i];
            }
        }

        double regularizer = matrix[EqualizerRadius, EqualizerRadius].Real * 0.001 + 1e-8;
        for (int rowIndex = 0; rowIndex < Taps; rowIndex++)
            matrix[rowIndex, rowIndex] += regularizer;

        for (int pivot = 0; pivot < Taps; pivot++)
        {
            Complex divisor = matrix[pivot, pivot];
            for (int col = pivot; col <= Taps; col++)
                matrix[pivot, col] /= divisor;
            for (int r = 0; r < Taps; r++)
            {
                if (r == pivot)
                    continue;
                Complex factor = matrix[r, pivot];
                for (int col = pivot; col <= Taps; col++)
                    matrix[r, col] -= factor * matrix[pivot, col];
            }
        }

        var result = new Complex[Taps];
        for (int i = 0; i < Taps; i++)
            result[i] = matrix[i, Taps];
        return result;
    }

    private Complex Equalize(Complex[] input, Complex[] weights, double center)
    {
        Complex sum = default;
        for (int i = 0; i < weights.Length; i++)
            sum += weights[i] * Sample(input, center + (i - EqualizerRadius) * samplesPerSymbol / 2.0);
        return sum;
    }

    private (double Offset, Complex Gain) Track(Complex[] input, Complex[] weights, double center, double predicted)
    {
        double best = double.PositiveInfinity;
        var result = (Offset: predicted, Gain: Complex.One);
        Span<Complex> observed = stackalloc Complex[PilotCount];
        for (int candidate = -3; candidate <= 3; candidate++)
        {
            double shift = predicted + candidate * 0.25;
            Complex gain = default;
            for (int i = 0; i < PilotCount; i++)
            {
                observed[i] = Equalize(input, weights, center + shift + i * samplesPerSymbol);
                gain += observed[i] * Complex.Conjugate(Pilots[i]) / PilotCount;
            }

            double error = 0.004 * candidate * candidate;
            for (int i = 0; i < PilotCount; i++)
                error += Square(observed[i] - gain * Pilots[i]);
            if (error < best)
            {
                best = error;
                result = (shift, gain);
            }
        }

        return result;
    }

    private void ReadAxis(double value, Span<float> soft)
    {
        value = Math.Clamp(value, -3, 3);
        double spacing = Math.Abs(levels[0] - levels[1]);
        for (int bit = 0; bit < axisBits; bit++)
        {
            double zero = double.PositiveInfinity;
            double one = double.PositiveInfinity;
            for (int label = 0; label < levels.Length; label++)
            {
                double diff = value - levels[label];
                if ((label & (1 << (axisBits - bit - 1))) == 0)
                    zero = Math.Min(zero, diff * diff);
                else
                    one = Math.Min(one, diff * diff);
            }

            soft[bit] = (float)Math.Clamp((one - zero) / (spacing * spacing), -4, 4);
        }
    }
}
