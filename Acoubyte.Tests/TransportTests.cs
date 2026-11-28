using Acoubyte.Protocol;
using Xunit;
using Phase = Acoubyte.Protocol.LinkStatus.Phase;

namespace Acoubyte.Tests;

[Collection("Signed session timing")]
public sealed class TransportTests
{
    [Fact]
    public void AnIncompleteBurstIsIgnoredUntilItIsRetransmittedInFull()
    {
        var fragments = new TurnFragments();
        byte[] body = Enumerable.Range(0, TurnFragments.PartBody * 2 + 5).Select(i => (byte)i).ToArray();
        byte[] first = TurnFragments.Pack(body, 0);
        byte[] middle = TurnFragments.Pack(body, TurnFragments.PartBody);
        byte[] last = TurnFragments.Pack(body, TurnFragments.PartBody * 2);
        Assert.Null(fragments.Accept(first));
        Assert.Null(fragments.Accept(last));
        Assert.Null(fragments.Accept(first));
        Assert.Null(fragments.Accept(middle));
        Assert.Equal(body, fragments.Accept(last));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task BothDirectionsDeliverAndCloseWithOnlyMutuallyEnabledTransport(bool newAnswerer, bool duplexAnswerer)
    {
        var clock = new SimulatedAudio.Clock(8);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        wireA.Connect(wireB);
        wireB.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock, supportV34: true);
        await using var b = new AcousticSession(wireB, storeB, clock, supportV34: true, supportBurst: newAnswerer);
        int overlaps = 0;
        int dropOnce = duplexAnswerer ? 1 : 0;
        string? readAtA = null;
        string? readAtB = null;
        a.MessageChanged += (message, state) =>
        {
            if (state == "已接收")
                Volatile.Write(ref readAtA, File.ReadAllText(message.Path));
        };
        b.MessageChanged += (message, state) =>
        {
            if (state == "已接收")
                Volatile.Write(ref readAtB, File.ReadAllText(message.Path));
        };
        await b.SetListeningAsync(true, "", 4, allowFullDuplex: duplexAnswerer);
        await a.DialAsync("", "", 4, allowFullDuplex: true);
        await Until(() => a.Status.Connected && b.Status.Connected, a, b);
        Assert.Equal(newAnswerer, a.Status.BurstMode);
        Assert.Equal(newAnswerer, b.Status.BurstMode);
        Assert.Equal(duplexAnswerer, a.Status.FullDuplex);
        Assert.Equal(duplexAnswerer, b.Status.FullDuplex);
        wireA.Path = wave =>
        {
            if (wave.Length > 20_000 && wireB.PlayingSamples > 20_000)
                Interlocked.Increment(ref overlaps);
            return wave.Length > 20_000 && Interlocked.Exchange(ref dropOnce, 0) == 1 ? null : wave.ToArray();
        };
        wireB.Path = wave =>
        {
            if (wave.Length > 20_000 && wireA.PlayingSamples > 20_000)
                Interlocked.Increment(ref overlaps);
            return wave.ToArray();
        };

        string fromA = new('A', 6300);
        string fromB = new('B', 6200);
        var textA = await storeA.FromTextAsync(fromA);
        var textB = await storeB.FromTextAsync(fromB);
        await Task.WhenAll(a.QueueAsync(textA), b.QueueAsync(textB));
        await a.CloseAsync();
        await Until(() => !a.Status.Busy && b.Status.State == Phase.Listening, a, b, seconds: 30);
        Assert.Equal("双方已确认关闭", a.Status.Detail);
        Assert.Equal("双方已确认关闭", b.Status.Detail);
        Assert.Equal(fromA, Volatile.Read(ref readAtB));
        Assert.Equal(fromB, Volatile.Read(ref readAtA));
        Assert.Equal(duplexAnswerer, Volatile.Read(ref overlaps) > 0);
        Assert.Equal(0, dropOnce);
    }

    private static async Task Until(Func<bool> ready, AcousticSession a, AcousticSession b, int seconds = 22)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!ready() && !timeout.IsCancellationRequested)
            await Task.Delay(25);
        Assert.True(ready(), $"Caller: {a.Status}; answerer: {b.Status}");
    }
}
