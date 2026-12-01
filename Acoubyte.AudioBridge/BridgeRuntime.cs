using Acoubyte.Audio;

namespace Acoubyte.AudioBridge;

internal sealed class BridgeRuntime : BackgroundService
{
    public BridgeRuntime(BridgeOptions options)
    {
        Lines = options.PcmPorts.Chunk(2).Select((ports, index) => new BridgeLine(index + 1,
            new BridgeEndpoint(ports[0], options.EndpointUrl(ports[0])),
            new BridgeEndpoint(ports[1], options.EndpointUrl(ports[1])))).ToArray();
        Endpoints = Lines.SelectMany(line => new[] { line.A, line.B }).ToDictionary(endpoint => endpoint.Port);
    }

    public BridgeLine[] Lines { get; }

    public IReadOnlyDictionary<int, BridgeEndpoint> Endpoints { get; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var clock = new PeriodicTimer(TimeSpan.FromMilliseconds(PcmWebSocket.FrameMilliseconds));
        try
        {
            while (await clock.WaitForNextTickAsync(stoppingToken))
            {
                foreach (BridgeLine line in Lines)
                    line.Tick();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
