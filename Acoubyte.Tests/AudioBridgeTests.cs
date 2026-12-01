using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Threading.Channels;
using Acoubyte.Audio;
using Acoubyte.AudioBridge;
using Acoubyte.Protocol;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace Acoubyte.Tests;

public sealed class AudioBridgeTests
{
    private const int Block = 240;

    [Fact]
    public void FixedDelayAndIndependentEchoesKeepTheirSampleOffsetsAcrossBlocks()
    {
        var processor = new ImpairmentProcessor(ImpairmentSettings.Create(new()
        {
            ["delayMs"] = 25, ["echoPct"] = 50, ["echoMs"] = 10, ["reflectionPct"] = -25, ["reflectionMs"] = 27,
        }));
        var samples = new float[Block * 4];
        samples[0] = 0.5f;
        for (int offset = 0; offset < samples.Length; offset += Block)
            Assert.Equal((false, 0), processor.Process(samples.AsSpan(offset, Block)));

        var expected = new float[samples.Length];
        expected[300] = 0.5f;
        expected[420] = 0.25f;
        expected[624] = -0.125f;
        Assert.Equal(expected, samples);
    }

    [Fact]
    public void NoiseCanBeReplayedBySeedAndNotchAttenuatesAnInterferingCarrier()
    {
        float[] Noise(int seed)
        {
            var processor = new ImpairmentProcessor(ImpairmentSettings.Create(new()
            {
                ["seed"] = seed, ["whitePct"] = 5, ["pinkPct"] = 5, ["impulsePct"] = 20,
            }));
            var result = new float[Block * 16];
            for (int offset = 0; offset < result.Length; offset += Block)
                processor.Process(result.AsSpan(offset, Block));
            return result;
        }

        float[] a = Noise(123);
        Assert.Equal(a, Noise(123));
        Assert.False(a.AsSpan().SequenceEqual(Noise(456)));
        Assert.InRange(Math.Sqrt(a.Average(sample => sample * sample)), 0.025, 0.13);

        var notch = new ImpairmentProcessor(ImpairmentSettings.Create(new() { ["notchHz"] = 1200 }));
        var tone = Enumerable.Range(0, Block).Select(index => (float)Math.Sin(Math.Tau * index / 10) * 0.5f).ToArray();
        for (int repeat = 0; repeat < 8; repeat++)
        {
            float[] frame = (float[])tone.Clone();
            notch.Process(frame);
            if (repeat == 7)
                Assert.All(frame, sample => Assert.InRange(Math.Abs(sample), 0, 0.0001f));
        }
    }

    [Fact]
    public async Task BothLinesCarryExactPcmAndLiveEffectsApplyOnlyToTheSelectedDirection()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        CancellationToken token = deadline.Token;
        BridgeOptions options = ReserveOptions(4);
        await using WebApplication bridge = BridgeHost.Create(options);
        await bridge.StartAsync(token);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{options.WebPort}/") };
        Assert.Contains("Acoubyte 音线桥", await http.GetStringAsync("/", token));
        Assert.Contains("function showLine", await http.GetStringAsync("/bridge.js", token));

        await using var a1 = await OpenAsync(options, 0, token);
        await using var b1 = await OpenAsync(options, 1, token);
        await using var a2 = await OpenAsync(options, 2, token);
        await using var b2 = await OpenAsync(options, 3, token);
        await Assert.ThrowsAsync<IOException>(() => OpenAsync(options, 0, token));
        var hearA1 = Watch(a1);
        var hearB1 = Watch(b1);
        var hearA2 = Watch(a2);
        var hearB2 = Watch(b2);

        float[] first = Wave(0.5f);
        float[] second = Wave(-0.25f);
        float[] third = Wave(0.125f);
        float[] fourth = Wave(-0.0625f);
        var written = new List<int>();
        await Task.WhenAll(a1.PlayAsync(first, written.Add, token), b1.PlayAsync(second, token),
            a2.PlayAsync(third, token), b2.PlayAsync(fourth, token));
        Assert.Equal(Enumerable.Range(1, 6).Select(frame => frame * Block), written);
        Assert.Equal(first, await ReadWaveAsync(hearB1, first.Length, token));
        Assert.Equal(second, await ReadWaveAsync(hearA1, second.Length, token));
        Assert.Equal(third, await ReadWaveAsync(hearB2, third.Length, token));
        Assert.Equal(fourth, await ReadWaveAsync(hearA2, fourth.Length, token));

        using var invalid = await http.PutAsJsonAsync("api/lines/1/a-to-b", new { delayMs = -1 }, token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        await SetAsync(http, "1/a-to-b", new { invert = 1 }, token);
        await SetAsync(http, "2/b-to-a", new { lossPct = 100 }, token);
        await Task.WhenAll(a1.PlayAsync(first, token), b1.PlayAsync(second, token), b2.PlayAsync(fourth, token));
        Assert.Equal(first.Select(sample => -sample), await ReadWaveAsync(hearB1, first.Length, token));
        Assert.Equal(second, await ReadWaveAsync(hearA1, second.Length, token));

        await SetAsync(http, "1/a-to-b", new { bypass = 1, invert = 1 }, token);
        await Task.Delay(160, token);
        while (hearA2.TryRead(out float[]? muted))
            Assert.All(muted, sample => Assert.Equal(0, sample));
        await a1.PlayAsync(first, token);
        Assert.Equal(first, await ReadWaveAsync(hearB1, first.Length, token));

        var fault = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        a1.Faulted += fault.SetResult;
        await bridge.StopAsync(token);
        Assert.NotNull(await fault.Task.WaitAsync(token));
    }

    [Fact]
    public async Task AcoubyteSessionsNegotiateAndTransferInBothDirectionsOverTheBridge()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(105));
        CancellationToken token = deadline.Token;
        BridgeOptions options = ReserveOptions(2);
        await using WebApplication bridge = BridgeHost.Create(options);
        await bridge.StartAsync(token);
        await using var a = await OpenAsync(options, 0, token, start: false);
        await using var b = await OpenAsync(options, 1, token, start: false);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var caller = new AcousticSession(a, storeA);
        await using var listener = new AcousticSession(b, storeB);
        var receivedA = Watch(caller);
        var receivedB = Watch(listener);
        a.Start();
        b.Start();

        await listener.SetListeningAsync(true, "", 4, allowFullDuplex: true);
        await caller.DialAsync("", "", 4, allowFullDuplex: true).WaitAsync(token);
        await WaitUntilAsync(() => caller.Status.Connected && listener.Status.Connected, caller, listener, token);
        Assert.Equal(caller.Status.Fingerprint, listener.Status.Fingerprint);
        Assert.True(caller.Status.FullDuplex && listener.Status.FullDuplex);

        const string left = "音线桥 → WebSocket 🎧";
        const string right = "WebSocket → 音线桥 🌊";
        await caller.QueueAsync(await storeA.FromTextAsync(left, token));
        await listener.QueueAsync(await storeB.FromTextAsync(right, token));
        Assert.Equal(right, (await receivedA.Task.WaitAsync(token)).Preview);
        Assert.Equal(left, (await receivedB.Task.WaitAsync(token)).Preview);
    }

    private static BridgeOptions ReserveOptions(int pcmPorts)
    {
        var listeners = Enumerable.Range(0, pcmPorts + 1).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToArray();
        try
        {
            foreach (TcpListener listener in listeners)
                listener.Start();
            int[] ports = listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port).ToArray();
            return new BridgeOptions(ports[0], ports[1..], IPAddress.Loopback);
        }
        finally
        {
            foreach (TcpListener listener in listeners)
                listener.Stop();
        }
    }

    private static async Task<WebSocketDuplex> OpenAsync(BridgeOptions options, int endpoint, CancellationToken token, bool start = true)
    {
        var audio = await WebSocketDuplex.ConnectAsync(new Uri(options.EndpointUrl(options.PcmPorts[endpoint])), token);
        if (start)
            audio.Start();
        return audio;
    }

    private static async Task SetAsync(HttpClient http, string direction, object settings, CancellationToken token)
    {
        using var response = await http.PutAsJsonAsync($"api/lines/{direction}", settings, token);
        response.EnsureSuccessStatusCode();
    }

    private static float[] Wave(float scale) =>
        Enumerable.Range(0, Block * 6).Select(index => scale * (1 + index % 11) / 16).ToArray();

    private static ChannelReader<float[]> Watch(WebSocketDuplex audio)
    {
        var capture = Channel.CreateUnbounded<float[]>();
        audio.Input += frame => capture.Writer.TryWrite(frame.ToArray());
        return capture.Reader;
    }

    private static async Task<float[]> ReadWaveAsync(ChannelReader<float[]> input, int length, CancellationToken token)
    {
        var result = new List<float>(length);
        while (result.Count < length)
        {
            float[] frame = await input.ReadAsync(token);
            if (result.Count != 0 || Array.Exists(frame, sample => sample != 0))
                result.AddRange(frame);
        }
        return result.ToArray();
    }

    private static TaskCompletionSource<MessageStore.TextMessage> Watch(AcousticSession link)
    {
        var message = new TaskCompletionSource<MessageStore.TextMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        link.MessageChanged += (entry, state) =>
        {
            if (state == "已接收")
                message.TrySetResult(entry);
        };
        return message;
    }

    private static async Task WaitUntilAsync(Func<bool> ready, AcousticSession a, AcousticSession b, CancellationToken token)
    {
        while (!ready())
        {
            Assert.True(a.Status.Error is null && b.Status.Error is null,
                $"A: {a.Status.Detail} / {a.Status.Error}, B: {b.Status.Detail} / {b.Status.Error}");
            await Task.Delay(100, token);
        }
    }
}
