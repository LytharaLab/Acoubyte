using System.Buffers.Binary;
using System.Text;

namespace Acoubyte.Protocol;

internal sealed class TextTransfer(MessageStore store) : IDisposable
{
    public const int ChunkHeader = 9;
    private const byte Start = 1;
    private const byte End = 2;
    private const byte Abort = 4;
    private const byte Attachment = 8;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Queue<MessageStore.TextMessage> pending = new();
    private FileStream? outgoing;
    private ReadOnlyMemory<byte> outgoingHeader;
    private FileStream? incoming;
    private AttachmentHeader? incomingHeader;
    private Decoder? decoder;
    private Guid incomingId;
    private ulong sent;
    private ulong received;
    private byte[]? unconfirmed;
    private int unconfirmedBodyBytes;
    private int confirmedChunks;
    private long confirmedBytes;
    private MessageSendProgress? lastCompleted;
    private SendDetails lastCompletedDetails;
    private bool cancelRequested;

    public event Action<MessageStore.TextMessage>? Delivered;

    public event Action<MessageStore.TextMessage>? Arrived;

    public event Action<MessageStore.TextMessage>? Failed;

    public event Action<MessageStore.TextMessage>? Cancelled;

    public ulong Acknowledgment => received;

    public int Queued => pending.Count;

    public bool AwaitingAcknowledgment => unconfirmed is not null;

    public byte[]? PendingChunk => unconfirmed;

    public int RemainingFileHeaderBytes => outgoingHeader.Length;

    public bool SupportsCancellation { get; set; }

    public bool SupportsFiles { get; set; }

    public MessageSendProgress? SendProgress => pending.TryPeek(out var message)
        ? new MessageSendProgress(message.Id, confirmedBytes, message.ByteCount,
            cancelRequested ? MessageSendState.Cancelling : MessageSendState.Sending, CanCancel)
        : lastCompleted;

    public SendDetails Details => pending.TryPeek(out var message)
        ? new SendDetails(confirmedChunks, message.FileName,
            unconfirmed is null ? null : new OutgoingChunk(confirmedChunks + 1, unconfirmedBodyBytes, unconfirmed[8] == Abort))
        : lastCompletedDetails;

    public bool IncomingIncomplete => incoming is not null;

    public void Enqueue(MessageStore.TextMessage message) => pending.Enqueue(message);

    private bool CanCancel => !cancelRequested && (outgoing is null
        || (SupportsCancellation && (unconfirmed is null || (unconfirmed[8] & End) == 0)));

    public bool Cancel(Guid id)
    {
        if (!pending.TryPeek(out var message) || message.Id != id || !CanCancel)
            return false;
        if (outgoing is null)
            Complete(MessageSendState.Cancelled);
        else
            cancelRequested = true;
        return true;
    }

    public byte[] Next(int capacity)
    {
        if (unconfirmed is not null)
            return unconfirmed;
        if (pending.Count == 0)
            return [];

        if (cancelRequested)
        {
            unconfirmed = new byte[ChunkHeader];
            unconfirmedBodyBytes = 0;
            BinaryPrimitives.WriteUInt64LittleEndian(unconfirmed, checked(++sent));
            unconfirmed[8] = Abort;
            return unconfirmed;
        }

        bool start = outgoing is null;
        var message = pending.Peek();
        if (start)
        {
            outgoing = File.OpenRead(message.Path);
            if (message.FileName is { } fileName)
                outgoingHeader = AttachmentHeader.Encode(fileName, outgoing.Length);
        }

        int headerBytes = Math.Min(capacity, outgoingHeader.Length);
        unconfirmedBodyBytes = (int)Math.Min(outgoing!.Length - outgoing.Position, capacity - headerBytes);
        unconfirmed = new byte[ChunkHeader + headerBytes + unconfirmedBodyBytes];
        outgoingHeader.Span[..headerBytes].CopyTo(unconfirmed.AsSpan(ChunkHeader));
        outgoingHeader = outgoingHeader[headerBytes..];
        outgoing.ReadExactly(unconfirmed.AsSpan(ChunkHeader + headerBytes));
        bool end = outgoingHeader.IsEmpty && outgoing.Position == outgoing.Length;
        BinaryPrimitives.WriteUInt64LittleEndian(unconfirmed, checked(++sent));
        unconfirmed[8] = (byte)((start ? Start : 0) | (end ? End : 0)
            | (start && message.FileName is not null ? Attachment : 0));
        return unconfirmed;
    }

    public int Confirm(ulong ack)
    {
        if (unconfirmed is null || ack != sent)
            return 0;

        byte[] chunk = unconfirmed;
        unconfirmed = null;
        int payload = unconfirmedBodyBytes;
        confirmedBytes += payload;
        if (chunk[8] == Abort)
            Complete(MessageSendState.Cancelled);
        else
        {
            confirmedChunks++;
            if ((chunk[8] & End) != 0)
                Complete(MessageSendState.Delivered);
        }

        return payload;
    }

    public int Accept(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length == 0)
            return 0;
        if (chunk.Length < ChunkHeader)
            throw new InvalidDataException("对端发来了无效消息分片。");

        byte flags = chunk[8];
        bool attachment = flags is (Start | Attachment) or (Start | End | Attachment);
        if (flags > (Start | End)
            && !(attachment && SupportsFiles)
            && !(flags == Abort && SupportsCancellation && chunk.Length == ChunkHeader))
            throw new InvalidDataException("对端发来了无效消息分片。");

        ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(chunk);
        if (sequence <= received)
            return 0;
        bool start = (flags & Start) != 0;
        bool end = (flags & End) != 0;
        if (sequence != checked(received + 1) || start != (incoming is null))
            throw new InvalidDataException("对端消息分片顺序不一致，无法继续传输。");

        if (flags == Abort)
        {
            DiscardIncoming();
            received = sequence;
            return 0;
        }

        if (start)
        {
            incomingId = Guid.NewGuid();
            incoming = new FileStream(store.NewPath(incomingId, attachment), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            if (attachment)
                incomingHeader = new AttachmentHeader();
            else
                decoder = Utf8.GetDecoder();
        }

        ReadOnlySpan<byte> payload = chunk[ChunkHeader..];
        if (incomingHeader is { } header)
        {
            payload = header.Read(payload);
            if (header.FileName is null ? end : !MatchesLength(header, incoming!.Position, payload.Length, end))
                throw new InvalidDataException("收到的文件大小与对端声明不符。");
        }
        else
        {
            Span<char> verified = stackalloc char[payload.Length + 2];
            decoder!.GetChars(payload, verified, flush: end);
        }

        incoming!.Write(payload);
        if (end)
        {
            incoming.Dispose();
            incoming = null;
            decoder = null;
            string? fileName = incomingHeader?.FileName;
            incomingHeader = null;
            Arrived?.Invoke(fileName is null ? store.Finish(incomingId, false) : store.FinishAttachment(incomingId, fileName));
        }

        received = sequence;
        return payload.Length;
    }

    public void Dispose()
    {
        outgoing?.Dispose();
        DiscardIncoming();

        while (pending.TryDequeue(out MessageStore.TextMessage? message))
            Failed?.Invoke(message);
    }

    private void Complete(MessageSendState state)
    {
        outgoing?.Dispose();
        outgoing = null;
        outgoingHeader = default;
        var message = pending.Dequeue();
        lastCompleted = new MessageSendProgress(message.Id, confirmedBytes, message.ByteCount, state, false);
        lastCompletedDetails = new SendDetails(confirmedChunks, message.FileName, null);
        confirmedBytes = 0;
        confirmedChunks = 0;
        cancelRequested = false;
        if (state == MessageSendState.Cancelled)
            Cancelled?.Invoke(message);
        else
            Delivered?.Invoke(message);
    }

    private void DiscardIncoming()
    {
        if (incoming is null)
            return;
        incoming.Dispose();
        incoming = null;
        decoder = null;
        File.Delete(store.NewPath(incomingId, incomingHeader is not null));
        incomingHeader = null;
    }

    private static bool MatchesLength(AttachmentHeader header, long position, int bytes, bool end)
    {
        long remaining = header.FileLength - position;
        return bytes <= remaining && end == (bytes == remaining);
    }
}
