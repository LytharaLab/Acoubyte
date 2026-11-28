using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Acoubyte.Protocol;

internal sealed class SigningAccount
{
    private readonly Ed25519PrivateKeyParameters key;
    private readonly byte[] publicKey;

    internal SigningAccount(byte[] seed)
    {
        if (seed.Length != Ed25519PrivateKeyParameters.KeySize)
            throw new ArgumentException("账号种子必须为 32 字节。", nameof(seed));
        key = new Ed25519PrivateKeyParameters(seed, 0);
        publicKey = key.GeneratePublicKey().GetEncoded();
    }

    public string Fingerprint => PeerProof.FingerprintOf(publicKey);

    public string PublicKey => Convert.ToHexString(publicKey);

    public byte[] Sign(ReadOnlySpan<byte> transcript, bool caller)
    {
        byte[] input = PeerProof.SigningInput(transcript, caller);
        var signer = new Ed25519Signer();
        signer.Init(true, key);
        signer.BlockUpdate(input, 0, input.Length);
        return [.. publicKey, .. signer.GenerateSignature()];
    }
}
