using System.Runtime.Versioning;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Acoubyte.Audio;

[SupportedOSPlatform("windows")]
internal sealed class WasapiMonitor : IAsyncDisposable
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
    private readonly WasapiDuplex.RenderProvider? output;
    private readonly CaptureProvider? input;
    private readonly Task? worker;
    private readonly Action<WasapiMonitor, Exception> report;
    private int disposed;
    private Exception? failure;

    public WasapiMonitor(WasapiDuplex.Endpoint endpoint, int? captureRate, Action<WasapiMonitor, Exception> report)
    {
        this.report = report;
        using var enumerator = new MMDeviceEnumerator();
        device = enumerator.GetDevice(endpoint.Id);
        try
        {
            using AudioClient client = device.AudioClient;
            var format = new PcmFormat(client.MixFormat);
            if (captureRate is { } rate)
                input = new CaptureProvider(rate, format);
            else
                output = new WasapiDuplex.RenderProvider(format);
            render = new WasapiOut(device, AudioClientShareMode.Shared, true, WasapiDuplex.PlaybackBuffer);
            try
            {
                render.PlaybackStopped += Stopped;
                render.Init((IWaveProvider?)input ?? output!);
                render.Play();
                if (output is not null)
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

    public void PushCapture(float[] samples)
    {
        if (Volatile.Read(ref disposed) != 0 || Failure is not null)
            return;
        try
        {
            input?.Push(samples);
        }
        catch (Exception exception)
        {
            Fail(exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        render.PlaybackStopped -= Stopped;
        await stop.CancelAsync().ConfigureAwait(false);
        queue.Writer.TryComplete();
        if (worker is not null)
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
                    await output!.PlayAsync(wave, linked.Token).ConfigureAwait(false);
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
        output?.Fail(exception);
        report(this, exception);
    }

    internal sealed class CaptureProvider(int captureRate, PcmFormat format) : IWaveProvider
    {
        private readonly BandlimitedResampler? resampler = captureRate != format.Format.SampleRate
            ? new BandlimitedResampler(captureRate, format.Format.SampleRate) : null;
        private readonly BufferedWaveProvider buffer = new(format.Format)
        {
            BufferDuration = TimeSpan.FromMilliseconds(250),
            DiscardOnBufferOverflow = true,
            ReadFully = false,
        };
        private byte[] pcm = [];

        public WaveFormat WaveFormat => format.Format;

        public void Push(float[] captured)
        {
            float[] samples = resampler?.Push(captured) ?? captured;
            int count = samples.Length * WaveFormat.BlockAlign;
            if (count == 0)
                return;
            if (pcm.Length < count)
                pcm = new byte[count];
            format.WriteMono(pcm.AsSpan(0, count), samples);
            buffer.AddSamples(pcm, 0, count);
        }

        public int Read(byte[] destination, int offset, int count)
        {
            int read = buffer.Read(destination, offset, count);
            format.Silence(destination.AsSpan(offset + read, count - read));
            return count;
        }
    }
}
