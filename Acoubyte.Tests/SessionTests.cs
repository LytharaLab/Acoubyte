using System.Collections.Concurrent;
using System.Text;
using Acoubyte.Modem;
using Acoubyte.Protocol;
using Xunit;
using Xunit.Abstractions;
using Phase = Acoubyte.Protocol.LinkStatus.Phase;

namespace Acoubyte.Tests;

public sealed class SessionTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransferCancellationNegotiatesInBothDirectionsAndKeepsTheLinkOpen(bool callerSends)
    {
        var clock = new SimulatedAudio.Clock(8);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        wireA.Connect(wireB);
        wireB.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock, supportV34: false);
        await using var b = new AcousticSession(wireB, storeB, clock, supportV34: false);
        var sender = callerSends ? a : b;
        var received = Watch(callerSends ? b : a);
        var sent = Watch(sender);
        var store = callerSends ? storeA : storeB;

        await b.SetListeningAsync(true, "", 0);
        await a.DialAsync("", "", 0);
        await Until(() => a.Status.Connected && b.Status.Connected, a, b);
        var longMessage = await store.FromTextAsync(new string('a', 8192));
        var next = await store.FromTextAsync("继续发送");
        await sender.QueueAsync(longMessage);
        await sender.QueueAsync(next);
        await Until(() => sender.Status.SendProgress is { CanCancel: true, ConfirmedBytes: > 0 }, a, b);
        await sender.CancelSendAsync(longMessage.Id);
        await Until(() => sender.Status.SendProgress is { State: MessageSendState.Delivered } progress
            && progress.MessageId == next.Id, a, b);
        Assert.Contains(sent, message => message.Message.Id == longMessage.Id && message.State == "已终止");
        Assert.Equal(next.Preview, Assert.Single(received).Message.Preview);
        Assert.True(a.Status.Connected && b.Status.Connected);
    }

    [Fact]
    public async Task CleanPcmNegotiatesFastestModeAndClosesAfterBothLongMessagesAreDelivered()
    {
        var clock = new SimulatedAudio.Clock(10);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        wireA.Connect(wireB, wireA);
        wireB.Connect(wireA, wireB);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock);
        await using var b = new AcousticSession(wireB, storeB, clock);
        var seenA = Watch(a);
        var seenB = Watch(b);

        await b.SetListeningAsync(true, "水下-关联系统-472", 4);
        await a.DialAsync("", "水下-关联系统-472", 4);
        await Until(() => a.Status.Connected && b.Status.Connected, a, b);
        Assert.Equal(a.Status.Fingerprint, b.Status.Fingerprint);
        Assert.True(a.Status.PasswordAuthenticated && b.Status.PasswordAuthenticated);
        Assert.Equal(4, a.Status.TransmitProfile);
        Assert.Equal(4, a.Status.ReceiveProfile);
        Assert.InRange(a.Status.Impairment!.Value, 0, 0.05);
        Assert.InRange(b.Status.Impairment!.Value, 0, 0.05);
        output.WriteLine($"Clean link impairment A {a.Status.Impairment:P3}, B {b.Status.Impairment:P3}");

        string forward = string.Concat(Enumerable.Repeat("窄带传输 🌊\r\n波形与文本 Acoubyte", 260));
        string back = string.Concat(Enumerable.Repeat("对端返回 🎧\n\nASCII 日本語", 160));
        MessageStore.TextMessage outA = await storeA.FromTextAsync(forward);
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(back));
        MessageStore.TextMessage outB = await storeB.FromFileAsync(source);
        await a.QueueAsync(outA);
        await b.QueueAsync(outB);

        int dropOnce = 1;
        wireB.Path = wave => Kind(wave) is Wire.Kind.Reply or Wire.Kind.ReplyPart
            && Interlocked.Exchange(ref dropOnce, 0) == 1 ? null : wave.ToArray();
        await b.CloseAsync();
        await Until(() => !a.Status.Busy && b.Status.State == Phase.Listening, a, b, 22);
        Assert.Equal("双方已确认关闭", a.Status.Detail);
        Assert.Equal("双方已确认关闭", b.Status.Detail);
        Assert.Equal(forward, await File.ReadAllTextAsync(Assert.Single(seenB.Where(item => item.State == "已接收")).Message.Path));
        Assert.Equal(back, await File.ReadAllTextAsync(Assert.Single(seenA.Where(item => item.State == "已接收")).Message.Path));
        Assert.Contains(seenA, item => item.Message.Id == outA.Id && item.State == "已送达");
        Assert.Contains(seenB, item => item.Message.Id == outB.Id && item.State == "已送达");
        Assert.True(outA.Truncated);
        Assert.Equal(0, dropOnce);
    }

    [Fact]
    public async Task TelephonePipeNegotiatesIndependentlyAndStillTransportsUtf8()
    {
        var clock = new SimulatedAudio.Clock(9);
        await using var wireA = new SimulatedAudio(clock)
        {
            Path = wave => VoiceChannel.Telephone(wave.Span, noise: 0.041, drift: -0.00021),
        };
        await using var wireB = new SimulatedAudio(clock);
        wireA.Connect(wireB);
        wireB.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock);
        await using var b = new AcousticSession(wireB, storeB, clock);
        var seen = Watch(b);
        await b.SetListeningAsync(true, "", 4);
        await a.DialAsync("", "", 4);
        await Until(() => a.Status.Connected && b.Status.Connected, a, b);
        Assert.Equal(4, a.Status.ReceiveProfile);
        Assert.True(a.Status.TransmitProfile < a.Status.ReceiveProfile);
        Assert.Equal(a.Status.TransmitProfile, b.Status.ReceiveProfile);
        output.WriteLine($"Telephone: TX {ModemProfile.All[a.Status.TransmitProfile].Name}, RX {ModemProfile.All[a.Status.ReceiveProfile].Name}");

        string text = string.Concat(Enumerable.Repeat("三百到三千四百赫兹；回声、噪声和时钟偏差。\n", 9));
        await a.QueueAsync(await storeA.FromTextAsync(text));
        await Until(() => seen.Any(message => message.State == "已接收"), a, b);
        string decoded = await File.ReadAllTextAsync(Assert.Single(seen).Message.Path);
        Assert.Equal(text, decoded);
        Assert.NotNull(b.Status.Impairment);
        Assert.True(b.Status.Impairment > a.Status.Impairment);
        output.WriteLine($"Telephone impairment {b.Status.Impairment:P2}, payload goodput {b.Status.ReceiveBitsPerSecond:F1} bit/s");
    }

    [Theory]
    [InlineData(12)]
    [InlineData(16)]
    [Trait("Audio", "FFmpeg")]
    public async Task OpusVoiceCodecCarriesDiscoveryNegotiationTextAndGracefulRelease(int bitrate)
    {
        Task<float[]> Compress(float[] burst) => VoiceChannel.OpusAsync([..burst, ..new float[480]], bitrate, "voip");
        var sentCalls = new ConcurrentQueue<bool>();
        float[] InspectCall(ReadOnlyMemory<float> wave)
        {
            AcousticReceiver.Frame frame = Assert.Single(ModemTests.Decode(wave.ToArray()));
            if (frame.Packet![0] == (byte)Wire.Kind.Call)
                sentCalls.Enqueue(frame.Format.FixedTone);
            return wave.ToArray();
        }

        var clock = new SimulatedAudio.Clock(5);
        await using var wireA = new SimulatedAudio(clock) { Codec = Compress, Path = InspectCall };
        await using var wireB = new SimulatedAudio(clock) { Codec = Compress };
        wireA.Connect(wireB);
        wireB.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock);
        await using var b = new AcousticSession(wireB, storeB, clock);
        var seenA = Watch(a);
        var seenB = Watch(b);
        await b.SetListeningAsync(true, "", 1);
        await a.DialAsync("", "", 1);
        await Until(() => a.Status.Connected && b.Status.Connected, a, b, 24);
        Assert.True(sentCalls.TryPeek(out bool first) && first);
        output.WriteLine($"Opus {bitrate} kb/s discovery: {string.Join(", ", sentCalls.Select(tone => tone ? "tones" : "8-FSK"))}");

        await a.QueueAsync(await storeA.FromTextAsync("Opus 双向声音管道 🌐"));
        await b.QueueAsync(await storeB.FromTextAsync("音频回执 12345"));
        await a.CloseAsync();
        await Until(() => !a.Status.Busy && b.Status.State == Phase.Listening, a, b, 24);
        Assert.Equal("双方已确认关闭", a.Status.Detail);
        Assert.Equal("音频回执 12345", Assert.Single(seenA.Where(message => message.State == "已接收")).Message.Preview);
        Assert.Equal("Opus 双向声音管道 🌐", Assert.Single(seenB.Where(message => message.State == "已接收")).Message.Preview);
        Assert.Contains(seenA, item => item.State == "已送达");
        Assert.Contains(seenB, item => item.State == "已送达");
    }

    [Fact]
    public async Task DropsToRobustModeWhenOnlyTheLowRateWaveformGetsThrough()
    {
        var clock = new SimulatedAudio.Clock(15);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        wireA.Connect(wireB);
        wireB.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock);
        await using var b = new AcousticSession(wireB, storeB, clock);
        var seen = Watch(b);
        await b.SetListeningAsync(true, "", 4);
        await a.DialAsync("", "", 4);
        await Until(() => a.Status.Connected && b.Status.Connected, a, b);
        Assert.True(a.Status.TransmitProfile == 4, $"Caller {a.Status}; answerer {b.Status}");
        wireA.Path = wave => ModemTests.Decode(wave.ToArray()).Single().Profile == 0 ? wave.ToArray() : null;
        wireB.Path = wireA.Path;
        const string Text = "Carrier loss with a pending ARQ frame 载波恢复";
        await a.QueueAsync(await storeA.FromTextAsync(Text));
        await Until(() => seen.Any(message => message.State == "已接收"), a, b);
        Assert.Equal(Text, Assert.Single(seen).Message.Preview);
        Assert.Equal(0, a.Status.TransmitProfile);
        Assert.True(a.Status.Retries >= 2);
    }

    [Fact]
    public async Task RejectsAnIncorrectConnectionPassword()
    {
        var clock = new SimulatedAudio.Clock(8);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        wireA.Connect(wireB);
        wireB.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock);
        await using var b = new AcousticSession(wireB, storeB, clock);
        await b.SetListeningAsync(true, "cyclic-audio", 0);
        await a.DialAsync("", "incorrect", 0);
        await Until(() => a.Status.Error is not null && b.Status.Error is not null, a, b);
        Assert.Contains("口令不匹配", a.Status.Error);
        Assert.Contains("口令未通过", b.Status.Error);
        Assert.False(a.Status.Connected || b.Status.Connected);
    }

    [Fact]
    public async Task BroadcastWithTwoRespondersAbortsBeforeEstablishment()
    {
        var clock = new SimulatedAudio.Clock(10);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        await using var wireC = new SimulatedAudio(clock);
        wireA.Connect(wireB, wireC);
        wireB.Connect(wireA);
        wireC.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        using var storeC = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock);
        await using var b = new AcousticSession(wireB, storeB, clock);
        await using var c = new AcousticSession(wireC, storeC, clock);
        await b.SetListeningAsync(true, "", 4);
        await c.SetListeningAsync(true, "", 4);
        await a.DialAsync("", "", 4);
        await Until(() => !a.Status.Busy && a.Status.Error is not null, a, b);
        Assert.Contains("检测到多个通信目标", a.Status.Error);
        Assert.False(a.Status.Connected || b.Status.Connected || c.Status.Connected);
    }

    [Fact]
    public async Task ADeviceFaultStopsListeningAndReportsTheCause()
    {
        var clock = new SimulatedAudio.Clock(10);
        await using var wire = new SimulatedAudio(clock);
        using var store = new MessageStore();
        await using var modem = new AcousticSession(wire, store, clock);
        await modem.SetListeningAsync(true, "", 4);
        wire.ReportFault(new IOException("测试设备已断开"));
        await Until(() => modem.Status.State == Phase.Idle && modem.Status.Error is not null, modem, modem);
        Assert.Contains("测试设备已断开", modem.Status.Error);
    }

    private static ConcurrentQueue<(MessageStore.TextMessage Message, string State)> Watch(AcousticSession modem)
    {
        var messages = new ConcurrentQueue<(MessageStore.TextMessage Message, string State)>();
        modem.MessageChanged += (message, state) => messages.Enqueue((message, state));
        return messages;
    }

    private static Wire.Kind Kind(ReadOnlyMemory<float> wave) =>
        (Wire.Kind)(ModemTests.Decode(wave.ToArray()).First().Packet![0] & 0x7f);

    private static async Task Until(Func<bool> predicate, AcousticSession a, AcousticSession b, int timeoutSeconds = 14)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        while (!predicate() && !timeout.IsCancellationRequested)
            await Task.Delay(23);
        Assert.True(predicate(), $"Caller: {a.Status}; Answerer: {b.Status}");
    }
}
