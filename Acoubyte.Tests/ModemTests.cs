using Acoubyte.Modem;
using Xunit;

namespace Acoubyte.Tests;

public sealed class ModemTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(ModemProfile.Rescue)]
    public void CleanPcmRoundTripsWithLessThanFivePercentImpairment(byte profile)
    {
        var payload = new byte[ModemProfile.All[profile].PayloadBytes];
        new Random(34).NextBytes(payload);
        float[] audio = [..new float[713], ..AcousticModem.Encode(payload, profile), ..new float[319]];
        AcousticReceiver.Frame frame = Assert.Single(Decode(audio));
        Assert.Equal(payload, frame.Packet);
        Assert.Equal(profile, frame.Profile);
        Assert.InRange(frame.Impairment, 0, 0.05);
    }

    [Theory]
    [InlineData(-0.00042)]
    [InlineData(0.00042)]
    public void RescueDecodesWhereEightFskLosesSynchronization(double drift)
    {
        var payload = new byte[140];
        new Random(372).NextBytes(payload);
        static float[] Impair(float[] wave, double clockDrift) => VoiceChannel.Telephone(
            VoiceChannel.LowPass(wave, 1770), noise: 0.11, drift: clockDrift);

        Assert.DoesNotContain(Decode(Impair(AcousticModem.Encode(payload, 0), drift)), frame => frame.Packet is not null);
        AcousticReceiver.Frame result = Assert.Single(Decode(Impair(AcousticModem.Encode(payload, ModemProfile.Rescue), drift)),
            frame => frame.Packet is not null);
        Assert.Equal(ModemProfile.Rescue, result.Profile);
        Assert.Equal(payload, result.Packet);
    }

    [Theory]
    [InlineData(-0.00069)]
    [InlineData(0.00069)]
    public void RescueReceivesTheLastByteOfALongFrameWithClockDrift(double drift)
    {
        var payload = new byte[ModemProfile.MaxFrameBytes];
        new Random(291).NextBytes(payload);
        float[] wave = AcousticModem.Encode(payload, ModemProfile.Rescue);
        float[] received = VoiceChannel.Telephone(wave, noise: 0.035, drift: drift);

        Assert.Equal(payload, Assert.Single(Decode(received), frame => frame.Packet is not null).Packet);
    }

    [Fact]
    public void RecoversFromABurstOfInterferenceWithoutRetransmission()
    {
        var payload = new byte[210];
        new Random(3402).NextBytes(payload);
        float[] audio = AcousticModem.Encode(payload, 0);
        var random = new Random(102);
        for (int i = 12_000; i < 12_720; i++)
            audio[i] = 0.7f * (2 * random.NextSingle() - 1);

        AcousticReceiver.Frame frame = Assert.Single(Decode(audio));
        Assert.Equal(payload, frame.Packet);
        Assert.True(frame.CorrectedBits > 0);
    }

    [Fact]
    public void NarrowbandTelephoneWithEchoNoiseAndClockDrift()
    {
        var payload = new byte[420];
        new Random(1214).NextBytes(payload);
        float[] waveform = VoiceChannel.Telephone(AcousticModem.Encode(payload, 0), noise: 0.065, drift: -0.00028);
        AcousticReceiver.Frame frame = Assert.Single(Decode(waveform));
        Assert.Equal(payload, frame.Packet);
        Assert.InRange(frame.Impairment, 0.03, 0.8);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(16)]
    [InlineData(24)]
    [Trait("Audio", "FFmpeg")]
    public async Task LocalOpusVoipPipeCarriesRobustFrames(int bitrate)
    {
        var payload = new byte[120];
        new Random(683).NextBytes(payload);
        float[] wave = [..new float[250], ..AcousticModem.Encode(payload, 0), ..new float[3400]];
        float[] filtered = await VoiceChannel.OpusAsync(wave, bitrate, "voip");
        List<AcousticReceiver.Frame> frames = Decode(filtered);
        Assert.True(frames.Count == 1 && frames[0].Packet?.SequenceEqual(payload) == true, Describe(filtered, frames));
    }

    private static string Describe(float[] waveform, List<AcousticReceiver.Frame> frames)
    {
        if (frames.Count == 1)
            return $"Frame correction count {frames[0].CorrectedBits}, impairment {frames[0].Impairment:P2}";
        int width = FrequencyShift.SamplesPerSymbol;
        byte[] sync = AcousticModem.Sync.ToArray();
        var peaks = Enumerable.Range(400, 3300).Select(position => (Start: position,
            Scores: sync.Select((tone, i) => FrequencyShift.Coherence(waveform.AsSpan(position + i * width, width), tone)).ToArray()))
            .MaxBy(result => result.Scores.Average());
        return $"Best sync at {peaks.Start}, mean {peaks.Scores.Average():F3}, tones {string.Join(' ', peaks.Scores.Select(v => v.ToString("F2")))}";
    }

    internal static List<AcousticReceiver.Frame> Decode(float[] waveform)
    {
        var receiver = new AcousticReceiver();
        var frames = new List<AcousticReceiver.Frame>();
        receiver.Received += frames.Add;
        int position = 0;
        var random = new Random(320);
        while (position < waveform.Length)
        {
            int count = Math.Min(waveform.Length - position, random.Next(37, 469));
            receiver.Push(waveform.AsSpan(position, count));
            position += count;
        }

        return frames;
    }
}
