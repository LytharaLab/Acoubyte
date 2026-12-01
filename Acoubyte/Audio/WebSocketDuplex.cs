using System.Net;
using System.Net.WebSockets;
using System.Threading.Channels;
using Acoubyte.Modem;

namespace Acoubyte.Audio;

internal sealed class WebSocketDuplex : IMeteredAudioDuplex
{
    private readonly ClientWebSocket socket;
    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private readonly Channel<float[]> capture = Channel.CreateBounded<float[]>(new BoundedChannelOptions(64)
    {
        SingleReader = true,
        SingleWriter = true,
    });
    private Task? reader;
    private Playback? playback;
    private Exception? failure;
    private WasapiMonitor? inputMonitor;
    private WasapiMonitor? outputMonitor;
    private int disposed;

    private WebSocketDuplex(ClientWebSocket socket) => this.socket = socket;

    public event Action<ReadOnlyMemory<float>>? Input;

    public event Action<Exception>? Faulted;

    public SpectrumMeter InputMeter { get; } = new();

    public SpectrumMeter OutputMeter { get; } = new();

    public int CaptureRate => ModemProfile.SampleRate;

    public static Uri ParseEndpoint(string? text)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("ws" or "wss")
            || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("请输入有效的 ws:// 或 wss:// PCM 端点地址。");
        return uri;
    }

    public static async Task<WebSocketDuplex> ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.AddSubProtocol(PcmWebSocket.Subprotocol);
        try
        {
            await socket.ConnectAsync(endpoint, deadline.Token).ConfigureAwait(false);
            if (socket.SubProtocol != PcmWebSocket.Subprotocol)
                throw new IOException("对端未协商 Acoubyte PCM 子协议。");
            return new WebSocketDuplex(socket);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new IOException("连接音线桥超时。");
        }
        catch (WebSocketException exception) when (socket.HttpStatusCode == HttpStatusCode.Conflict)
        {
            socket.Dispose();
            throw new IOException("该 PCM 端点已被占用。请在音线桥控制台选择空闲端点。", exception);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // Start after the acoustic session has subscribed to input and fault events.
    public void Start() => reader = Task.Run(RunAsync);

    public Task PlayAsync(ReadOnlyMemory<float> waveform, CancellationToken cancellationToken) =>
        PlayAsync(waveform, null, cancellationToken);

    public async Task PlayAsync(ReadOnlyMemory<float> waveform, Action<int>? samplesWritten, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (waveform.IsEmpty)
            return;

        var current = new Playback(waveform, samplesWritten);
        lock (gate)
        {
            if (disposed != 0 || failure is not null)
                throw new IOException("音线桥连接已不可用。", failure);
            if (playback is not null)
                throw new InvalidOperationException("音线桥已有音频正在播放。");
            playback = current;
        }

        if (OperatingSystem.IsWindows())
            Volatile.Read(ref outputMonitor)?.Enqueue(waveform, cancellationToken);
        try
        {
            await current.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                if (playback == current)
                    playback = null;
            }
        }
    }

    public void SetMonitor(WasapiMonitor? monitor, bool input)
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
        await stop.CancelAsync().ConfigureAwait(false);
        socket.Abort();
        if (reader is not null)
            await reader.ConfigureAwait(false);
        socket.Dispose();
        stop.Dispose();
        lock (gate)
        {
            playback?.Completion.TrySetException(new ObjectDisposedException(nameof(WebSocketDuplex)));
            playback = null;
        }
    }

    private async Task RunAsync()
    {
        using var running = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        Task exchange = ExchangeAsync(running.Token);
        Task deliver = DeliverInputAsync(running.Token);
        try
        {
            await await Task.WhenAny(exchange, deliver).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (stop.IsCancellationRequested)
                return;
            var cause = exception is OperationCanceledException ? new IOException("音线桥 PCM 采样超时。", exception) : exception;
            lock (gate)
            {
                failure = cause;
                playback?.Completion.TrySetException(cause);
                playback = null;
            }
            Faulted?.Invoke(cause);
        }
        finally
        {
            await running.CancelAsync().ConfigureAwait(false);
            socket.Abort();
            try
            {
                await Task.WhenAll(exchange, deliver).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The first failed task has already reported the connection fault.
            }
        }
    }

    private async Task ExchangeAsync(CancellationToken token)
    {
        var incoming = new byte[PcmWebSocket.BytesPerFrame];
        var outgoing = new byte[PcmWebSocket.BytesPerFrame];
        var output = new float[PcmWebSocket.SamplesPerFrame];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            if (!await PcmWebSocket.ReceiveAsync(socket, incoming, deadline.Token).ConfigureAwait(false))
                throw new IOException("音线桥已关闭 PCM 连接。");

            Playback? current = FillOutput(output);
            OutputMeter.Push(output);
            PcmWebSocket.Encode(output, outgoing);
            await socket.SendAsync(outgoing.AsMemory(), WebSocketMessageType.Binary, true, deadline.Token).ConfigureAwait(false);
            if (current is not null)
            {
                current.SamplesWritten?.Invoke(current.Position);
                if (current.Position == current.Waveform.Length)
                {
                    lock (gate)
                    {
                        if (playback == current)
                        {
                            playback = null;
                            current.Completion.TrySetResult();
                        }
                    }
                }
            }

            var input = new float[PcmWebSocket.SamplesPerFrame];
            PcmWebSocket.Decode(incoming, input);
            if (!capture.Writer.TryWrite(input))
                throw new IOException("音线桥输入采样缓冲区溢出。");
        }
    }

    private async Task DeliverInputAsync(CancellationToken token)
    {
        await foreach (float[] input in capture.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            InputMeter.Push(input);
            Input?.Invoke(input);
            if (OperatingSystem.IsWindows())
                Volatile.Read(ref inputMonitor)?.PushCapture(input);
        }
    }

    private Playback? FillOutput(Span<float> output)
    {
        output.Clear();
        lock (gate)
        {
            if (playback is not { } current)
                return null;
            int count = Math.Min(output.Length, current.Waveform.Length - current.Position);
            current.Waveform.Span.Slice(current.Position, count).CopyTo(output);
            current.Position += count;
            return current;
        }
    }

    private sealed class Playback(ReadOnlyMemory<float> waveform, Action<int>? samplesWritten)
    {
        public ReadOnlyMemory<float> Waveform { get; } = waveform;

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action<int>? SamplesWritten { get; } = samplesWritten;

        public int Position { get; set; }
    }
}
