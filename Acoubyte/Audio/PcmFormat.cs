using System.Buffers.Binary;
using NAudio.Wave;

namespace Acoubyte.Audio;

internal sealed class PcmFormat
{
    private static readonly Guid FloatingSubFormat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");
    private readonly int sampleBytes;
    private readonly bool floating;

    public PcmFormat(WaveFormat format)
    {
        Format = format;
        var extended = format as WaveFormatExtensible;
        floating = format.Encoding == WaveFormatEncoding.IeeeFloat || extended?.SubFormat == FloatingSubFormat;
        bool integer = format.Encoding == WaveFormatEncoding.Pcm || extended?.SubFormat == PcmSubFormat;
        sampleBytes = format.BitsPerSample / 8;
        if ((!floating && !integer) || (floating && sampleBytes is not (4 or 8))
            || (integer && sampleBytes is < 1 or > 4) || format.BlockAlign < sampleBytes * format.Channels)
            throw new NotSupportedException($"音频设备使用了不支持的 PCM 格式（{format}）。");
    }

    public WaveFormat Format { get; }

    public float[] ReadMono(ReadOnlySpan<byte> data)
    {
        var result = new float[data.Length / Format.BlockAlign];
        for (int i = 0; i < result.Length; i++)
        {
            double sum = 0;
            for (int channel = 0; channel < Format.Channels; channel++)
            {
                ReadOnlySpan<byte> sample = data[(i * Format.BlockAlign + channel * sampleBytes)..];
                float value = ReadSample(sample);
                sum += float.IsFinite(value) ? Math.Clamp(value, -1, 1) : 0;
            }

            result[i] = (float)(sum / Format.Channels);
        }

        return result;
    }

    public void WriteMono(Span<byte> data, ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            Span<byte> frame = data.Slice(i * Format.BlockAlign, Format.BlockAlign);
            WriteSample(frame, Math.Clamp(samples[i], -1, 1));
            for (int channel = 1; channel < Format.Channels; channel++)
                frame[..sampleBytes].CopyTo(frame[(channel * sampleBytes)..]);
        }
    }

    public void Silence(Span<byte> data) => data.Fill(sampleBytes == 1 ? (byte)128 : (byte)0);

    private float ReadSample(ReadOnlySpan<byte> sample)
    {
        if (floating)
            return sampleBytes == 4 ? BinaryPrimitives.ReadSingleLittleEndian(sample) : (float)BinaryPrimitives.ReadDoubleLittleEndian(sample);
        return sampleBytes switch
        {
            1 => (sample[0] - 128) / 128f,
            2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
            3 => ((sample[2] << 24) | (sample[1] << 16) | (sample[0] << 8)) / 2147483648f,
            _ => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f,
        };
    }

    private void WriteSample(Span<byte> target, float value)
    {
        if (floating)
        {
            if (sampleBytes == 4)
                BinaryPrimitives.WriteSingleLittleEndian(target, value);
            else
                BinaryPrimitives.WriteDoubleLittleEndian(target, value);
            return;
        }

        int number = (int)Math.Round(value * (double)int.MaxValue);
        switch (sampleBytes)
        {
            case 1:
                target[0] = (byte)((number >> 24) + 128);
                break;
            case 2:
                BinaryPrimitives.WriteInt16LittleEndian(target, (short)(number >> 16));
                break;
            case 3:
                target[0] = (byte)(number >> 8);
                target[1] = (byte)(number >> 16);
                target[2] = (byte)(number >> 24);
                break;
            case 4:
                BinaryPrimitives.WriteInt32LittleEndian(target, number);
                break;
        }
    }
}
