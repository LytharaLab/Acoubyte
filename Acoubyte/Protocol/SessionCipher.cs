using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Acoubyte.Protocol;

internal sealed class SessionCipher : IDisposable
{
    private const int HeaderSize = 17;
    private const int TagSize = 16;
    public const int PacketOverhead = HeaderSize + TagSize;
    private readonly AesGcm tx;
    private readonly AesGcm rx;
    private readonly bool caller;
    private readonly ulong sessionId;
    private readonly byte[] txProof;
    private readonly byte[] rxProof;
    private ulong sent;
    private ulong received;

    public SessionCipher(bool caller, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> context,
        ReadOnlySpan<byte> localProof, ReadOnlySpan<byte> remoteProof)
    {
        this.caller = caller;
        txProof = localProof.ToArray();
        rxProof = remoteProof.ToArray();
        Transcript = context.ToArray();
        sessionId = BinaryPrimitives.ReadUInt64LittleEndian(context);
        Span<byte> keys = stackalloc byte[70];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, keys, context, "Acoubyte/1 directional keys and fingerprint"u8);
        tx = new AesGcm(caller ? keys[..32] : keys.Slice(32, 32), TagSize);
        rx = new AesGcm(caller ? keys.Slice(32, 32) : keys[..32], TagSize);
        Fingerprint = string.Join(' ', Convert.ToHexString(keys.Slice(64, 2)), Convert.ToHexString(keys.Slice(66, 2)),
            Convert.ToHexString(keys.Slice(68, 2)));
        CryptographicOperations.ZeroMemory(keys);
    }

    public string Fingerprint { get; }

    public ReadOnlySpan<byte> Proof => txProof;

    public ReadOnlyMemory<byte> Transcript { get; }

    public bool Verify(ReadOnlySpan<byte> proof) => CryptographicOperations.FixedTimeEquals(proof, rxProof);

    public byte[] Seal(Wire.Kind kind, ReadOnlySpan<byte> body)
    {
        var packet = new byte[HeaderSize + TagSize + body.Length];
        packet[0] = (byte)((byte)kind | (caller ? 0 : Wire.Direction));
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(1), sessionId);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(9), checked(++sent));
        Span<byte> nonce = stackalloc byte[12];
        Nonce(packet, nonce);
        tx.Encrypt(nonce, body, packet.AsSpan(HeaderSize, body.Length), packet.AsSpan(^TagSize), packet.AsSpan(0, HeaderSize));
        return packet;
    }

    public bool IsIncoming(ReadOnlySpan<byte> packet) => packet.Length >= HeaderSize + TagSize
        && (packet[0] & Wire.Direction) == (caller ? Wire.Direction : 0)
        && BinaryPrimitives.ReadUInt64LittleEndian(packet[1..]) == sessionId;

    public bool TryOpen(byte[] packet, out byte[] body)
    {
        body = [];
        if (!IsIncoming(packet))
            return false;
        ulong counter = BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(9));
        if (counter <= received)
            return false;
        var candidate = new byte[packet.Length - HeaderSize - TagSize];
        Span<byte> nonce = stackalloc byte[12];
        Nonce(packet, nonce);
        try
        {
            rx.Decrypt(nonce, packet.AsSpan(HeaderSize, candidate.Length), packet.AsSpan(^TagSize), candidate,
                packet.AsSpan(0, HeaderSize));
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }

        received = counter;
        body = candidate;
        return true;
    }

    public void Dispose()
    {
        tx.Dispose();
        rx.Dispose();
        CryptographicOperations.ZeroMemory(txProof);
        CryptographicOperations.ZeroMemory(rxProof);
    }

    private static void Nonce(ReadOnlySpan<byte> packet, Span<byte> nonce)
    {
        "ACB1"u8.CopyTo(nonce);
        packet.Slice(9, 8).CopyTo(nonce[4..]);
    }
}
