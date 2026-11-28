using System.Buffers.Binary;
using System.Text;

namespace Acoubyte.Protocol;

internal sealed class TextTransfer(MessageStore store) : IDisposable
{
    private const int ChunkHeader = 9;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Queue<MessageStore.TextMessage> pending = new();
    private FileStream? outgoing;
    private FileStream? incoming;
    private Decoder? decoder;
    private Guid incomingId;
    private ulong sent;
    private ulong received;
    private byte[]? unconfirmed;

    public event Action<MessageStore.TextMessage>? Delivered;

    public event Action<MessageStore.TextMessage>? Arrived;

    public event Action<MessageStore.TextMessage>? Failed;

    public ulong Acknowledgment => received;

    public int Queued => pending.Count;

    public bool IncomingIncomplete => incoming is not null;

    public void Enqueue(MessageStore.TextMessage message) => pending.Enqueue(message);

    public byte[] Next(int capacity)
    {
        if (unconfirmed is not null)
            return unconfirmed;
        if (pending.Count == 0)
            return [];

        outgoing ??= File.OpenRead(pending.Peek().Path);
        bool start = outgoing.Position == 0;
        int count = (int)Math.Min(outgoing.Length - outgoing.Position, capacity);
        unconfirmed = new byte[ChunkHeader + count];
        outgoing.ReadExactly(unconfirmed.AsSpan(ChunkHeader));
        bool end = outgoing.Position == outgoing.Length;
        BinaryPrimitives.WriteUInt64LittleEndian(unconfirmed, checked(++sent));
        unconfirmed[8] = (byte)((start ? 1 : 0) | (end ? 2 : 0));
        return unconfirmed;
    }

    public int Confirm(ulong ack)
    {
        if (unconfirmed is null || ack != sent)
            return 0;

        byte[] chunk = unconfirmed;
        unconfirmed = null;
        if ((chunk[8] & 2) != 0)
        {
            outgoing!.Dispose();
            outgoing = null;
            Delivered?.Invoke(pending.Dequeue());
        }

        return chunk.Length - ChunkHeader;
    }

    public int Accept(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length == 0)
            return 0;
        if (chunk.Length < ChunkHeader || chunk[8] > 3)
            throw new InvalidDataException("对端发来了无效文本分片。");

        ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(chunk);
        if (sequence <= received)
            return 0;
        bool start = (chunk[8] & 1) != 0;
        bool end = (chunk[8] & 2) != 0;
        if (sequence != checked(received + 1) || start != (incoming is null))
            throw new InvalidDataException("对端文本分片顺序不一致，无法继续传输。");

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
        if (incoming is not null)
        {
            incoming.Dispose();
            File.Delete(store.NewPath(incomingId));
        }

        while (pending.TryDequeue(out MessageStore.TextMessage? message))
            Failed?.Invoke(message);
    }
}
