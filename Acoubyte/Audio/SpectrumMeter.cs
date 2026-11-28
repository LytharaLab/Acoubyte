using System.Diagnostics;
using System.Numerics;

namespace Acoubyte.Audio;

public sealed class SpectrumMeter
{
    public const int WindowSize = 1024;
    private static readonly double[] Hann = Enumerable.Range(0, WindowSize)
        .Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (WindowSize - 1))).ToArray();

    private readonly float[] ring = new float[WindowSize];
    private readonly object gate = new();
    private int cursor;
    private long updated;

    public void Push(ReadOnlySpan<float> input)
    {
        input = input[Math.Max(0, input.Length - WindowSize)..];
        lock (gate)
        {
            for (int i = 0; i < input.Length; i++)
            {
                ring[cursor] = input[i];
                cursor = (cursor + 1) % WindowSize;
            }

            updated = Stopwatch.GetTimestamp();
        }
    }

    public double Read(Span<float> decibels)
    {
        if (decibels.Length != WindowSize / 2)
            throw new ArgumentException("Unexpected FFT buffer length.", nameof(decibels));

        Span<float> samples = stackalloc float[WindowSize];
        lock (gate)
        {
            if (updated == 0 || Stopwatch.GetElapsedTime(updated).TotalMilliseconds > 330)
            {
                decibels.Fill(-90);
                return -90;
            }

            ring.AsSpan(cursor).CopyTo(samples);
            ring.AsSpan(0, cursor).CopyTo(samples[(WindowSize - cursor)..]);
        }

        Span<Complex> bins = stackalloc Complex[WindowSize];
        double energy = 0;
        int index = 0;
        for (int i = 0; i < WindowSize; i++)
        {
            bins[index] = new Complex(samples[i] * Hann[i], 0);
            energy += samples[i] * samples[i];
            int bit = WindowSize >> 1;
            while (bit != 0 && (index & bit) != 0)
            {
                index ^= bit;
                bit >>= 1;
            }

            index |= bit;
        }

        for (int width = 2; width <= WindowSize; width *= 2)
        {
            Complex rotate = Complex.FromPolarCoordinates(1, -2 * Math.PI / width);
            for (int start = 0; start < WindowSize; start += width)
            {
                Complex phase = Complex.One;
                for (int i = start; i < start + width / 2; i++)
                {
                    int mirror = i + width / 2;
                    Complex difference = phase * bins[mirror];
                    bins[mirror] = bins[i] - difference;
                    bins[i] += difference;
                    phase *= rotate;
                }
            }
        }

        for (int i = 0; i < decibels.Length; i++)
            decibels[i] = (float)(20 * Math.Log10(Math.Max(0.00003162, bins[i].Magnitude * 4 / WindowSize)));
        return Math.Max(-90, 10 * Math.Log10(energy / WindowSize));
    }
}
