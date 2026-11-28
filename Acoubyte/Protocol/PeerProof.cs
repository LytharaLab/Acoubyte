using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Acoubyte.Protocol;

public sealed record PeerProof(string PublicKey, string Signature, string Transcript, bool IsCaller)
{
    internal static int Size => Ed25519PublicKeyParameters.KeySize + Ed25519PrivateKeyParameters.SignatureSize;

    [JsonIgnore]
    public string Fingerprint => FingerprintOf(Convert.FromHexString(PublicKey));

    internal static string FingerprintOf(ReadOnlySpan<byte> publicKey) =>
        Convert.ToHexString(SHA256.HashData(publicKey));

    internal static string NormalizeFingerprint(string input)
    {
        string hex = string.Concat(input.Where(character => !char.IsWhiteSpace(character) && character != '-'));
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit))
            throw new FormatException("账号指纹必须包含 64 位十六进制字符。");
        return hex.ToUpperInvariant();
    }

    internal static byte[] SigningInput(ReadOnlySpan<byte> transcript, bool caller) =>
        [.. "Acoubyte/signed-account/v1"u8, caller ? (byte)1 : (byte)2, .. transcript];

    internal static PeerProof? Verify(ReadOnlySpan<byte> wire, ReadOnlySpan<byte> transcript, bool caller)
    {
        if (wire.Length != Size || transcript.Length != 32)
            return null;
        byte[] publicKey = wire[..Ed25519PublicKeyParameters.KeySize].ToArray();
        byte[] signature = wire[Ed25519PublicKeyParameters.KeySize..].ToArray();
        byte[] input = SigningInput(transcript, caller);
        try
        {
            if (Ed25519.ValidatePublicKeyFullExport(publicKey) is not { } point)
                return null;
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(point));
            verifier.BlockUpdate(input, 0, input.Length);
            return verifier.VerifySignature(signature)
                ? new PeerProof(Convert.ToHexString(publicKey), Convert.ToHexString(signature), Convert.ToHexString(transcript), caller)
                : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    internal bool IsValid()
    {
        try
        {
            return Verify([.. Convert.FromHexString(PublicKey), .. Convert.FromHexString(Signature)],
                Convert.FromHexString(Transcript), IsCaller) is not null;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
