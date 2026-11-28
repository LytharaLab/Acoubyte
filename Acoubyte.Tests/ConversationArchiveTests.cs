using System.Security.Cryptography;
using Acoubyte.Protocol;
using Acoubyte.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acoubyte.Tests;

public sealed class ConversationArchiveTests
{
    [Fact]
    public async Task UpgradingTheHistoryDatabaseKeepsTextsAndClearsArchivedAttachmentBodies()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("Acoubyte-file-history-");
        try
        {
            var original = new ConversationArchive(root.FullName);
            var peer = Proof(new SigningAccount(RandomNumberGenerator.GetBytes(32)));
            Guid conversation = Guid.NewGuid();
            original.Start(conversation, peer);
            using var store = new MessageStore(root.FullName);
            var text = await store.FromTextAsync("已存在的文本");
            original.Append(conversation, text, "已送达");
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root.FullName, "conversations", "history.sqlite3"),
                Pooling = false,
            }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE messages DROP COLUMN file_name; PRAGMA user_version = 1";
                command.ExecuteNonQuery();
            }

            var upgraded = new ConversationArchive(root.FullName);
            var old = upgraded.Read(Assert.Single(upgraded.Messages(conversation).Items))!;
            Assert.Equal(text.Preview, old.Preview);
            Assert.Null(old.FileName);
            Guid source = Guid.NewGuid();
            upgraded.Start(source, peer);
            upgraded.SetArchived(source, true);
            using var content = new MemoryStream([0, 255, 128]);
            var attachment = await store.FromAttachmentAsync(content, "多字节 🌊.bin");
            upgraded.Append(source, attachment, "已送达");
            upgraded.Merge(conversation, 1);
            var record = Assert.Single(upgraded.Messages(conversation).Items.Where(message => message.FileName is not null));
            var restored = upgraded.Read(record)!;
            Assert.Equal(attachment.FileName, restored.FileName);
            Assert.Equal(new byte[] { 0, 255, 128 }, await File.ReadAllBytesAsync(restored.Path));
            upgraded.Clear(conversation);
            Assert.Empty(upgraded.Messages(conversation).Items);
            Assert.False(File.Exists(restored.Path));
            Assert.False(File.Exists(old.Path));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LegacyMessagesPageInBothDirectionsAndMergeAcrossArchiveWithBodiesAndTrustIntact()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("Acoubyte-history-");
        try
        {
            var account = new SigningAccount(RandomNumberGenerator.GetBytes(32));
            var peer = Proof(account);
            var now = DateTimeOffset.UtcNow.AddDays(-1);
            Guid legacy = Guid.NewGuid();
            Guid current = Guid.NewGuid();
            Guid archived = Guid.NewGuid();
            Guid other = Guid.NewGuid();
            string folder = Path.Combine(root.FullName, "conversations", legacy.ToString("N"));
            var oldMessages = Enumerable.Range(0, 87).Select(_ =>
                new ConversationArchive.Message(Guid.NewGuid(), now, false, "已接收")).ToList();
            LocalFiles.Write(Path.Combine(folder, "session.v1.json"), new { Id = legacy, StartedAt = now, Peer = peer });
            LocalFiles.Write(Path.Combine(folder, "messages.v1.json"),
                oldMessages.Select(message => new { message.Id, message.Timestamp, message.Outgoing, message.Delivery }).ToArray());
            for (int i = 0; i < oldMessages.Count; i++)
                File.WriteAllText(Path.Combine(folder, oldMessages[i].Id.ToString("N") + ".txt"), $"旧消息 {i}");

            var archive = new ConversationArchive(root.FullName);
            var latest = archive.Messages(legacy);
            Assert.True(latest.HasMore);
            Assert.Equal(oldMessages.Skip(47).Select(message => message.Id), latest.Items.Select(message => message.Id));
            var middle = archive.Messages(legacy, latest.Items[0]);
            Assert.True(middle.HasMore);
            Assert.Equal(oldMessages.Skip(7).Take(40).Select(message => message.Id), middle.Items.Select(message => message.Id));
            var oldest = archive.Messages(legacy, middle.Items[0]);
            Assert.False(oldest.HasMore);
            Assert.Equal(oldMessages.Take(7).Select(message => message.Id), oldest.Items.Select(message => message.Id));
            Assert.Equal(latest.Items, archive.Messages(legacy, middle.Items[^1], newer: true).Items);
            Assert.Equal("旧消息 0", archive.Read(oldest.Items[0])?.Preview);

            archive.Start(current, Proof(account));
            archive.Start(archived, Proof(account));
            archive.Start(other, Proof(new SigningAccount(RandomNumberGenerator.GetBytes(32))));
            archive.SetArchived(archived, true);
            Assert.True(archive.Find(archived).Archived);
            Assert.Throws<InvalidOperationException>(() => archive.Delete(current));
            archive.Verify(legacy, peer.Fingerprint);
            Assert.Equal(2, archive.List(fingerprint: peer.Fingerprint).Items.Count);
            Assert.True(archive.List(fingerprint: peer.Fingerprint, limit: 1).HasMore);
            Assert.Equal(legacy, Assert.Single(archive.List(fingerprint: peer.Fingerprint, offset: 1, limit: 1).Items).Id);
            Assert.Equal(archived, Assert.Single(archive.List(archived: true).Items).Id);
            Assert.Equal(2, archive.MergeCount(current, peer.Fingerprint));

            using var store = new MessageStore();
            var sent = await store.FromTextAsync("等待送达");
            archive.Append(archived, sent, "待确认");
            archive.Update(archived, sent.Id, "已送达");
            string storedPath = archive.Read(archive.FindMessage(archived, sent.Id)!)!.Path;
            archive.Merge(legacy, 2);

            var restarted = new ConversationArchive(root.FullName);
            Assert.Equal(2, restarted.List().Items.Count);
            Assert.Empty(restarted.List(archived: true).Items);
            Assert.Equal(peer, restarted.Find(legacy).Peer);
            Assert.Contains(peer.Fingerprint, restarted.Verified());
            var newest = restarted.Messages(legacy).Items[^1];
            Assert.Equal(sent.Id, newest.Id);
            Assert.Equal("已送达", newest.Delivery);
            Assert.Equal(storedPath, restarted.Read(newest)!.Path);

            restarted.SetArchived(legacy, true);
            restarted.SetArchived(legacy, false);
            Assert.False(restarted.Find(legacy).Archived);
            restarted.SetArchived(legacy, true);
            restarted.Delete(legacy);
            Assert.False(Directory.Exists(folder));
            Assert.False(File.Exists(storedPath));
            Assert.Equal(other, Assert.Single(restarted.List().Items).Id);
            Assert.Contains(peer.Fingerprint, restarted.Verified());
            Assert.Empty(new ConversationArchive(root.FullName).List(archived: true).Items);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ArchivingAndMergingAnActiveSignedSessionRequiresClosingIt()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("Acoubyte-history-");
        try
        {
            var first = new ConversationArchive(root.FullName);
            var second = new ConversationArchive(root.FullName);
            var proof = Proof(new SigningAccount(RandomNumberGenerator.GetBytes(32)));
            Guid closed = Guid.NewGuid();
            Guid live = Guid.NewGuid();
            first.Start(closed, proof);
            using (first.StartLive(live, proof))
            {
                Assert.Throws<InvalidOperationException>(() => second.SetArchived(live, true));
                Assert.Throws<InvalidOperationException>(() => second.Merge(closed, 1));
                Assert.Equal(2, first.List().Items.Count);
            }

            second.SetArchived(live, true);
            second.Merge(closed, 1);
            Assert.Equal(closed, Assert.Single(first.List().Items).Id);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static PeerProof Proof(SigningAccount account)
    {
        byte[] transcript = RandomNumberGenerator.GetBytes(32);
        return PeerProof.Verify(account.Sign(transcript, true), transcript, true)!;
    }
}
