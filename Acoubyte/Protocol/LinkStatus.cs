namespace Acoubyte.Protocol;

public sealed record LinkStatus(LinkStatus.Phase State, string Detail, byte TransmitProfile, byte ReceiveProfile,
    double? Impairment, double TransmitBitsPerSecond, double ReceiveBitsPerSecond, int Corrections, int Retries,
    int Queued, string? Fingerprint, bool PasswordAuthenticated, string? Error)
{
    public enum Phase
    {
        Idle,
        Listening,
        Discovering,
        Authenticating,
        Probing,
        Negotiating,
        Online,
        Closing,
    }

    public bool Connected => State is Phase.Online or Phase.Closing;

    public bool Busy => State is not (Phase.Idle or Phase.Listening);

    public int TransmitCarrierHz { get; init; }

    public int ReceiveCarrierHz { get; init; }

    public Guid? ConversationId { get; init; }
}
