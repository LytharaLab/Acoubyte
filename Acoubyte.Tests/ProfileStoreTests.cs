using Acoubyte.Protocol;
using Acoubyte.Storage;
using Xunit;

namespace Acoubyte.Tests;

public sealed class ProfileStoreTests
{
    [Fact]
    public void ProfilesRoundTripEverySettingAndTheAccountSurvivesAReopen()
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-profiles-");
        try
        {
            var first = new ProfileStore(folder.FullName);
            Assert.Equal(Guid.Empty, first.List().Active);
            Assert.False(first.Load(Guid.Empty).MonitorOutput);
            var settings = new ProfileStore.Settings("capture", true, "render", true, true, "monitor",
                "Acoubyte-test-inbound", "Acoubyte-test-outbound", new string('A', 64));
            var saved = first.Save(null, "线路 B", settings);
            Assert.Throws<ArgumentException>(() => first.Save(null, "线路 b", settings));

            var second = new ProfileStore(folder.FullName);
            Assert.Equal(saved.Id, second.List().Active);
            Assert.Equal(settings, second.Load(saved.Id));
            string json = File.ReadAllText(Path.Combine(folder.FullName, "profiles.v1.json"));
            Assert.DoesNotContain(settings.InboundPassword, json);
            Assert.DoesNotContain(settings.OutboundPassword, json);
            Assert.Equal(new ProfileStore.Settings(), second.Load(Guid.Empty, activate: true));
            Assert.Equal(Guid.Empty, first.List().Active);
            second.Delete(saved.Id);
            Assert.Single(first.List().Profiles);

            SigningAccount account = SigningAccount.Open(folder.FullName);
            SigningAccount reopened = SigningAccount.Open(folder.FullName);
            Assert.Equal(account.Fingerprint, reopened.Fingerprint);
            byte[] transcript = new byte[32];
            Assert.Equal(account.Sign(transcript, true), reopened.Sign(transcript, true));
            Assert.True(File.ReadAllBytes(Path.Combine(folder.FullName, "account.v1.key")).Length > 32);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
