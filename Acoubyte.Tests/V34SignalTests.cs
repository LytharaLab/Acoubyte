using Acoubyte.Modem;
using Xunit;

namespace Acoubyte.Tests;

public sealed class V34SignalTests
{
    [Fact]
    public void AnswerToneIsDetectedAndANonModulatedToneIsRejected()
    {
        byte[] payload = [1, 9, 42, 19, 11];
        var format = new FrameFormat(0, FrameFormat.Signal.AnswerTone);
        float[] samples = AcousticModem.Encode(payload, format);
        AcousticReceiver.Frame frame = Assert.Single(ModemTests.Decode(samples));
        Assert.Equal(payload, frame.Packet);
        Assert.True(frame.DetectedAnswer);

        for (int i = 0; i < V34Signals.AnswerLength; i++)
            samples[i] = 0.42f * (float)Math.Sin(2 * Math.PI * 2100 * i / ModemProfile.SampleRate);
        frame = Assert.Single(ModemTests.Decode(samples));
        Assert.Equal(payload, frame.Packet);
        Assert.False(frame.DetectedAnswer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MeasuresL1L2AndDecodesDirectionalDifferentialInfo(bool answerer)
    {
        var format = new FrameFormat(0, answerer ? FrameFormat.Signal.AnswerLine : FrameFormat.Signal.CallerLine,
            Differential: true);
        var payload = new byte[59];
        new Random(1200).NextBytes(payload);
        float[] wave = AcousticModem.Encode(payload, format);
        AcousticReceiver.Frame frame = Assert.Single(ModemTests.Decode(wave));
        Assert.Equal(payload, frame.Packet);
        Assert.True(frame.Format.Differential);
        Assert.True(frame.MeasuredLine);
        Assert.Equal(V34Signals.Wide, frame.LinePlan);
        Assert.InRange(frame.Impairment, 0, 0.05);
    }

    [Fact]
    public void L1L2PrefersTheLowV34CarrierWhenUpperVoiceBandIsLost()
    {
        float[] lowPassed = VoiceChannel.LowPass(V34Signals.Wave(FrameFormat.Signal.CallerLine), 2650);
        var result = V34Signals.MeasureLine(lowPassed, answerer: false);
        Assert.True(result.Measured);
        Assert.Equal(V34Signals.Low2400, result.Plan);
        Assert.False(V34Signals.MeasureLine(lowPassed, answerer: true).Measured);
    }

    [Theory]
    [InlineData(2, (int)FrameFormat.Signal.CallerTraining, true)]
    [InlineData(4, (int)FrameFormat.Signal.AnswerTraining, false)]
    [InlineData(5, (int)FrameFormat.Signal.CallerTraining, false)]
    [InlineData(6, (int)FrameFormat.Signal.AnswerTraining, true)]
    [InlineData(6, (int)FrameFormat.Signal.Data, false)]
    public void StandardTrainingAndCompactBurstsDecodeCleanly(byte profile, int kind, bool alternate)
    {
        var format = new FrameFormat(profile, (FrameFormat.Signal)kind, alternate);
        var payload = new byte[1120];
        new Random(814).NextBytes(payload);
        AcousticReceiver.Frame frame = Assert.Single(ModemTests.Decode(AcousticModem.Encode(payload, format)));
        Assert.Equal(payload, frame.Packet);
        Assert.Equal(format, frame.Format);
        Assert.InRange(frame.Impairment, 0, ModemProfile.All[profile].TrainingLimit);
    }
}
