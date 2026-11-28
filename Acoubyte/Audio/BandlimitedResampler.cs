namespace Acoubyte.Audio;

internal sealed class BandlimitedResampler
{
    private const int Radius = 24;
    private const int Phases = 256;
    private readonly int inputRate;
    private readonly int outputRate;
    private readonly double ratio;
    private readonly float[][] kernels;
    private float[] buffer = new float[4096];
    private int length = Radius;
    private double position = Radius;

    public BandlimitedResampler(int inputRate, int outputRate)
    {
        this.inputRate = inputRate;
        this.outputRate = outputRate;
        ratio = (double)inputRate / outputRate;
        kernels = inputRate == outputRate ? [] : CreateKernels(Math.Min(1, 1 / ratio) * 0.92);
    }

    public float[] Push(ReadOnlySpan<float> input)
    {
        if (inputRate == outputRate)
            return input.ToArray();
        if (length + input.Length > buffer.Length)
            Array.Resize(ref buffer, Math.Max(length + input.Length, buffer.Length * 2));
        input.CopyTo(buffer.AsSpan(length));
        length += input.Length;
        int possible = Math.Max(0, (int)Math.Ceiling((length - Radius - position) / ratio));
        var result = new float[possible];
        for (int i = 0; i < result.Length; i++)
        {
            int index = (int)position;
            int phase = Math.Clamp((int)((position - index) * Phases), 0, Phases - 1);
            float[] kernel = kernels[phase];
            float sample = 0;
            for (int tap = 0; tap < kernel.Length; tap++)
                sample += kernel[tap] * buffer[index - Radius + 1 + tap];
            result[i] = sample;
            position += ratio;
        }

        int discard = Math.Clamp((int)position - Radius, 0, length);
        buffer.AsSpan(discard, length - discard).CopyTo(buffer);
        length -= discard;
        position -= discard;
        return result;
    }

    public static float[] Convert(ReadOnlySpan<float> source, int inputRate, int outputRate)
    {
        if (inputRate == outputRate)
            return source.ToArray();
        var resampler = new BandlimitedResampler(inputRate, outputRate);
        var padded = new float[source.Length + Radius];
        source.CopyTo(padded);
        return resampler.Push(padded);
    }

    private static float[][] CreateKernels(double cutoff)
    {
        var table = new float[Phases][];
        for (int phase = 0; phase < table.Length; phase++)
        {
            table[phase] = new float[2 * Radius];
            double sum = 0;
            for (int tap = 0; tap < table[phase].Length; tap++)
            {
                double x = tap - Radius + 1 - (double)phase / Phases;
                double window = 0.42 + 0.5 * Math.Cos(Math.PI * x / Radius) + 0.08 * Math.Cos(2 * Math.PI * x / Radius);
                double sinc = Math.Abs(x) < 1e-9 ? cutoff : Math.Sin(Math.PI * cutoff * x) / (Math.PI * x);
                table[phase][tap] = (float)(window * sinc);
                sum += table[phase][tap];
            }

            for (int tap = 0; tap < table[phase].Length; tap++)
                table[phase][tap] /= (float)sum;
        }

        return table;
    }
}
