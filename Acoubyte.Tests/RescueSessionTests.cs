using Acoubyte.Audio;
using Acoubyte.Modem;
using Acoubyte.Protocol;
using Xunit;
using Phase = Acoubyte.Protocol.LinkStatus.Phase;

namespace Acoubyte.Tests;

public sealed class RescueSessionTests
{
    [Theory]
    [InlineData(nameof(Wire.Kind.Call))]
    [InlineData(nameof(Wire.Kind.Key))]
    [InlineData(nameof(Wire.Kind.Confirm))]
    [InlineData(nameof(Wire.Kind.Ready))]
    public async Task SignedHandshakeAndTextSucceedWhenAnEarlierFormatIsUnusable(string blockedKind)
    {
        Wire.Kind blocked = Enum.Parse<Wire.Kind>(blockedKind);
        var clock = new SimulatedAudio.Clock(15);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        wireA.Connect(wireB);
        wireB.Connect(wireA);

        float[]? Filter(ReadOnlyMemory<float> wave)
        {
            AcousticReceiver.Frame frame = Assert.Single(ModemTests.Decode(wave.ToArray()), f => f.Packet is not null);
            if (frame.Format.IsRescue)
                return VoiceChannel.Telephone(wave.Span, noise: 0.07, drift: 0.00032);

            var kind = (Wire.Kind)(frame.Packet![0] & 0x7f);
            return blocked == Wire.Kind.Call || kind == blocked ? null : wave.ToArray();
        }

        wireA.Path = Filter;
        wireB.Path = Filter;
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        var accountA = new SigningAccount(Enumerable.Repeat((byte)4, 32).ToArray());
        var accountB = new SigningAccount(Enumerable.Repeat((byte)9, 32).ToArray());
        await using var a = new AcousticSession(wireA, storeA, clock, supportV34: true, account: accountA);
        await using var b = new AcousticSession(wireB, storeB, clock, supportV34: true, account: accountB);
        var received = Receive(b);

        await b.SetListeningAsync(true, "测试口令", 0);
        await a.DialAsync("", "测试口令", 0, accountB.Fingerprint);
        await UntilAsync(() => a.Status.Connected && b.Status.Connected, a, b);
        Assert.Equal(a.Status.Fingerprint, b.Status.Fingerprint);
        Assert.True(a.Status.PasswordAuthenticated && b.Status.PasswordAuthenticated);
        Assert.Equal(ModemProfile.Rescue, a.Status.TransmitProfile);
        Assert.Equal(ModemProfile.Rescue, a.Status.ReceiveProfile);

        const string Message = "最终兜底也能传中文 🎧";
        await a.QueueAsync(await storeA.FromTextAsync(Message));
        Assert.Equal(Message, await File.ReadAllTextAsync((await received.WaitAsync(TimeSpan.FromSeconds(22))).Path));
    }

    [Theory]
    [InlineData(false, (byte)1)]
    [InlineData(true, (byte)0)]
    public async Task AnEstablishedLinkCanSwitchToRescueAndContinueInBothDirections(bool fullDuplex, byte ceiling)
    {
        var clock = new SimulatedAudio.Clock(13);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        wireA.Connect(wireB);
        wireB.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock);
        await using var b = new AcousticSession(wireB, storeB, clock);
        var receivedA = Receive(a);
        var receivedB = Receive(b);

        await b.SetListeningAsync(true, "", ceiling, fullDuplex);
        await a.DialAsync("", "", ceiling, allowFullDuplex: fullDuplex);
        await UntilAsync(() => a.Status.Connected && b.Status.Connected, a, b);
        Assert.Equal(ceiling, a.Status.TransmitProfile);
        Assert.Equal(fullDuplex, a.Status.FullDuplex);

        // Only one direction fails. Both directions use the recovery format once the retry is heard.
        int notices = 0;
        wireA.Path = wave =>
        {
            AcousticReceiver.Frame frame = Assert.Single(ModemTests.Decode(wave.ToArray()), f => f.Packet is not null);
            if (frame.Packet![0] == (byte)Wire.Kind.RescueNotice)
                Interlocked.Increment(ref notices);
            return frame.Format.IsRescue ? wave.ToArray() : null;
        };
        string outbound = string.Concat(Enumerable.Repeat("前向数据🎵", 14));
        const string Inbound = "反向数据🎧";
        await a.QueueAsync(await storeA.FromTextAsync(outbound));
        await b.QueueAsync(await storeB.FromTextAsync(Inbound));

        await UntilAsync(() => receivedA.IsCompletedSuccessfully && receivedB.IsCompletedSuccessfully, a, b);
        Assert.Equal(Inbound, await File.ReadAllTextAsync((await receivedA).Path));
        Assert.Equal(outbound, await File.ReadAllTextAsync((await receivedB).Path));
        Assert.Equal(ModemProfile.Rescue, a.Status.TransmitProfile);
        Assert.Equal(ModemProfile.Rescue, b.Status.TransmitProfile);
        if (ceiling == 1)
            Assert.True(Volatile.Read(ref notices) > 0);
        await a.CloseAsync();
        await UntilAsync(() => !a.Status.Busy && b.Status.State == Phase.Listening, a, b);
    }

    [Fact]
    public async Task ForceCancelInterruptsPlaybackAndAQueuedGracefulCancelThenAllowsAnotherCall()
    {
        await using var audio = new BlockingAudio();
        using var store = new MessageStore();
        await using var session = new AcousticSession(audio, store);
        var deadline = TimeSpan.FromSeconds(3);
        await session.SetListeningAsync(true, "", 0);

        Task dial = session.DialAsync("", "", 0);
        await audio.Started.Task.WaitAsync(deadline);
        Task gracefulCancel = session.CloseAsync();
        Assert.False(gracefulCancel.IsCompleted);
        await session.ForceCancelAsync().WaitAsync(deadline);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dial);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gracefulCancel);
        Assert.Equal(1, audio.Interrupted);
        Assert.Equal(Phase.Listening, session.Status.State);
        Assert.Equal("已强制取消连接", session.Status.Detail);

        audio.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task redial = session.DialAsync("", "", 0);
        await audio.Started.Task.WaitAsync(deadline);
        Assert.Equal(Phase.Discovering, session.Status.State);
        await session.ForceCancelAsync().WaitAsync(deadline);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => redial);
    }

    [Fact]
    public async Task ForceCancelReleasesAClosingLinkWithAnUnacknowledgedMessage()
    {
        var clock = new SimulatedAudio.Clock(10);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        wireA.Connect(wireB);
        wireB.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock);
        await using var b = new AcousticSession(wireB, storeB, clock);
        await b.SetListeningAsync(true, "", 0);
        await a.DialAsync("", "", 0);
        await UntilAsync(() => a.Status.Connected && b.Status.Connected, a, b);

        wireB.Path = _ => null;
        var message = await storeA.FromTextAsync(new string('a', 1024));
        var failed = new TaskCompletionSource<Guid>();
        a.MessageChanged += (item, delivery) =>
        {
            if (delivery == "发送未完成")
                failed.TrySetResult(item.Id);
        };
        await a.QueueAsync(message);
        await a.CloseAsync();
        Assert.Equal(Phase.Closing, a.Status.State);

        await a.ForceCancelAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(Phase.Idle, a.Status.State);
        Assert.Equal(0, a.Status.Queued);
        Assert.Equal(message.Id, await failed.Task.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    private static Task<MessageStore.TextMessage> Receive(AcousticSession session)
    {
        var received = new TaskCompletionSource<MessageStore.TextMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.MessageChanged += (message, state) =>
        {
            if (state == "已接收")
                received.TrySetResult(message);
        };
        return received.Task;
    }

    private static async Task UntilAsync(Func<bool> reached, AcousticSession a, AcousticSession b)
    {
        long until = Environment.TickCount64 + 22_000;
        while (!reached() && a.Status.Error is null && b.Status.Error is null && Environment.TickCount64 < until)
            await Task.Delay(20);
        Assert.True(reached(), $"Caller {a.Status}; answerer {b.Status}");
    }

    private sealed class BlockingAudio : IAudioDuplex
    {
        event Action<ReadOnlyMemory<float>>? IAudioDuplex.Input { add { } remove { } }

        event Action<Exception>? IAudioDuplex.Faulted { add { } remove { } }

        public TaskCompletionSource Started { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Interrupted { get; private set; }

        public async Task PlayAsync(ReadOnlyMemory<float> waveform, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            finally
            {
                Interrupted++;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
