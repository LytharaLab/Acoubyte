using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.EC;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC.Multiplier;
using ECPoint = Org.BouncyCastle.Math.EC.ECPoint;

namespace Acoubyte.Protocol;

internal sealed class KeyAgreement : IDisposable
{
    public const int PublicSize = 33;
    public const int ProofSize = 24;
    private static readonly Org.BouncyCastle.Asn1.X9.X9ECParameters Group = CustomNamedCurves.GetByName("secp256r1");
    private static readonly ECPoint M = Group.Curve.DecodePoint(Convert.FromHexString(
        "02886E2F97ACE46E55BA9DD7242579F2993B64E16EF3DCAB95AFD497333D8FA12F"));
    private static readonly ECPoint N = Group.Curve.DecodePoint(Convert.FromHexString(
        "03D8BBD6C639C62937B04D997F38C3770719C629D7014D49A24B4F98BAA1292B49"));

    private readonly bool caller;
    private readonly ECDiffieHellman? ecdh;
    private readonly BigInteger? scalar;
    private readonly byte[]? word;
    private readonly ECPoint? peerMask;
    private readonly byte[] ids = new byte[16];

    public KeyAgreement(bool caller, ulong callerId, ulong answererId, string password)
    {
        this.caller = caller;
        BinaryPrimitives.WriteUInt64LittleEndian(ids, callerId);
        BinaryPrimitives.WriteUInt64LittleEndian(ids.AsSpan(8), answererId);
        if (password.Length == 0)
        {
            ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            ECParameters parameters = ecdh.ExportParameters(false);
            Public = new byte[PublicSize];
            Public[0] = (byte)(2 | (parameters.Q.Y![^1] & 1));
            parameters.Q.X!.CopyTo(Public, 1);
            return;
        }

        byte[] passwordBytes = Encoding.UTF8.GetBytes(password.Normalize());
        byte[] stretched = Rfc2898DeriveBytes.Pbkdf2(passwordBytes.AsSpan(), [.."Acoubyte/1 SPAKE2 P-256"u8, ..ids],
            310_000, HashAlgorithmName.SHA256, 48);
        try
        {
            BigInteger w = new BigInteger(1, stretched).Mod(Group.N.Subtract(BigInteger.One)).Add(BigInteger.One);
            word = new byte[32];
            byte[] encoded = w.ToByteArrayUnsigned();
            encoded.CopyTo(word, 32 - encoded.Length);
            CryptographicOperations.ZeroMemory(encoded);
            var bytes = new byte[32];
            do
            {
                RandomNumberGenerator.Fill(bytes);
                scalar = new BigInteger(1, bytes);
            }
            while (scalar.SignValue == 0 || scalar.CompareTo(Group.N) >= 0);

            CryptographicOperations.ZeroMemory(bytes);
            ECPoint mask = BlindMultiply(caller ? M : N, w);
            peerMask = BlindMultiply(caller ? N : M, w);
            Public = BlindMultiply(Group.G, scalar).Add(mask).GetEncoded(true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(stretched);
        }
    }

    public byte[] Public { get; }

    public SessionCipher Complete(ReadOnlySpan<byte> remote, byte[] select, byte[] key)
    {
        if (remote.Length != PublicSize || remote[0] is not (2 or 3))
            throw new CryptographicException("Invalid public key.");

        ECPoint other = Group.Curve.DecodePoint(remote.ToArray()).Normalize();
        byte[] context = SHA256.HashData([.."Acoubyte/1 key exchange"u8, ..select, ..key]);
        if (ecdh is not null)
        {
            using var peer = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new System.Security.Cryptography.ECPoint
                {
                    X = other.AffineXCoord.GetEncoded(),
                    Y = other.AffineYCoord.GetEncoded(),
                },
            });
            byte[] shared = ecdh.DeriveRawSecretAgreement(peer.PublicKey);
            try
            {
                return new SessionCipher(caller, shared, context, [], []);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(shared);
            }
        }

        ECPoint unmasked = other.Subtract(peerMask!);
        if (unmasked.IsInfinity)
            throw new CryptographicException("Invalid masked key.");
        ECPoint own = Group.Curve.DecodePoint(Public);
        byte[] pointA = (caller ? own : other).GetEncoded(false);
        byte[] pointB = (caller ? other : own).GetEncoded(false);
        byte[] pointK = BlindMultiply(unmasked, scalar!).GetEncoded(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        Append(hash, ids.AsSpan(0, 8));
        Append(hash, ids.AsSpan(8, 8));
        Append(hash, pointA);
        Append(hash, pointB);
        Append(hash, pointK);
        Append(hash, word!);
        byte[] secret = hash.GetHashAndReset();

        Span<byte> confirmationKeys = stackalloc byte[64];
        HKDF.DeriveKey(HashAlgorithmName.SHA512, secret.AsSpan(32), confirmationKeys, default,
            [.."ConfirmationKeys"u8, ..context]);
        using var first = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA512, confirmationKeys[..32]);
        using var second = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA512, confirmationKeys[32..]);
        foreach (var mac in new[] { first, second })
        {
            Append(mac, ids.AsSpan(0, 8));
            Append(mac, ids.AsSpan(8, 8));
            Append(mac, pointA);
            Append(mac, pointB);
            Append(mac, pointK);
            Append(mac, word!);
        }

        byte[] a = first.GetHashAndReset();
        byte[] b = second.GetHashAndReset();
        try
        {
            return new SessionCipher(caller, secret.AsSpan(0, 32), context,
                (caller ? a : b).AsSpan(0, ProofSize), (caller ? b : a).AsSpan(0, ProofSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pointK);
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(confirmationKeys);
            CryptographicOperations.ZeroMemory(a);
            CryptographicOperations.ZeroMemory(b);
        }
    }

    public void Dispose()
    {
        ecdh?.Dispose();
        if (word is not null)
            CryptographicOperations.ZeroMemory(word);
    }

    private static ECPoint BlindMultiply(ECPoint point, BigInteger factor)
    {
        // P-256 has cofactor one. Adding a random multiple of the order preserves the point.
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        bytes[0] |= 0x80;
        BigInteger blinded = new BigInteger(1, bytes.ToArray()).Multiply(Group.N).Add(factor);
        return new WNafL2RMultiplier().Multiply(point, blinded);
    }

    private static void Append(IncrementalHash hash, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(length, (ulong)value.Length);
        hash.AppendData(length);
        hash.AppendData(value);
    }
}
