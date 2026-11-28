using System.Diagnostics;
using System.Runtime.InteropServices;
using Acoubyte.Audio;
using Acoubyte.Modem;
using NAudio.Codecs;

namespace Acoubyte.Tests;

internal static class VoiceChannel
{
    private const int Rate = ModemProfile.SampleRate;
    private const int Radius = 40;
    private static readonly double[] Filter = Enumerable.Range(-Radius, Radius * 2 + 1).Select(i =>
    {
        double low = 2 * Math.PI * 300 / Rate;
        double high = 2 * Math.PI * 3400 / Rate;
        return 0.5 * (1 + Math.Cos(Math.PI * i / Radius))
            * (i == 0 ? (high - low) / Math.PI : (Math.Sin(high * i) - Math.Sin(low * i)) / (Math.PI * i));
    }).ToArray();

    public static float[] Telephone(ReadOnlySpan<float> source, int seed = 340, double noise = 0.018, double drift = 0.00023)
    {
        var filtered = new float[source.Length + 2 * Radius];
        for (int i = 0; i < source.Length; i++)
        for (int tap = 0; tap < Filter.Length; tap++)
            filtered[i + tap] += source[i] * (float)Filter[tap];

        float[] limited = BandlimitedResampler.Convert(filtered, Rate, 8000);
        var random = new Random(seed);
        for (int i = 0; i < limited.Length; i++)
        {
            double echo = i >= 49 ? filtered[(int)((i - 49) * 1.5)] * 0.095 : 0;
            double interference = (random.NextDouble() - random.NextDouble()) * noise * 2;
            int sample = (int)((0.82 * limited[i] + echo + interference) * 32767);
            limited[i] = MuLawDecoder.MuLawToLinearSample(MuLawEncoder.LinearToMuLawSample((short)Math.Clamp(sample,
                short.MinValue, short.MaxValue))) / 32768f;
        }

        float[] up = BandlimitedResampler.Convert(limited, 8000, Rate);
        var result = new float[(int)(up.Length * (1 + drift)) + 150];
        for (int i = 52; i < result.Length; i++)
        {
            double position = (i - 52) / (1 + drift);
            int index = (int)position;
            if (index >= up.Length - 1)
                break;
            result[i] = up[index] + (up[index + 1] - up[index]) * (float)(position - index);
        }

        return result;
    }

    public static async Task<float[]> OpusAsync(float[] source, int bitrate, string application)
    {
        byte[] raw = MemoryMarshal.AsBytes(source.AsSpan()).ToArray();
        byte[] compressed = await FfmpegAsync(raw,
            "-f", "f32le", "-ar", "12000", "-ac", "1", "-i", "pipe:0", "-af", "highpass=f=300,lowpass=f=3400",
            "-ar", "16000", "-c:a", "libopus", "-b:a", $"{bitrate}k", "-application", application, "-vbr", "off", "-f", "ogg", "pipe:1");
        byte[] decoded = await FfmpegAsync(compressed, "-f", "ogg", "-i", "pipe:0", "-ar", "12000", "-f", "f32le", "pipe:1");
        return MemoryMarshal.Cast<byte, float>(decoded).ToArray();
    }

    public static float[] LowPass(ReadOnlySpan<float> source, int cutoff)
    {
        const int Taps = 66;
        double angle = 2 * Math.PI * cutoff / Rate;
        var kernel = new float[Taps * 2 + 1];
        for (int tap = -Taps; tap <= Taps; tap++)
        {
            double window = 0.5 * (1 + Math.Cos(Math.PI * tap / Taps));
            kernel[tap + Taps] = (float)(window * (tap == 0 ? angle : Math.Sin(angle * tap) / tap) / Math.PI);
        }

        var result = new float[source.Length];
        for (int i = 0; i < result.Length; i++)
        for (int tap = Math.Max(-Taps, -i); tap <= Math.Min(Taps, source.Length - 1 - i); tap++)
            result[i] += kernel[tap + Taps] * source[i + tap];
        return result;
    }

    private static async Task<byte[]> FfmpegAsync(byte[] input, params string[] arguments)
    {
        var options = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        options.ArgumentList.Add("-hide_banner");
        options.ArgumentList.Add("-loglevel");
        options.ArgumentList.Add("error");
        foreach (string argument in arguments)
            options.ArgumentList.Add(argument);
        using var ffmpeg = Process.Start(options) ?? throw new IOException("FFmpeg did not start.");
        using var output = new MemoryStream();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task read = ffmpeg.StandardOutput.BaseStream.CopyToAsync(output, limit.Token);
        Task<string> errors = ffmpeg.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            await ffmpeg.StandardInput.BaseStream.WriteAsync(input, limit.Token);
            ffmpeg.StandardInput.Close();
            await Task.WhenAll(read, ffmpeg.WaitForExitAsync(limit.Token));
            if (ffmpeg.ExitCode != 0)
                throw new IOException(await errors);
            return output.ToArray();
        }
        finally
        {
            if (!ffmpeg.HasExited)
                ffmpeg.Kill(entireProcessTree: true);
        }
    }
}
