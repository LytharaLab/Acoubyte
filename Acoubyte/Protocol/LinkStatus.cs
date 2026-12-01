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

    internal double? InterferencePercent => Impairment is { } value ? Math.Clamp(200 * value, 0, 100) : null;

    public int TransmitCarrierHz { get; init; }

    public int ReceiveCarrierHz { get; init; }

    public Guid? ConversationId { get; init; }

    public MessageSendProgress? SendProgress { get; init; }

    internal SendDetails? SendDetails { get; init; }

    internal LinkActivity? Activity { get; init; }

    public bool SupportsFileTransfer { get; init; }

    public bool BurstMode { get; init; }

    public bool FullDuplex { get; init; }
}

public readonly record struct MessageSendProgress(Guid MessageId, long ConfirmedBytes, long TotalBytes,
    MessageSendState State, bool CanCancel);

public enum MessageSendState
{
    Sending,
    Cancelling,
    Delivered,
    Cancelled,
}
