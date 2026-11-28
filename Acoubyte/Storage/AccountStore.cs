using System.Runtime.Versioning;
using System.Security.Cryptography;
using Acoubyte.Protocol;

namespace Acoubyte.Storage;

[SupportedOSPlatform("windows")]
internal sealed class AccountStore(string root)
{
    internal const int SeedSize = 32;
    private const int FormatVersion = 1;
    private const string LegacyPurpose = "Ed25519 account version 1";
    private const string LegacyFileName = "account.v1.key";
    private const string FileName = "account.v1.json";
    private readonly string configPath = Path.Combine(root, FileName);
    private readonly string legacyPath = Path.Combine(root, LegacyFileName);

    internal sealed record Account(SigningAccount Signing, string Seed, string DefaultSeed)
    {
        public bool IsMachineDefault => string.Equals(Seed, DefaultSeed, StringComparison.Ordinal);

        public string Fingerprint => Signing.Fingerprint;

        public string PublicKey => Signing.PublicKey;
    }

    public Account Open() => LocalFiles.Synchronize(configPath, () => CreateFrom(LoadConfiguration()));

    public Account UseSeed(string input) => LocalFiles.Synchronize(configPath, () =>
    {
        Configuration config = LoadConfiguration();
        byte[] seed = ParseSeed(input);
        try
        {
            string hex = Convert.ToHexString(seed);
            Configuration updated = config with { Seed = hex };
            LocalFiles.Write(configPath, updated);
            return Create(seed, updated.DefaultSeed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    });

    public Account Reset() => LocalFiles.Synchronize(configPath, () =>
    {
        Configuration config = LoadConfiguration();
        if (config.Seed == config.DefaultSeed)
            return CreateFrom(config);
        byte[] seed = ParseSeed(config.DefaultSeed);
        try
        {
            Configuration restored = config with { Seed = config.DefaultSeed };
            LocalFiles.Write(configPath, restored);
            return Create(seed, restored.DefaultSeed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    });

    internal static string NormalizeSeed(string input)
    {
        byte[] seed = ParseSeed(input);
        try
        {
            return Convert.ToHexString(seed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    private static byte[] ParseSeed(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        string trimmed = input.Trim();
        string candidate = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        string compact = string.Concat(candidate.Where(character =>
            !char.IsWhiteSpace(character) && character is not '-' and not ':'));
        if (compact.Length == SeedSize * 2 && compact.All(Uri.IsHexDigit))
            return Convert.FromHexString(compact);

        try
        {
            byte[] decoded = Convert.FromBase64String(trimmed);
            if (decoded.Length == SeedSize)
                return decoded;
            CryptographicOperations.ZeroMemory(decoded);
        }
        catch (FormatException)
        {
        }

        throw new FormatException("账号种子必须为 32 字节，请输入 64 位十六进制或 Base64。");
    }

    private static Account CreateFrom(Configuration config)
    {
        byte[] seed = ParseSeed(config.Seed);
        try
        {
            return Create(seed, config.DefaultSeed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    private static Account Create(byte[] seed, string defaultSeed) =>
        new(new SigningAccount(seed), Convert.ToHexString(seed), defaultSeed);

    private Configuration LoadConfiguration() => File.Exists(configPath) ? ReadConfiguration() : Provision();

    private Configuration ReadConfiguration()
    {
        Configuration stored = LocalFiles.Read<Configuration>(configPath);
        if (stored.Version != FormatVersion)
            throw new InvalidDataException($"账号种子配置版本 {stored.Version} 不受支持。");
        if (string.IsNullOrWhiteSpace(stored.DefaultSeed) || string.IsNullOrWhiteSpace(stored.Seed))
            throw new InvalidDataException("账号种子配置缺少种子。");
        try
        {
            return new Configuration(FormatVersion, NormalizeSeed(stored.DefaultSeed), NormalizeSeed(stored.Seed));
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException($"账号种子配置无效。{exception.Message}", exception);
        }
    }

    private Configuration Provision()
    {
        byte[] seed = File.Exists(legacyPath) ? ReadLegacySeed() : RandomNumberGenerator.GetBytes(SeedSize);
        try
        {
            string hex = Convert.ToHexString(seed);
            var config = new Configuration(FormatVersion, hex, hex);
            LocalFiles.Write(configPath, config);
            return config;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    private byte[] ReadLegacySeed()
    {
        byte[] seed;
        try
        {
            seed = UserSecrets.Unprotect(File.ReadAllBytes(legacyPath), LegacyPurpose);
        }
        catch (CryptographicException exception)
        {
            throw new InvalidDataException("无法解密旧版本机账号密钥。请回到原电脑升级并复制账号种子；或删除 account.v1.key 后重新启动，生成新的本机账号。", exception);
        }

        if (seed.Length == SeedSize)
            return seed;
        CryptographicOperations.ZeroMemory(seed);
        throw new InvalidDataException("旧版本机账号密钥长度无效。");
    }

    // DefaultSeed is the reset target; Seed is the active identity. Both are plain hex
    // so the account can move between machines instead of being bound to this Windows user.
    private sealed record Configuration(int Version, string DefaultSeed, string Seed);
}
