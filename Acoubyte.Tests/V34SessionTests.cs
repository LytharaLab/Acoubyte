using System.Collections.Concurrent;
using Acoubyte.Modem;
using Acoubyte.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace Acoubyte.Tests;

public sealed class V34SessionTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ThreeFrameTurnsRaiseGoodputOnTheSameCleanPcmPipe()
    {
        Run legacy = await ExchangeAsync(true, true);
        Run bursts = await ExchangeAsync(true, true, burst: true);
        Assert.Equal(6, legacy.Sender.TransmitProfile);
        Assert.Equal(6, bursts.Sender.TransmitProfile);
        Assert.False(legacy.Sender.BurstMode);
        Assert.True(bursts.Sender.BurstMode);
        Assert.False(bursts.Sender.FullDuplex);
        Assert.True(bursts.BitsPerSecond > 1.15 * legacy.BitsPerSecond,
            $"Single-frame {legacy.BitsPerSecond:F0}, three-frame {bursts.BitsPerSecond:F0} bit/s");
        output.WriteLine($"Same clean PCM with turn guards: {legacy.BitsPerSecond:F0} → {bursts.BitsPerSecond:F0} bit/s");
    }

    [Fact]
    public async Task FasterModeImprovesMeasuredPayloadGoodputOnSamePcmPipe()
    {
        Run legacy = await ExchangeAsync(false, false);
        Run modern = await ExchangeAsync(true, true);
        Assert.Equal(4, legacy.Sender.TransmitProfile);
        Assert.Equal(6, modern.Sender.TransmitProfile);
        Assert.Equal(6, modern.Sender.ReceiveProfile);
        Assert.InRange(modern.Sender.Impairment!.Value, 0, 0.05);
        Assert.InRange(modern.Receiver.Impairment!.Value, 0, 0.05);
        Assert.Equal(0, modern.Sender.Retries);
        Assert.True(modern.BitsPerSecond > 1.12 * legacy.BitsPerSecond,
            $"Legacy {legacy.BitsPerSecond:F0} bit/s, V.34 {modern.BitsPerSecond:F0} bit/s");
        output.WriteLine($"Payload over captured waveform airtime + turn guards: {legacy.BitsPerSecond:F0} → {modern.BitsPerSecond:F0} bit/s");
        output.WriteLine($"Clean PCM residual on V.34 link: {modern.Sender.Impairment:P3} / {modern.Receiver.Impairment:P3}");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task APreviousPeerStillConnectsAndDeliversText(bool callerSupport, bool listenerSupport)
    {
        Run link = await ExchangeAsync(callerSupport, listenerSupport);
        Assert.Equal(4, link.Sender.TransmitProfile);
        Assert.Equal(4, link.Sender.ReceiveProfile);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(0)]
    public async Task StartupUsesFixedTonesAndReservesFskForTheNegotiatedDataFallback(byte ceiling)
    {
        var bursts = new ConcurrentQueue<(Wire.Kind Kind, FrameFormat Format)>();
        float[] Capture(ReadOnlyMemory<float> source)
        {
            AcousticReceiver.Frame frame = Assert.Single(ModemTests.Decode(source.ToArray()));
            bursts.Enqueue(((Wire.Kind)(frame.Packet![0] & 0x7f), frame.Format));
            return source.ToArray();
        }

        Run link = await ExchangeAsync(true, true, Capture, ceiling, messageCount: 2, reversePath: Capture);
        (Wire.Kind Kind, FrameFormat Format)[] sent = bursts.ToArray();
        Assert.Equal(Wire.Kind.Call, sent[0].Kind);
        Assert.Contains(sent, burst => burst.Format.SignalKind == FrameFormat.Signal.AnswerTone);
        Assert.Contains(sent, burst => burst.Format.SignalKind == FrameFormat.Signal.CallerLine);
        Assert.Contains(sent, burst => burst.Kind == Wire.Kind.Ready);
        Assert.All(sent.Where(burst => burst.Kind < Wire.Kind.Poll), burst => Assert.True(burst.Format.FixedTone, burst.Kind.ToString()));
        Assert.All(sent.Where(burst => burst.Kind is Wire.Kind.Poll or Wire.Kind.Reply),
            burst => Assert.Equal(ceiling != 0, burst.Format.FixedTone));
        Assert.Equal(ceiling, link.Sender.TransmitProfile);
    }

    [Fact]
    public async Task CallerFallsBackToThePreviousV34DialerAfterUnansweredToneCalls()
    {
        var calls = new ConcurrentQueue<bool>();
        float[] Capture(ReadOnlyMemory<float> source)
        {
            AcousticReceiver.Frame frame = Assert.Single(ModemTests.Decode(source.ToArray()));
            if (frame.Packet![0] == (byte)Wire.Kind.Call)
                calls.Enqueue(frame.Format.FixedTone);
            return source.ToArray();
        }

        Run link = await ExchangeAsync(true, true, Capture, ceiling: 4, messageCount: 2, listenerFixedTone: false);
        Assert.Equal(4, link.Sender.TransmitProfile);
        Assert.Equal(new[] { true, true, false, false }, calls.ToArray());
    }

    [Fact]
    public async Task LowerCarrierIsNegotiatedOnAClippedUpperVoiceBand()
    {
        static float[] Cut(ReadOnlyMemory<float> source) => VoiceChannel.LowPass(source.Span, 2600);
        Run previous = await ExchangeAsync(false, false, Cut, messageCount: 35);
        Run current = await ExchangeAsync(true, true, Cut, messageCount: 35);
        Assert.Equal(1600, current.Sender.TransmitCarrierHz);
        Assert.Equal(1800, current.Sender.ReceiveCarrierHz);
        Assert.True(current.Sender.TransmitProfile > previous.Sender.TransmitProfile
            || current.Receiver.Impairment < previous.Receiver.Impairment,
            $"Previous {previous.Sender.TransmitProfile} at {previous.Receiver.Impairment:P2}; current {current.Sender.TransmitProfile} at {current.Receiver.Impairment:P2}");
        output.WriteLine($"2600 Hz cutoff: mode {previous.Sender.TransmitProfile} ({previous.Sender.TransmitCarrierHz} Hz) → {current.Sender.TransmitProfile} ({current.Sender.TransmitCarrierHz} Hz)");
        output.WriteLine($"Receiver error power {previous.Receiver.Impairment:P2} → {current.Receiver.Impairment:P2}, goodput {previous.BitsPerSecond:F0} → {current.BitsPerSecond:F0} bit/s");
    }

    [Fact]
    public async Task RepeatsFskWhenTheVoicePipeDropsPhaseSensitiveControl()
    {
        int dropped = 0;
        int measured = 0;
        float[]? Filter(ReadOnlyMemory<float> source)
        {
            AcousticReceiver.Frame frame = Assert.Single(ModemTests.Decode(source.ToArray()));
            if (frame.Format.Differential)
            {
                Interlocked.Increment(ref dropped);
                return null;
            }

            if (frame.MeasuredLine)
                Interlocked.Increment(ref measured);
            return source.ToArray();
        }

        Run link = await ExchangeAsync(true, true, Filter, ceiling: 1, messageCount: 2);
        Assert.True(link.Sender.Retries >= 1);
        Assert.Equal(1, dropped);
        Assert.Equal(1, measured);
    }

    [Fact]
    public async Task LostReportIsReplayedWithoutRepeatingTheReverseTrainingSweep()
    {
        int probes = 0;
        int reports = 0;
        float[]? DropFirstReport(ReadOnlyMemory<float> source)
        {
            AcousticReceiver.Frame decoded = Assert.Single(ModemTests.Decode(source.ToArray()));
            var kind = (Wire.Kind)(decoded.Packet![0] & 0x7f);
            if (kind == Wire.Kind.Probe)
                Interlocked.Increment(ref probes);
            if (kind == Wire.Kind.Report && Interlocked.Increment(ref reports) == 1)
                return null;
            return source.ToArray();
        }

        Run link = await ExchangeAsync(true, true, reversePath: DropFirstReport, ceiling: 2, messageCount: 3);
        Assert.Equal(2, probes);
        Assert.Equal(2, reports);
        Assert.Equal(2, link.Sender.ReceiveProfile);
        Assert.Equal(1, link.Sender.Retries);
    }

    private static async Task<Run> ExchangeAsync(bool newCaller, bool newAnswerer, Func<ReadOnlyMemory<float>, float[]?>? path = null,
        byte ceiling = 6, int messageCount = 190, Func<ReadOnlyMemory<float>, float[]?>? reversePath = null,
        bool listenerFixedTone = true, bool burst = false)
    {
        var clock = new SimulatedAudio.Clock(11);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        if (path is not null)
            wireA.Path = path;
        if (reversePath is not null)
            wireB.Path = reversePath;
        wireA.Connect(wireB);
        wireB.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock, newCaller, supportCancellation: newCaller, supportBurst: burst);
        await using var b = new AcousticSession(wireB, storeB, clock, newAnswerer, listenerFixedTone,
            supportCancellation: newAnswerer, supportBurst: burst);
        var received = new TaskCompletionSource<MessageStore.TextMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.MessageChanged += (message, state) =>
        {
            if (state == "已接收")
                received.TrySetResult(message);
        };
        a.MessageChanged += (_, state) =>
        {
            if (state == "已送达")
                delivered.TrySetResult();
        };

        await b.SetListeningAsync(true, "", ceiling);
        await a.DialAsync("", "", ceiling);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        while (!(a.Status.Connected && b.Status.Connected) && !timeout.IsCancellationRequested)
            await Task.Delay(20);
        Assert.True(a.Status.Connected && b.Status.Connected, $"Caller {a.Status}; answerer {b.Status}");

        string text = string.Concat(Enumerable.Repeat("The V.34 training measures both directions 音频带宽 🎧\n", messageCount));
        MessageStore.TextMessage message = await storeA.FromTextAsync(text);
        long firstSamples = wireA.AirSamples + wireB.AirSamples;
        int firstBursts = wireA.Bursts + wireB.Bursts;
        await a.QueueAsync(message);
        await Task.WhenAll(delivered.Task, received.Task).WaitAsync(timeout.Token);
        long samples = wireA.AirSamples + wireB.AirSamples - firstSamples;
        int bursts = wireA.Bursts + wireB.Bursts - firstBursts;
        double duration = (double)samples / ModemProfile.SampleRate + 0.160 * bursts;
        Assert.Equal(text, await File.ReadAllTextAsync((await received.Task).Path));
        return new Run(a.Status, b.Status, message.ByteCount * 8 / duration);
    }

    private sealed record Run(LinkStatus Sender, LinkStatus Receiver, double BitsPerSecond);
}
