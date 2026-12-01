using Acoubyte.Storage;
using Xunit;

namespace Acoubyte.Tests;

public sealed class ProfileStoreTests
{
    [Fact]
    public void ProfilesRoundTripEverySetting()
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-profiles-");
        try
        {
            var first = new ProfileStore(folder.FullName);
            Assert.Equal(Guid.Empty, first.List().Active);
            var defaults = first.Load(Guid.Empty);
            Assert.False(defaults.MonitorOutput);
            Assert.True(defaults.FullDuplex);
            var settings = new ProfileStore.Settings("capture", true, "render", true, true, "monitor",
                "Acoubyte-test-inbound", "Acoubyte-test-outbound", new string('A', 64), MonitorInput: true, FullDuplex: false,
                UseAudioBridge: true, AudioBridgeEndpoint: "ws://127.0.0.1:8762/pcm");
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
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ProfilesWithoutADuplexPreferenceUseTheNewDefault()
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-profiles-");
        try
        {
            LocalFiles.Write(Path.Combine(folder.FullName, "profiles.v1.json"), new
            {
                Active = Guid.Empty,
                Entries = new[] { new { Id = Guid.Empty, Name = "默认", Settings = new { MonitorInput = true } } },
            });

            var settings = new ProfileStore(folder.FullName).Load(Guid.Empty);
            Assert.True(settings.FullDuplex);
            Assert.True(settings.MonitorInput);
            Assert.False(settings.UseAudioBridge);
            Assert.Null(settings.AudioBridgeEndpoint);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
