using System.Net.WebSockets;
using Acoubyte.Audio;

namespace Acoubyte.AudioBridge;

internal sealed class BridgeEndpoint(int port, string url)
{
    private BridgePeer? peer;
    private int reserved;

    public int Port { get; } = port;

    public BridgePeer? Peer => Volatile.Read(ref peer);

    public object Snapshot() => new { port = Port, url, connected = Peer is not null };

    public async Task AcceptAsync(HttpContext context, CancellationToken stoppingToken)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            return;
        }
        if (context.Request.Headers.ContainsKey("Origin"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!context.WebSockets.WebSocketRequestedProtocols.Contains(PcmWebSocket.Subprotocol, StringComparer.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (Interlocked.CompareExchange(ref reserved, 1, 0) != 0)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        try
        {
            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(PcmWebSocket.Subprotocol);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, context.RequestAborted);
            var current = new BridgePeer(socket);
            Volatile.Write(ref peer, current);
            await current.RunAsync(stop);
        }
        finally
        {
            Volatile.Write(ref peer, null);
            Volatile.Write(ref reserved, 0);
        }
    }
}
