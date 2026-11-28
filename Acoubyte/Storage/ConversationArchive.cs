using Acoubyte.Protocol;

namespace Acoubyte.Storage;

internal sealed class ConversationArchive(string root)
{
    private readonly string directory = Path.Combine(root, "conversations");
    private readonly string trusted = Path.Combine(root, "verified-accounts.v1.json");

    public sealed record Conversation(Guid Id, DateTimeOffset StartedAt, PeerProof Peer);

    public sealed record Message(Guid Id, DateTimeOffset Timestamp, bool Outgoing, string Delivery)
    {
        public string Status(bool live) => Delivery == "待确认" && !live ? "发送未完成" : Delivery;
    }

    public IEnumerable<Conversation> List()
    {
        if (!Directory.Exists(directory))
            return [];
        return Directory.EnumerateDirectories(directory).Select(Path.GetFileName)
            .Where(name => Guid.TryParseExact(name, "N", out _))
            .Select(name => Guid.ParseExact(name!, "N"))
            .Where(id => File.Exists(Index(id)))
            .Select(Find).OrderByDescending(record => record.StartedAt).ToArray();
    }

    public Conversation Find(Guid id)
    {
        Conversation record = LocalFiles.Read<Conversation>(Index(id));
        if (record.Id != id || record.Peer is null || !record.Peer.IsValid())
            throw new InvalidDataException("本机保存的会话签名无效。");
        return record;
    }

    public void Start(Guid id, PeerProof peer) =>
        LocalFiles.Write(Index(id), new Conversation(id, DateTimeOffset.UtcNow, peer), overwrite: false);

    public List<Message> Messages(Guid id)
    {
        string path = MessageIndex(id);
        return File.Exists(path) ? LocalFiles.Read<List<Message>>(path) : [];
    }

    public void Append(Guid id, MessageStore.TextMessage message, string delivery)
    {
        string index = Index(id);
        LocalFiles.Synchronize(index, () =>
        {
            var messages = Messages(id);
            string body = Body(id, message.Id);
            if (message.Outgoing)
                LocalFiles.Write(body, target =>
                {
                    using var source = File.OpenRead(message.Path);
                    source.CopyTo(target);
                }, overwrite: false);
            else
                File.Move(message.Path, body);
            try
            {
                messages.Add(new Message(message.Id, DateTimeOffset.UtcNow, message.Outgoing, delivery));
                LocalFiles.Write(MessageIndex(id), messages);
            }
            catch
            {
                File.Delete(body);
                throw;
            }

            return true;
        });
    }

    public void Update(Guid id, Guid messageId, string delivery)
    {
        string index = Index(id);
        LocalFiles.Synchronize(index, () =>
        {
            var messages = Messages(id);
            int position = messages.FindIndex(item => item.Id == messageId);
            if (position >= 0)
            {
                messages[position] = messages[position] with { Delivery = delivery };
                LocalFiles.Write(MessageIndex(id), messages);
            }

            return true;
        });
    }

    public void Clear(Guid id)
    {
        string index = Index(id);
        LocalFiles.Synchronize(index, () =>
        {
            Find(id);
            // Delete the bodies first so an interrupted clear can be retried.
            foreach (string body in Directory.EnumerateFiles(Path.GetDirectoryName(index)!, "*.txt"))
                File.Delete(body);
            LocalFiles.Write(MessageIndex(id), new List<Message>());
            return true;
        });
    }

    public MessageStore.TextMessage? Read(Guid id, Message message)
    {
        try
        {
            return MessageStore.Read(Body(id, message.Id), message.Id, message.Outgoing);
        }
        catch (FileNotFoundException)
        {
            // A clear in another instance can finish after this window took its snapshot.
            return null;
        }
    }

    public HashSet<string> Verified() => File.Exists(trusted) ? LocalFiles.Read<HashSet<string>>(trusted) : [];

    public void Verify(Guid id, string expected) => LocalFiles.Synchronize(trusted, () =>
    {
        string fingerprint = Find(id).Peer.Fingerprint;
        if (PeerProof.NormalizeFingerprint(expected) != fingerprint)
            throw new InvalidOperationException("指纹与此会话中签名的账号不匹配。");
        var verified = Verified();
        if (verified.Add(fingerprint))
            LocalFiles.Write(trusted, verified);
        return true;
    });

    private string Index(Guid id) => Path.Combine(directory, id.ToString("N"), "session.v1.json");

    private string MessageIndex(Guid id) => Path.Combine(directory, id.ToString("N"), "messages.v1.json");

    private string Body(Guid id, Guid messageId) => Path.Combine(directory, id.ToString("N"), messageId.ToString("N") + ".txt");
}
