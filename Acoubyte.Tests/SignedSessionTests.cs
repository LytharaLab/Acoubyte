using System.Security.Cryptography;
using Acoubyte.Protocol;
using Acoubyte.Storage;
using Xunit;

namespace Acoubyte.Tests;

[Collection("Signed session timing")]
public sealed class SignedSessionTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FileTransferRequiresBothPeersAndArchivesOriginalBytes(bool callerFiles, bool answererFiles)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-file-session-");
        try
        {
            var clock = new SimulatedAudio.Clock(8);
            await using var wireA = new SimulatedAudio(clock);
            await using var wireB = new SimulatedAudio(clock);
            wireA.Connect(wireB);
            wireB.Connect(wireA);
            string rootA = Path.Combine(folder.FullName, "A");
            string rootB = Path.Combine(folder.FullName, "B");
            using var storeA = new MessageStore(rootA);
            using var storeB = new MessageStore(rootB);
            var archiveA = new ConversationArchive(rootA);
            var archiveB = new ConversationArchive(rootB);
            await using var a = new AcousticSession(wireA, storeA, clock, supportV34: false,
                account: NewAccount(), archive: archiveA, supportFiles: callerFiles);
            await using var b = new AcousticSession(wireB, storeB, clock, supportV34: false,
                account: NewAccount(), archive: archiveB, supportFiles: answererFiles);
            await b.SetListeningAsync(true, "", 0);
            await a.DialAsync("", "", 0);
            await Until(() => a.Status.Connected && b.Status.Connected, a, b);
            Guid idA = a.Status.ConversationId!.Value;
            Guid idB = b.Status.ConversationId!.Value;
            bool supported = callerFiles && answererFiles;
            Assert.Equal(supported, a.Status.SupportsFileTransfer);
            Assert.Equal(supported, b.Status.SupportsFileTransfer);

            byte[] content = [0, 255, 128, 13, 10, .. Enumerable.Range(0, 220).Select(i => (byte)i)];
            using var source = new MemoryStream(content);
            var attachment = await storeA.FromAttachmentAsync(source, "原文件.txt");
            if (!supported)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => a.QueueAsync(attachment, idA));
                Assert.Empty(archiveA.Messages(idA).Items);
                var text = await storeA.FromTextAsync("仍可发送文本");
                await a.QueueAsync(text, idA);
                await Until(() => a.Status.SendProgress is { State: MessageSendState.Delivered }, a, b);
                Assert.Equal(text.Preview, archiveB.Read(Assert.Single(archiveB.Messages(idB).Items))!.Preview);
                return;
            }

            using var empty = new MemoryStream();
            var reply = await storeB.FromAttachmentAsync(empty, "LICENSE");
            await a.QueueAsync(attachment, idA);
            await b.QueueAsync(reply, idB);
            await Until(() => a.Status.SendProgress is { State: MessageSendState.Delivered }
                && b.Status.SendProgress is { State: MessageSendState.Delivered }, a, b);
            Assert.Equal((long)content.Length, a.Status.SendProgress!.Value.ConfirmedBytes);
            Assert.Equal(0, b.Status.SendProgress!.Value.ConfirmedBytes);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(rootA, "conversations"), "*.tmp"));
            var restarted = new ConversationArchive(rootB);
            var saved = restarted.Read(Assert.Single(restarted.Messages(idB).Items.Where(item => !item.Outgoing)))!;
            Assert.Equal(attachment.FileName, saved.FileName);
            Assert.Equal(content, await File.ReadAllBytesAsync(saved.Path));
            var emptyFile = archiveA.Read(Assert.Single(archiveA.Messages(idA).Items.Where(item => !item.Outgoing)))!;
            Assert.Equal(reply.FileName, emptyFile.FileName);
            Assert.Equal(0, emptyFile.ByteCount);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ProofBindsTheKeyToTheTranscriptAndTheRole()
    {
        var account = NewAccount();
        byte[] transcript = RandomNumberGenerator.GetBytes(32);
        byte[] signed = account.Sign(transcript, caller: true);
        PeerProof proof = Assert.IsType<PeerProof>(PeerProof.Verify(signed, transcript, caller: true));
        Assert.Equal(account.Fingerprint, proof.Fingerprint);
        Assert.True(proof.IsValid());
        Assert.Null(PeerProof.Verify(signed, transcript, caller: false));
        Assert.Null(PeerProof.Verify(signed, RandomNumberGenerator.GetBytes(32), caller: true));
        signed[^1] ^= 1;
        Assert.Null(PeerProof.Verify(signed, transcript, caller: true));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("签名测试口令", true)]
    public async Task VerifiedConnectionsRecordSeparateHistoriesAndKeepThePeerAfterClear(string password, bool fixedTone)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-signed-");
        try
        {
            var clock = new SimulatedAudio.Clock(8);
            await using var wireA = new SimulatedAudio(clock);
            await using var wireB = new SimulatedAudio(clock);
            wireA.Connect(wireB);
            wireB.Connect(wireA);
            using var storeA = new MessageStore();
            using var storeB = new MessageStore();
            var accountA = NewAccount();
            var accountB = NewAccount();
            var archiveA = new ConversationArchive(Path.Combine(folder.FullName, "A"));
            var archiveB = new ConversationArchive(Path.Combine(folder.FullName, "B"));
            await using var a = new AcousticSession(wireA, storeA, clock, supportV34: fixedTone, supportFixedTone: fixedTone,
                account: accountA, archive: archiveA);
            await using var b = new AcousticSession(wireB, storeB, clock, supportV34: fixedTone, supportFixedTone: fixedTone,
                account: accountB, archive: archiveB);
            byte profile = fixedTone ? (byte)1 : (byte)0;

            await b.SetListeningAsync(true, password, profile);
            await a.DialAsync("", password, profile, accountB.Fingerprint);
            await Until(() => a.Status.Connected && b.Status.Connected, a, b);
            var firstA = archiveA.Find(a.Status.ConversationId!.Value);
            var firstB = archiveB.Find(b.Status.ConversationId!.Value);
            Assert.Equal(accountB.Fingerprint, firstA.Peer.Fingerprint);
            Assert.Equal(accountA.Fingerprint, firstB.Peer.Fingerprint);
            Assert.Equal(firstA.Peer.Transcript, firstB.Peer.Transcript);
            Assert.Equal(password.Length > 0, a.Status.PasswordAuthenticated);

            const string Sample = "保存在本机的对话 🌊";
            MessageStore.TextMessage sent = await storeA.FromTextAsync(Sample);
            await a.QueueAsync(sent, firstA.Id);
            await Until(() => archiveA.FindMessage(firstA.Id, sent.Id)?.Delivery == "已送达", a, b);
            var restartedA = new ConversationArchive(Path.Combine(folder.FullName, "A"));
            string path = Assert.IsType<MessageStore.TextMessage>(
                restartedA.Read(Assert.Single(restartedA.Messages(firstA.Id).Items))).Path;
            Assert.Equal(Sample, await File.ReadAllTextAsync(path));
            Assert.Equal(Sample, archiveB.Read(Assert.Single(archiveB.Messages(firstB.Id).Items))!.Preview);

            Assert.Throws<InvalidOperationException>(() => restartedA.Verify(firstA.Id, accountA.Fingerprint));
            restartedA.Verify(firstA.Id, accountB.Fingerprint.ToLowerInvariant());
            restartedA.Clear(firstA.Id);
            restartedA.Update(firstA.Id, sent.Id, "已送达");
            Assert.Empty(restartedA.Messages(firstA.Id).Items);
            Assert.False(File.Exists(path));
            Assert.Equal(firstA.Peer, restartedA.Find(firstA.Id).Peer);
            Assert.Contains(accountB.Fingerprint, archiveA.Verified());
            Assert.Single(archiveB.Messages(firstB.Id).Items);

            await a.CloseAsync();
            await Until(() => !a.Status.Busy && !b.Status.Busy, a, b);
            await a.DialAsync("", password, profile, firstA.Peer.Fingerprint);
            await Until(() => a.Status.Connected && b.Status.Connected, a, b);
            var secondA = restartedA.Find(a.Status.ConversationId!.Value);
            Assert.NotEqual(firstA.Id, secondA.Id);
            Assert.NotEqual(firstA.Peer.Signature, secondA.Peer.Signature);
            Assert.Equal(firstA.Peer.Fingerprint, secondA.Peer.Fingerprint);
            Assert.Equal(2, restartedA.List().Items.Count);
            var stale = await storeA.FromTextAsync("属于历史会话的草稿");
            await Assert.ThrowsAsync<InvalidOperationException>(() => a.QueueAsync(stale, firstA.Id));
            Assert.Empty(restartedA.Messages(secondA.Id).Items);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReplacementSignerOrLegacyPeerCannotOpenThePinnedConversation(bool hasSigner)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Acoubyte-pin-");
        try
        {
            var clock = new SimulatedAudio.Clock(8);
            await using var wireA = new SimulatedAudio(clock);
            await using var wireB = new SimulatedAudio(clock);
            wireA.Connect(wireB);
            wireB.Connect(wireA);
            using var storeA = new MessageStore();
            using var storeB = new MessageStore();
            var known = NewAccount();
            var archive = new ConversationArchive(folder.FullName);
            Guid existing = Guid.NewGuid();
            byte[] transcript = RandomNumberGenerator.GetBytes(32);
            archive.Start(existing, PeerProof.Verify(known.Sign(transcript, false), transcript, false)!);
            await using var a = new AcousticSession(wireA, storeA, clock, supportV34: true,
                account: NewAccount(), archive: archive);
            await using var b = new AcousticSession(wireB, storeB, clock, supportV34: true,
                account: hasSigner ? NewAccount() : null);

            await b.SetListeningAsync(true, "", 0);
            await a.DialAsync("", "", 0, archive.Find(existing).Peer.Fingerprint);
            await Until(() => a.Status.Error is not null, a, b);
            Assert.Contains(hasSigner ? "指纹与预期不符" : "不支持账号签名", a.Status.Error);
            Assert.False(a.Status.Connected || b.Status.Connected);
            Assert.Equal(existing, Assert.Single(archive.List().Items).Id);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SimultaneousDialingPreservesThePinWhenACallerBecomesTheAnswerer()
    {
        var clock = new SimulatedAudio.Clock(7);
        await using var wireA = new SimulatedAudio(clock);
        await using var wireB = new SimulatedAudio(clock);
        wireA.Connect(wireB);
        wireB.Connect(wireA);
        using var storeA = new MessageStore();
        using var storeB = new MessageStore();
        await using var a = new AcousticSession(wireA, storeA, clock, supportV34: true, account: NewAccount());
        await using var b = new AcousticSession(wireB, storeB, clock, supportV34: true, account: NewAccount());
        await Task.WhenAll(a.DialAsync("", "", 0, NewAccount().Fingerprint),
            b.DialAsync("", "", 0, NewAccount().Fingerprint));
        await Until(() => a.Status.Error is not null && b.Status.Error is not null, a, b);
        var errors = new[] { a.Status.Error!, b.Status.Error! };
        Assert.Contains(errors, error => error.Contains("对端拒绝了账号签名"));
        Assert.Contains(errors, error => error.Contains("指纹与预期不符"));
        Assert.False(a.Status.Connected || b.Status.Connected);
    }

    private static SigningAccount NewAccount() => new(RandomNumberGenerator.GetBytes(32));

    private static async Task Until(Func<bool> condition, AcousticSession a, AcousticSession b)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        while (!condition() && !timeout.IsCancellationRequested)
            await Task.Delay(30);
        Assert.True(condition(), $"Caller: {a.Status}; Answerer: {b.Status}");
    }
}
