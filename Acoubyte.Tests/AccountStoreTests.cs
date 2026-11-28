using System.Security.Cryptography;
using Acoubyte.Protocol;
using Acoubyte.Storage;
using Xunit;

namespace Acoubyte.Tests;

public sealed class AccountStoreTests
{
    [Fact]
    public void FirstOpenCreatesAPortableDefaultSeedWithoutALegacyMachineKey()
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-account-");
        try
        {
            var store = new AccountStore(folder.FullName);
            AccountStore.Account first = store.Open();
            Assert.True(first.IsMachineDefault);
            Assert.Equal(first.Seed, first.DefaultSeed);
            Assert.Equal(64, first.Seed.Length);
            Assert.True(File.Exists(Path.Combine(folder.FullName, "account.v1.json")));
            Assert.False(File.Exists(Path.Combine(folder.FullName, "account.v1.key")));
            Assert.Contains(first.Seed, File.ReadAllText(Path.Combine(folder.FullName, "account.v1.json")));

            AccountStore.Account reopened = store.Open();
            Assert.Equal(first.Seed, reopened.Seed);
            Assert.Equal(first.Fingerprint, reopened.Fingerprint);
            byte[] transcript = new byte[32];
            Assert.Equal(first.Signing.Sign(transcript, true), reopened.Signing.Sign(transcript, true));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void LegacyMachineKeySeedIsMigratedWithoutChangingTheAccount()
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-account-legacy-");
        try
        {
            byte[] seed = RandomNumberGenerator.GetBytes(AccountStore.SeedSize);
            File.WriteAllBytes(Path.Combine(folder.FullName, "account.v1.key"),
                UserSecrets.Protect(seed, "Ed25519 account version 1"));

            AccountStore.Account account = new AccountStore(folder.FullName).Open();
            Assert.True(account.IsMachineDefault);
            Assert.Equal(Convert.ToHexString(seed), account.Seed);
            Assert.Equal(Convert.ToHexString(seed), account.DefaultSeed);
            Assert.Equal(new SigningAccount(seed).Fingerprint, account.Fingerprint);
            Assert.True(File.Exists(Path.Combine(folder.FullName, "account.v1.json")));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void CustomSeedPersistsAndResetRestoresTheDefault()
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-account-custom-");
        try
        {
            var store = new AccountStore(folder.FullName);
            AccountStore.Account original = store.Open();
            byte[] custom = RandomNumberGenerator.GetBytes(AccountStore.SeedSize);
            string customHex = Convert.ToHexString(custom);

            AccountStore.Account changed = store.UseSeed(customHex);
            Assert.False(changed.IsMachineDefault);
            Assert.Equal(customHex, changed.Seed);
            Assert.Equal(original.DefaultSeed, changed.DefaultSeed);
            Assert.Equal(new SigningAccount(custom).Fingerprint, changed.Fingerprint);
            string json = File.ReadAllText(Path.Combine(folder.FullName, "account.v1.json"));
            Assert.Contains(original.DefaultSeed, json);
            Assert.Contains(customHex, json);

            AccountStore.Account reopened = new AccountStore(folder.FullName).Open();
            Assert.False(reopened.IsMachineDefault);
            Assert.Equal(changed.Seed, reopened.Seed);
            Assert.Equal(changed.Fingerprint, reopened.Fingerprint);

            AccountStore.Account reset = store.Reset();
            Assert.True(reset.IsMachineDefault);
            Assert.Equal(original.Seed, reset.Seed);
            Assert.Equal(original.Fingerprint, reset.Fingerprint);
            Assert.Equal(reset.Fingerprint, store.Reset().Fingerprint);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void InvalidSeedsAreRejectedWithoutChangingTheAccount()
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-account-invalid-");
        try
        {
            var store = new AccountStore(folder.FullName);
            AccountStore.Account original = store.Open();
            Assert.Throws<FormatException>(() => store.UseSeed(""));
            Assert.Throws<FormatException>(() => store.UseSeed("0"));
            Assert.Throws<FormatException>(() => store.UseSeed(new string('G', 64)));
            Assert.Throws<FormatException>(() => store.UseSeed(Convert.ToBase64String(RandomNumberGenerator.GetBytes(31))));

            AccountStore.Account reopened = store.Open();
            Assert.True(reopened.IsMachineDefault);
            Assert.Equal(original.Fingerprint, reopened.Fingerprint);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void SeedInputAcceptsGroupedHexAndBase64()
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-account-formats-");
        try
        {
            var store = new AccountStore(folder.FullName);
            store.Open();

            byte[] first = RandomNumberGenerator.GetBytes(AccountStore.SeedSize);
            string hex = Convert.ToHexString(first);
            string grouped = string.Join(' ', Enumerable.Range(0, 8).Select(index => hex.Substring(index * 8, 8)));
            Assert.Equal(hex, store.UseSeed(grouped).Seed);
            Assert.Equal(hex, store.UseSeed("0x" + hex).Seed);

            byte[] second = RandomNumberGenerator.GetBytes(AccountStore.SeedSize);
            Assert.Equal(Convert.ToHexString(second), store.UseSeed(Convert.ToBase64String(second)).Seed);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void CopyingOnlyTheAccountConfigurationReopensTheSameAccount()
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo source = Directory.CreateTempSubdirectory("Acoubyte-account-source-");
        DirectoryInfo destination = Directory.CreateTempSubdirectory("Acoubyte-account-destination-");
        try
        {
            var store = new AccountStore(source.FullName);
            store.Open();
            AccountStore.Account changed = store.UseSeed(Convert.ToHexString(RandomNumberGenerator.GetBytes(AccountStore.SeedSize)));
            File.Copy(Path.Combine(source.FullName, "account.v1.json"), Path.Combine(destination.FullName, "account.v1.json"));

            AccountStore.Account copied = new AccountStore(destination.FullName).Open();
            Assert.Equal(changed.Seed, copied.Seed);
            Assert.Equal(changed.DefaultSeed, copied.DefaultSeed);
            Assert.Equal(changed.Fingerprint, copied.Fingerprint);
            Assert.False(File.Exists(Path.Combine(destination.FullName, "account.v1.key")));
        }
        finally
        {
            source.Delete(recursive: true);
            destination.Delete(recursive: true);
        }
    }

    [Fact]
    public void InvalidConfigurationFailsInsteadOfSilentlyReplacingTheAccount()
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-account-corrupt-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "account.v1.json"),
                "{\"Version\":1,\"DefaultSeed\":\"BAD\",\"Seed\":\"BAD\"}");
            Assert.Throws<InvalidDataException>(() => new AccountStore(folder.FullName).Open());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
