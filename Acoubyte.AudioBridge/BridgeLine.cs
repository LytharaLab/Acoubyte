namespace Acoubyte.AudioBridge;

internal sealed class BridgeLine(int id, BridgeEndpoint a, BridgeEndpoint b)
{
    private readonly BridgeDirection ab = new();
    private readonly BridgeDirection ba = new();

    public BridgeEndpoint A { get; } = a;

    public BridgeEndpoint B { get; } = b;

    public BridgeDirection? FindDirection(string direction) => direction switch
    {
        "a-to-b" => ab,
        "b-to-a" => ba,
        _ => null,
    };

    public object Snapshot() => new { id, a = A.Snapshot(), b = B.Snapshot(), aToB = ab.Snapshot(), bToA = ba.Snapshot() };

    public void Tick()
    {
        var left = A.Peer;
        var right = B.Peer;
        ab.Tick(left, right);
        ba.Tick(right, left);
    }
}
