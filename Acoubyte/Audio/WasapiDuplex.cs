using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Acoubyte.Modem;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Acoubyte.Audio;

[SupportedOSPlatform("windows")]
public sealed class WasapiDuplex : IMeteredAudioDuplex
{
    internal const int PlaybackBuffer = 45;
    private const int SampleRate = ModemProfile.SampleRate;
    private readonly MMDevice captureDevice;
    private readonly MMDevice renderDevice;
    private readonly WasapiCapture capture;
    private readonly WasapiOut render;
    private readonly RenderProvider provider;
    private readonly PcmFormat captureFormat;
    private readonly Channel<float[]> pcm = Channel.CreateBounded<float[]>(new BoundedChannelOptions(160)
    {
        SingleReader = true,
        SingleWriter = true,
    });
    private readonly Task reader;
    private WasapiMonitor? outputMonitor;
    private WasapiMonitor? inputMonitor;
    private int disposed;
    private int failed;

    public WasapiDuplex(Endpoint input, Endpoint output)
    {
        using var enumerator = new MMDeviceEnumerator();
        captureDevice = enumerator.GetDevice(input.Id);
        try
        {
            renderDevice = enumerator.GetDevice(output.Id);
            try
            {
                capture = input.Loopback ? new WasapiLoopbackCapture(captureDevice) : new WasapiCapture(captureDevice, true, 40);
                try
                {
                    captureFormat = new PcmFormat(capture.WaveFormat);
                    WaveFormat mixFormat = renderDevice.AudioClient.MixFormat;
                    provider = new RenderProvider(new PcmFormat(mixFormat), OutputMeter);
                    render = new WasapiOut(renderDevice, AudioClientShareMode.Shared, true, PlaybackBuffer);
                    try
                    {
                        capture.DataAvailable += CaptureData;
                        capture.RecordingStopped += CaptureStopped;
                        render.PlaybackStopped += RenderStopped;
                        render.Init(provider);
                        render.Play();
                        capture.StartRecording();
                        reader = Task.Run(ReadAsync);
                    }
                    catch
                    {
                        Volatile.Write(ref disposed, 1);
                        render.Dispose();
                        throw;
                    }
                }
                catch
                {
                    capture.Dispose();
                    throw;
                }
            }
            catch
            {
                renderDevice.Dispose();
                throw;
            }
        }
        catch
        {
            captureDevice.Dispose();
            throw;
        }
    }

    public event Action<ReadOnlyMemory<float>>? Input;

    public event Action<Exception>? Faulted;

    public SpectrumMeter InputMeter { get; } = new();

    public SpectrumMeter OutputMeter { get; } = new();

    int IMeteredAudioDuplex.CaptureRate => captureFormat.Format.SampleRate;

    public sealed record Endpoint(string Id, string Name, bool Loopback, bool Default)
    {
        public string Label => Loopback ? $"回采 · {Name}" : Name;

        public override string ToString() => Label;
    }

    public static (IReadOnlyList<Endpoint> Inputs, IReadOnlyList<Endpoint> Outputs) Enumerate()
    {
        using var enumerator = new MMDeviceEnumerator();
        var microphones = Discover(enumerator, DataFlow.Capture);
        var speakers = Discover(enumerator, DataFlow.Render);
        return ([..microphones, ..speakers.Select(speaker => speaker with { Loopback = true, Default = false })], speakers);
    }

    public Task PlayAsync(ReadOnlyMemory<float> waveform, CancellationToken cancellationToken) =>
        PlayAsync(waveform, null, cancellationToken);

    Task IProgressAudioDuplex.PlayAsync(ReadOnlyMemory<float> waveform, Action<int> samplesWritten, CancellationToken cancellationToken) =>
        PlayAsync(waveform, samplesWritten, cancellationToken);

    private async Task PlayAsync(ReadOnlyMemory<float> waveform, Action<int>? samplesWritten, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref failed) != 0)
            throw new IOException("所选输出设备已不可用。");
        cancellationToken.ThrowIfCancellationRequested();
        Task playing = provider.PlayAsync(waveform, cancellationToken, samplesWritten);
        if (!playing.IsFaulted)
            Volatile.Read(ref outputMonitor)?.Enqueue(waveform, cancellationToken);
        await playing.ConfigureAwait(false);
        await Task.Delay(PlaybackBuffer + 18, cancellationToken).ConfigureAwait(false);
    }

    void IMeteredAudioDuplex.SetMonitor(WasapiMonitor? monitor, bool input)
    {
        if (input)
            Volatile.Write(ref inputMonitor, monitor);
        else
            Volatile.Write(ref outputMonitor, monitor);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        capture.DataAvailable -= CaptureData;
        capture.RecordingStopped -= CaptureStopped;
        render.PlaybackStopped -= RenderStopped;
        pcm.Writer.TryComplete();
        provider.Fail(new ObjectDisposedException(nameof(WasapiDuplex)));
        await Task.Run(() =>
        {
            try
            {
                capture.Dispose();
            }
            finally
            {
                try
                {
                    render.Dispose();
                }
                finally
                {
                    captureDevice.Dispose();
                    renderDevice.Dispose();
                }
            }
        }).ConfigureAwait(false);
        await reader.ConfigureAwait(false);
    }

    private static List<Endpoint> Discover(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        string? defaultId = null;
        try
        {
            using MMDevice device = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            defaultId = device.ID;
        }
        catch (COMException)
        {
            // An endpoint of this category might not be present.
        }

        var result = new List<Endpoint>();
        foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
                result.Add(new Endpoint(device.ID, device.FriendlyName, false, device.ID == defaultId));
        }

        return result.OrderByDescending(device => device.Default).ThenBy(device => device.Name).ToList();
    }

    private void CaptureData(object? sender, WaveInEventArgs args)
    {
        if (Volatile.Read(ref disposed) != 0 || args.BytesRecorded == 0)
            return;
        if (!pcm.Writer.TryWrite(captureFormat.ReadMono(args.Buffer.AsSpan(0, args.BytesRecorded))))
            Fail(new IOException("输入采样缓冲区溢出。"));
    }

    private async Task ReadAsync()
    {
        var resampler = new BandlimitedResampler(captureFormat.Format.SampleRate, SampleRate);
        try
        {
            await foreach (float[] data in pcm.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (Volatile.Read(ref disposed) != 0)
                    break;
                float[] samples = resampler.Push(data);
                InputMeter.Push(samples);
                Input?.Invoke(samples);
                Volatile.Read(ref inputMonitor)?.PushCapture(data);
            }
        }
        catch (Exception exception)
        {
            Fail(exception);
        }
    }

    private void CaptureStopped(object? sender, StoppedEventArgs args) => Fail(args.Exception ?? new IOException("输入设备停止采样。"));

    private void RenderStopped(object? sender, StoppedEventArgs args) => Fail(args.Exception ?? new IOException("输出设备停止播放。"));

    private void Fail(Exception exception)
    {
        if (Volatile.Read(ref disposed) != 0 || Interlocked.Exchange(ref failed, 1) != 0)
            return;
        provider.Fail(exception);
        Faulted?.Invoke(exception);
    }

    internal sealed class RenderProvider(PcmFormat format, SpectrumMeter? meter = null) : IWaveProvider
    {
        private readonly object gate = new();
        private float[]? playback;
        private ReadOnlyMemory<float> original;
        private TaskCompletionSource? completion;
        private Action<int>? samplesWritten;
        private Exception? unavailable;
        private int position;

        public WaveFormat WaveFormat => format.Format;

        public async Task PlayAsync(ReadOnlyMemory<float> wave, CancellationToken cancellationToken, Action<int>? progress = null)
        {
            float[] converted = BandlimitedResampler.Convert(wave.Span, SampleRate, WaveFormat.SampleRate);
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (unavailable is not null)
                    throw new IOException("无法播放当前音频。", unavailable);
                if (playback is not null)
                    throw new InvalidOperationException("输出设备已有音频正在播放。");
                playback = converted;
                original = wave;
                completion = sent;
                samplesWritten = progress;
                position = 0;
            }

            try
            {
                await sent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (gate)
                {
                    if (completion == sent)
                        Clear();
                }
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            Span<byte> target = buffer.AsSpan(offset, count);
            format.Silence(target);
            int frames = count / WaveFormat.BlockAlign;
            int written = 0;
            lock (gate)
            {
                if (playback is not null)
                {
                    written = Math.Min(frames, playback.Length - position);
                    format.WriteMono(target, playback.AsSpan(position, written));
                    int first = (int)((long)position * SampleRate / WaveFormat.SampleRate);
                    position += written;
                    int last = Math.Min(original.Length, (int)((long)position * SampleRate / WaveFormat.SampleRate));
                    if (position == playback.Length)
                        last = original.Length;
                    meter?.Push(original.Span[first..last]);
                    samplesWritten?.Invoke(last);
                    if (position == playback.Length)
                    {
                        completion!.TrySetResult();
                        Clear();
                    }
                }
            }

            if (meter is not null && written < frames)
            {
                Span<float> zeros = stackalloc float[Math.Min(SpectrumMeter.WindowSize,
                    (int)((long)(frames - written) * SampleRate / WaveFormat.SampleRate))];
                zeros.Clear();
                meter.Push(zeros);
            }

            return count;
        }

        public void Fail(Exception exception)
        {
            lock (gate)
            {
                unavailable = exception;
                completion?.TrySetException(exception);
                Clear();
            }
        }

        private void Clear()
        {
            completion = null;
            playback = null;
            original = default;
            samplesWritten = null;
        }
    }
}
