using System.Buffers.Binary;
using System.Text;

namespace Acoubyte.Protocol;

internal sealed class TextTransfer(MessageStore store) : IDisposable
{
    private const int ChunkHeader = 9;
    private const byte Start = 1;
    private const byte End = 2;
    private const byte Abort = 4;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Queue<MessageStore.TextMessage> pending = new();
    private FileStream? outgoing;
    private FileStream? incoming;
    private Decoder? decoder;
    private Guid incomingId;
    private ulong sent;
    private ulong received;
    private byte[]? unconfirmed;
    private long confirmedBytes;
    private MessageSendProgress? lastCompleted;
    private bool cancelRequested;

    public event Action<MessageStore.TextMessage>? Delivered;

    public event Action<MessageStore.TextMessage>? Arrived;

    public event Action<MessageStore.TextMessage>? Failed;

    public event Action<MessageStore.TextMessage>? Cancelled;

    public ulong Acknowledgment => received;

    public int Queued => pending.Count;

    public bool SupportsCancellation { get; set; }

    public MessageSendProgress? SendProgress => pending.TryPeek(out var message)
        ? new MessageSendProgress(message.Id, confirmedBytes, message.ByteCount,
            cancelRequested ? MessageSendState.Cancelling : MessageSendState.Sending, CanCancel)
        : lastCompleted;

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
            BinaryPrimitives.WriteUInt64LittleEndian(unconfirmed, checked(++sent));
            unconfirmed[8] = Abort;
            return unconfirmed;
        }

        outgoing ??= File.OpenRead(pending.Peek().Path);
        bool start = outgoing.Position == 0;
        int count = (int)Math.Min(outgoing.Length - outgoing.Position, capacity);
        unconfirmed = new byte[ChunkHeader + count];
        outgoing.ReadExactly(unconfirmed.AsSpan(ChunkHeader));
        bool end = outgoing.Position == outgoing.Length;
        BinaryPrimitives.WriteUInt64LittleEndian(unconfirmed, checked(++sent));
        unconfirmed[8] = (byte)((start ? Start : 0) | (end ? End : 0));
        return unconfirmed;
    }

    public int Confirm(ulong ack)
    {
        if (unconfirmed is null || ack != sent)
            return 0;

        byte[] chunk = unconfirmed;
        unconfirmed = null;
        int payload = chunk.Length - ChunkHeader;
        confirmedBytes += payload;
        if (chunk[8] == Abort)
            Complete(MessageSendState.Cancelled);
        else if ((chunk[8] & End) != 0)
            Complete(MessageSendState.Delivered);

        return payload;
    }

    public int Accept(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length == 0)
            return 0;
        if (chunk.Length < ChunkHeader || chunk[8] > Abort
            || (chunk[8] == Abort && (!SupportsCancellation || chunk.Length != ChunkHeader)))
            throw new InvalidDataException("对端发来了无效文本分片。");

        ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(chunk);
        if (sequence <= received)
            return 0;
        bool start = (chunk[8] & Start) != 0;
        bool end = (chunk[8] & End) != 0;
        if (sequence != checked(received + 1) || start != (incoming is null))
            throw new InvalidDataException("对端文本分片顺序不一致，无法继续传输。");

        if (chunk[8] == Abort)
        {
            DiscardIncoming();
            received = sequence;
            return 0;
        }

        if (start)
        {
            incomingId = Guid.NewGuid();
            incoming = new FileStream(store.NewPath(incomingId), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            decoder = Utf8.GetDecoder();
        }

        Span<char> verified = stackalloc char[chunk.Length - ChunkHeader + 2];
        decoder!.GetChars(chunk[ChunkHeader..], verified, flush: end);
        incoming!.Write(chunk[ChunkHeader..]);
        received = sequence;
        if (end)
        {
            incoming.Dispose();
            incoming = null;
            decoder = null;
            Arrived?.Invoke(store.Finish(incomingId, false));
        }

        return chunk.Length - ChunkHeader;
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
        var message = pending.Dequeue();
        lastCompleted = new MessageSendProgress(message.Id, confirmedBytes, message.ByteCount, state, false);
        confirmedBytes = 0;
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
        File.Delete(store.NewPath(incomingId));
    }
}
