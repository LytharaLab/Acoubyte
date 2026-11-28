using System.Runtime.Versioning;
using System.Security.Cryptography;
using Acoubyte.Storage;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Acoubyte.Protocol;

internal sealed class SigningAccount
{
    private const string Purpose = "Ed25519 account version 1";
    private readonly Ed25519PrivateKeyParameters key;
    private readonly byte[] publicKey;

    internal SigningAccount(byte[] seed)
    {
        key = new Ed25519PrivateKeyParameters(seed, 0);
        publicKey = key.GeneratePublicKey().GetEncoded();
    }

    public string Fingerprint => PeerProof.FingerprintOf(publicKey);

    public string PublicKey => Convert.ToHexString(publicKey);

    [SupportedOSPlatform("windows")]
    public static SigningAccount Open(string root)
    {
        string path = Path.Combine(root, "account.v1.key");
        return LocalFiles.Synchronize(path, () =>
        {
            bool create = !File.Exists(path);
            byte[] seed = create ? RandomNumberGenerator.GetBytes(Ed25519PrivateKeyParameters.KeySize)
                : UserSecrets.Unprotect(File.ReadAllBytes(path), Purpose);
            try
            {
                if (seed.Length != Ed25519PrivateKeyParameters.KeySize)
                    throw new InvalidDataException("本机账号密钥长度无效。");
                var account = new SigningAccount(seed);
                if (create)
                {
                    byte[] protectedSeed = UserSecrets.Protect(seed, Purpose);
                    LocalFiles.Write(path, stream => stream.Write(protectedSeed), overwrite: false);
                }

                return account;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(seed);
            }
        });
    }

    public byte[] Sign(ReadOnlySpan<byte> transcript, bool caller)
    {
        byte[] input = PeerProof.SigningInput(transcript, caller);
        var signer = new Ed25519Signer();
        signer.Init(true, key);
        signer.BlockUpdate(input, 0, input.Length);
        return [.. publicKey, .. signer.GenerateSignature()];
    }
}
