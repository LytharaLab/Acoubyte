using System.Runtime.Versioning;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Acoubyte.Audio;

[SupportedOSPlatform("windows")]
internal sealed class WasapiOutputMonitor : IAsyncDisposable
{
    private readonly Channel<(ReadOnlyMemory<float> Wave, CancellationToken Cancellation)> queue =
        Channel.CreateBounded<(ReadOnlyMemory<float>, CancellationToken)>(new BoundedChannelOptions(2)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });

    private readonly CancellationTokenSource stop = new();
    private readonly MMDevice device;
    private readonly WasapiOut render;
    private readonly WasapiDuplex.RenderProvider provider;
    private readonly Task worker;
    private readonly Action<WasapiOutputMonitor, Exception> report;
    private int disposed;
    private Exception? failure;

    public WasapiOutputMonitor(WasapiDuplex.Endpoint endpoint, Action<WasapiOutputMonitor, Exception> report)
    {
        this.report = report;
        using var enumerator = new MMDeviceEnumerator();
        device = enumerator.GetDevice(endpoint.Id);
        try
        {
            using AudioClient client = device.AudioClient;
            provider = new WasapiDuplex.RenderProvider(new PcmFormat(client.MixFormat));
            render = new WasapiOut(device, AudioClientShareMode.Shared, true, WasapiDuplex.PlaybackBuffer);
            try
            {
                render.PlaybackStopped += Stopped;
                render.Init(provider);
                render.Play();
                worker = Task.Run(PlayAsync);
            }
            catch
            {
                render.PlaybackStopped -= Stopped;
                render.Dispose();
                throw;
            }
        }
        catch
        {
            device.Dispose();
            stop.Dispose();
            throw;
        }
    }

    public Exception? Failure => Volatile.Read(ref failure);

    public void Enqueue(ReadOnlyMemory<float> waveform, CancellationToken cancellationToken) =>
        queue.Writer.TryWrite((waveform, cancellationToken));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        render.PlaybackStopped -= Stopped;
        await stop.CancelAsync().ConfigureAwait(false);
        queue.Writer.TryComplete();
        await worker.ConfigureAwait(false);
        stop.Dispose();
        await Task.Run(() =>
        {
            try
            {
                render.Dispose();
            }
            finally
            {
                device.Dispose();
            }
        }).ConfigureAwait(false);
    }

    private void Stopped(object? sender, StoppedEventArgs args) =>
        Fail(args.Exception ?? new IOException("监听扬声器停止播放。"));

    private async Task PlayAsync()
    {
        try
        {
            await foreach (var (wave, cancellation) in queue.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellation);
                try
                {
                    linked.Token.ThrowIfCancellationRequested();
                    await provider.PlayAsync(wave, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested && !stop.IsCancellationRequested)
                {
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Fail(exception);
        }
    }

    private void Fail(Exception exception)
    {
        if (Volatile.Read(ref disposed) != 0 || Interlocked.CompareExchange(ref failure, exception, null) is not null)
            return;
        queue.Writer.TryComplete();
        provider.Fail(exception);
        report(this, exception);
    }
}
