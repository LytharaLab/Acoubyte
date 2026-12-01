using Acoubyte.Protocol;
using Xunit;

namespace Acoubyte.Tests;

public sealed class SendProgressTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendsShowPayloadProgressBeforeAcknowledgmentAndRetryTheSameBlock(bool fullDuplex)
    {
        var clock = new SimulatedAudio.Clock(10);
        await using var audioA = new SimulatedAudio(clock);
        await using var audioB = new SimulatedAudio(clock);
        audioA.Connect(audioB);
        audioB.Connect(audioA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        var accountA = new SigningAccount(Enumerable.Repeat((byte)5, 32).ToArray());
        var accountB = new SigningAccount(Enumerable.Repeat((byte)8, 32).ToArray());
        await using var a = new AcousticSession(audioA, storeA, clock, supportV34: true, account: accountA);
        await using var b = new AcousticSession(audioB, storeB, clock, supportV34: true, account: accountB);
        var fingerprint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.StatusChanged += snapshot =>
        {
            if (snapshot.Activity?.Sending == "正在核验对端账号签名与指纹")
                fingerprint.TrySetResult();
        };
        await b.SetListeningAsync(true, "", 0, fullDuplex);
        await a.DialAsync("", "", 0, accountB.Fingerprint, fullDuplex);
        await WaitAsync(() => a.Status.Connected && b.Status.Connected);
        Assert.True(fingerprint.Task.IsCompletedSuccessfully);
        Assert.Equal(fullDuplex, a.Status.FullDuplex);

        var midpoint = new TaskCompletionSource<LinkStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        audioA.AtMidpoint = async token =>
        {
            LinkStatus snapshot = a.Status;
            if (snapshot.SendDetails?.Timing?.Transmission is { Retrying: false, ChunkNumber: 1 }
                && midpoint.TrySetResult(snapshot))
                await finishFirst.Task.WaitAsync(token);
        };
        audioA.Path = wave => a.Status.SendDetails?.Timing?.Transmission is { Retrying: false, ChunkNumber: 1 } sending
            && sending.Playback.FinishedAt < 0 ? null : wave.ToArray();

        var message = await storeA.FromTextAsync(new string('a', 193));
        await a.QueueAsync(message);
        LinkStatus mid = await midpoint.Task.WaitAsync(TimeSpan.FromSeconds(10));
        SendDetails details = mid.SendDetails!.Value;
        var progressAtMidpoint = details.Timing!.Value;
        var attempt = progressAtMidpoint.Transmission!;
        Assert.Equal(0, mid.SendProgress!.Value.ConfirmedBytes);
        Assert.Equal(0, details.ConfirmedChunks);
        Assert.InRange(attempt.PlayedBytes, 1, details.Chunk!.Value.DataBytes - 1);
        Assert.True(progressAtMidpoint.EstimateMilliseconds(a.ElapsedMilliseconds) > 0);
        Assert.Contains("正在发送第 1 块", a.Status.Activity!.Sending);
        finishFirst.SetResult();

        await WaitAsync(() => attempt.Playback.FinishedAt >= 0);
        Assert.Equal(details.Chunk.Value.DataBytes, attempt.PlayedBytes);
        Assert.Equal(0, a.Status.SendProgress!.Value.ConfirmedBytes);
        await WaitAsync(() => a.Status.SendDetails?.Timing?.Transmission is { Retrying: true, ChunkNumber: 1 });
        await WaitAsync(() => a.Status.SendProgress is { State: MessageSendState.Delivered });
        MessageSendProgress delivered = a.Status.SendProgress!.Value;
        Assert.Equal(message.ByteCount, delivered.ConfirmedBytes);
        Assert.Equal(3, a.Status.SendDetails!.Value.ConfirmedChunks);
    }

    [Fact]
    public void ProgressExcludesPreamblesAndEstimateCountsDownThroughTheResponseWindow()
    {
        var playback = new PlaybackProgress(12000);
        var send = new SendTransmission(Guid.NewGuid(), 1, false, playback, [new(3000, 4000, 80), new(8000, 3000, 20)]);
        var timing = new SendTiming(send, 2000, 1000);

        playback.Report(2000);
        Assert.Equal(0, send.PlayedBytes);
        playback.Report(5000);
        Assert.Equal(40, send.PlayedBytes);
        playback.Report(7500);
        Assert.Equal(80, send.PlayedBytes);
        Assert.Equal(3375, timing.EstimateMilliseconds(800));
        playback.Finish(1000);
        Assert.Equal(100, send.PlayedBytes);
        Assert.Equal(2500, timing.EstimateMilliseconds(1500));
        Assert.Null(timing.EstimateMilliseconds(2000));
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        while (!condition())
            await Task.Delay(15, timeout.Token);
    }
}
