using Acoubyte.Modem;
using Xunit;

namespace Acoubyte.Tests;

public sealed class ToneFramingTests
{
    [Fact]
    public void FixedToneControlAndQamFramesCanShareAStreamingReceiverWithLegacyFrames()
    {
        var control = new FrameFormat(0, FixedTone: true);
        var answer = new FrameFormat(0, FrameFormat.Signal.AnswerTone, FixedTone: true);
        var data = new FrameFormat(6, FrameFormat.Signal.Data, FixedTone: true);
        var legacy = new FrameFormat(0);
        byte[] packet = Sample(117);
        float[] waveform = [.. new float[811], .. AcousticModem.Encode(packet, control), .. AcousticModem.Encode(packet, legacy),
            .. AcousticModem.Encode(packet, answer), .. AcousticModem.Encode(packet, data)];
        List<AcousticReceiver.Frame> frames = ModemTests.Decode(waveform);
        Assert.Equal(new[] { control, legacy, answer, data }, frames.Select(frame => frame.Format));
        Assert.All(frames, frame =>
        {
            Assert.Equal(packet, frame.Packet);
            Assert.InRange(frame.Impairment, 0, 0.05);
        });
        Assert.True(frames[2].DetectedAnswer);

        var lead = waveform.AsSpan(811 + 240 + 120, 60);
        Assert.InRange(FrequencyShift.Coherence(lead, 2), 0.99f, 1f);
        Assert.InRange(FrequencyShift.Coherence(lead, 4), 0.0f, 0.01f);
    }

    [Fact]
    public void FixedToneControlDecodesOverG711WithNoiseEchoAndSkew()
    {
        byte[] packet = Sample(59);
        var format = new FrameFormat(0, FixedTone: true);
        float[] wave = VoiceChannel.Telephone(AcousticModem.Encode(packet, format), noise: 0.045, drift: -0.00028);
        var frame = Assert.Single(ModemTests.Decode(wave));
        Assert.Equal(packet, frame.Packet);
        Assert.True(frame.Format.FixedTone);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [Trait("Audio", "FFmpeg")]
    public async Task FixedToneControlDecodesOverAContinuousOpusVoicePipe(int bitrate)
    {
        var format = new FrameFormat(0, FixedTone: true);
        byte[] call = Sample(18);
        byte[] key = Sample(52);
        float[] waveform = [.. new float[250], .. AcousticModem.Encode(call, format), .. new float[1200],
            .. AcousticModem.Encode(key, format), .. new float[3500]];
        List<AcousticReceiver.Frame> frames = ModemTests.Decode(await VoiceChannel.OpusAsync(waveform, bitrate, "voip"));
        Assert.Equal(2, frames.Count);
        Assert.Equal(call, frames[0].Packet);
        Assert.Equal(key, frames[1].Packet);
        Assert.All(frames, frame => Assert.True(frame.Format.FixedTone));
    }

    private static byte[] Sample(int length)
    {
        var bytes = new byte[length];
        new Random(1212).NextBytes(bytes);
        return bytes;
    }
}
