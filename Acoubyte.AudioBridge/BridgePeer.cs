using System.Net.WebSockets;
using System.Threading.Channels;
using Acoubyte.Audio;

namespace Acoubyte.AudioBridge;

internal sealed class BridgePeer(WebSocket socket)
{
    private const int PrebufferFrames = 3;
    private readonly Channel<byte[]> incoming = CreateQueue();
    private readonly Channel<byte[]> outgoing = CreateQueue();
    private bool buffered;

    public byte[]? ReadFrame()
    {
        if (!buffered && incoming.Reader.Count < PrebufferFrames)
            return null;
        buffered = incoming.Reader.TryRead(out byte[]? frame);
        return frame;
    }

    public bool SendFrame(byte[] frame) => outgoing.Writer.TryWrite(frame);

    public void Abort() => socket.Abort();

    public async Task RunAsync(CancellationTokenSource stop)
    {
        Task receive = ReceiveAsync(stop.Token);
        Task send = SendAsync(stop.Token);
        try
        {
            await Task.WhenAny(receive, send);
            await stop.CancelAsync();
            // Abort also unblocks a peer that stopped reading.
            socket.Abort();
            await Task.WhenAll(receive, send);
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException or InvalidDataException)
        {
            // A disconnected or malformed endpoint only affects its own slot.
        }
    }

    private async Task ReceiveAsync(CancellationToken token)
    {
        while (true)
        {
            var frame = new byte[PcmWebSocket.BytesPerFrame];
            if (!await PcmWebSocket.ReceiveAsync(socket, frame, token))
                return;
            if (!incoming.Writer.TryWrite(frame))
                throw new InvalidDataException("PCM 发送速率超过音线桥的缓冲区容量。");
        }
    }

    private async Task SendAsync(CancellationToken token)
    {
        await foreach (byte[] frame in outgoing.Reader.ReadAllAsync(token))
            await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, token);
    }

    private static Channel<byte[]> CreateQueue() => Channel.CreateBounded<byte[]>(new BoundedChannelOptions(24)
    {
        SingleReader = true,
        SingleWriter = true,
    });
}
