using System.Text.Json;
using Acoubyte.Protocol;
using Microsoft.Data.Sqlite;

namespace Acoubyte.Storage;

internal sealed class ConversationArchive
{
    private readonly string directory;
    private readonly string database;
    private readonly string trusted;
    private readonly string connectionString;
    private readonly Lazy<bool> initialized;

    public ConversationArchive(string root)
    {
        directory = Path.Combine(root, "conversations");
        database = Path.Combine(directory, "history.sqlite3");
        trusted = Path.Combine(root, "verified-accounts.v1.json");
        connectionString = new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString();
        initialized = new Lazy<bool>(() => LocalFiles.Synchronize(database, InitializeDatabase));
    }

    public sealed record Conversation(Guid Id, DateTimeOffset StartedAt, PeerProof Peer, bool Archived = false);

    public sealed record Summary(Guid Id, DateTimeOffset StartedAt, string Fingerprint);

    public sealed record Account(string Fingerprint, int Count);

    public sealed record Message(Guid Id, DateTimeOffset Timestamp, bool Outgoing, string Delivery)
    {
        public long Sequence { get; init; }

        public Guid Source { get; init; }

        public string? FileName { get; init; }

        public string Status(bool live) => Delivery == "待确认" && !live ? "发送未完成" : Delivery;
    }

    public sealed record Page<T>(IReadOnlyList<T> Items, bool HasMore);

    public void Initialize() => _ = initialized.Value;

    public Page<Summary> List(bool archived = false, string? fingerprint = null, int offset = 0, int limit = 40)
    {
        using var connection = Open();
        using var command = Command(connection, null, fingerprint is null
            ? """
              SELECT id, started, fingerprint FROM sessions WHERE owner = id AND archived = $archived
              ORDER BY started DESC, id DESC LIMIT $limit OFFSET $offset
              """
            : """
              SELECT id, started, fingerprint FROM sessions WHERE owner = id AND archived = $archived AND fingerprint = $peer
              ORDER BY started DESC, id DESC LIMIT $limit OFFSET $offset
              """,
            ("$archived", archived), ("$peer", fingerprint), ("$limit", limit + 1), ("$offset", offset));
        using var reader = command.ExecuteReader();
        var records = new List<Summary>();
        while (reader.Read())
            records.Add(new Summary(ParseId(reader.GetString(0)), Timestamp(reader.GetInt64(1)), reader.GetString(2)));
        return Limit(records, limit);
    }

    public IReadOnlyList<Account> Accounts(bool archived)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT fingerprint, COUNT(*) FROM sessions WHERE owner = id AND archived = $archived
            GROUP BY fingerprint ORDER BY fingerprint
            """, ("$archived", archived));
        using var reader = command.ExecuteReader();
        var accounts = new List<Account>();
        while (reader.Read())
            accounts.Add(new Account(reader.GetString(0), reader.GetInt32(1)));
        return accounts;
    }

    public Conversation Find(Guid id)
    {
        using var connection = Open();
        return Find(connection, null, id);
    }

    public void Start(Guid id, PeerProof peer) => Start(id, peer, live: false);

    public IDisposable StartLive(Guid id, PeerProof peer) => Start(id, peer, live: true)!;

    public Page<Message> Messages(Guid id, Message? boundary = null, bool newer = false, int limit = 40)
    {
        using var connection = Open();
        string filter = boundary is null ? "" : newer
            ? "AND (timestamp, sequence) > ($time, $sequence)"
            : "AND (timestamp, sequence) < ($time, $sequence)";
        string order = newer ? "timestamp, sequence" : "timestamp DESC, sequence DESC";
        using var command = Command(connection, null, $"""
            SELECT sequence, source, id, timestamp, outgoing, delivery, file_name FROM messages
            WHERE owner = $owner {filter} ORDER BY {order} LIMIT $limit
            """, ("$owner", Id(id)), ("$time", boundary?.Timestamp.UtcTicks), ("$sequence", boundary?.Sequence),
            ("$limit", limit + 1));
        using var reader = command.ExecuteReader();
        var messages = new List<Message>();
        while (reader.Read())
            messages.Add(ReadMessage(reader));
        var page = Limit(messages, limit);
        if (!newer)
            messages.Reverse();
        return page;
    }

    public Message? FindMessage(Guid id, Guid messageId)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT sequence, source, id, timestamp, outgoing, delivery, file_name FROM messages WHERE source = $source AND id = $id
            """, ("$source", Id(id)), ("$id", Id(messageId)));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadMessage(reader) : null;
    }

    // Copy large outgoing bodies before submitting work to the audio session's worker.
    public async Task<string> StageAttachmentAsync(string sourcePath, CancellationToken cancellationToken)
    {
        string path = Path.Combine(directory, $".attachment-{Guid.NewGuid():N}.tmp");
        try
        {
            await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            target.Flush(flushToDisk: true);
            return path;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    public void Append(Guid id, MessageStore.TextMessage message, string delivery, string? stagedAttachment = null) => Write(connection =>
    {
        using var transaction = connection.BeginTransaction();
        if (InsertMessage(connection, transaction, Id(id),
            new Message(message.Id, DateTimeOffset.UtcNow, message.Outgoing, delivery) { FileName = message.FileName }) != 1)
            throw new InvalidOperationException("此会话已被删除或合并。");
        string body = Body(Id(id), Id(message.Id), message.FileName is not null);
        if (stagedAttachment is not null)
        {
            File.Move(stagedAttachment, body);
        }
        else if (message.Outgoing)
        {
            LocalFiles.Write(body, target =>
            {
                using var source = File.OpenRead(message.Path);
                source.CopyTo(target);
            }, overwrite: false);
        }
        else
        {
            File.Move(message.Path, body);
        }

        try
        {
            transaction.Commit();
        }
        catch
        {
            if (message.Outgoing)
                File.Delete(body);
            else
                File.Move(body, message.Path);
            throw;
        }

        return true;
    });

    public void Update(Guid id, Guid messageId, string delivery) => Write(connection =>
        Execute(connection, null, """
            UPDATE messages SET delivery = $delivery WHERE source = $source AND id = $id AND owner = $source
            """, ("$delivery", delivery), ("$source", Id(id)), ("$id", Id(messageId))));

    public void SetArchived(Guid id, bool archived) => Write(connection =>
    {
        Find(connection, null, id);
        RequireClosed(Id(id));
        return Execute(connection, null, "UPDATE sessions SET archived = $archived WHERE id = $id",
            ("$archived", archived), ("$id", Id(id)));
    });

    public int MergeCount(Guid id, string fingerprint)
    {
        using var connection = Open();
        using var command = Command(connection, null,
            "SELECT COUNT(*) FROM sessions WHERE owner = id AND fingerprint = $peer AND id <> $id",
            ("$peer", fingerprint), ("$id", Id(id)));
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public void Merge(Guid id, int expectedCount) => Write(connection =>
    {
        using var transaction = connection.BeginTransaction();
        Conversation target = Find(connection, transaction, id);
        string destination = Id(id);
        string fingerprint = target.Peer.Fingerprint;
        RequireClosed(destination);
        var parameters = new (string, object?)[] { ("$peer", fingerprint), ("$id", destination) };
        const string sources = "SELECT id, proof FROM sessions WHERE owner = id AND fingerprint = $peer AND id <> $id";
        using (var command = Command(connection, transaction, sources, parameters))
        using (var reader = command.ExecuteReader())
        {
            int count = 0;
            while (reader.Read())
            {
                RequireClosed(reader.GetString(0));
                ReadProof(reader.GetString(1), fingerprint);
                count++;
            }

            if (count != expectedCount)
                throw new InvalidOperationException("同账号会话已变化，请重新确认合并。");
        }

        // Move the logical history while keeping each message body in its original signed session.
        Execute(connection, transaction, """
            UPDATE messages SET owner = $id WHERE owner IN
                (SELECT id FROM sessions WHERE owner = id AND fingerprint = $peer AND id <> $id)
            """, parameters);
        Execute(connection, transaction, """
            UPDATE sessions SET owner = $id WHERE owner IN
                (SELECT id FROM sessions WHERE owner = id AND fingerprint = $peer AND id <> $id)
            """, parameters);
        transaction.Commit();
        return true;
    });

    public void Clear(Guid id) => Write(connection =>
    {
        using var transaction = connection.BeginTransaction();
        Find(connection, transaction, id);
        Execute(connection, transaction, """
            INSERT OR IGNORE INTO purge
                SELECT owner, source, id || CASE WHEN file_name IS NULL THEN '.txt' ELSE '.bin' END
                FROM messages WHERE owner = $id;
            INSERT OR IGNORE INTO purge SELECT owner, id, 'messages.v1.json' FROM sessions WHERE owner = $id;
            DELETE FROM messages WHERE owner = $id;
            """, ("$id", Id(id)));
        transaction.Commit();
        Purge(connection, Id(id));
        return true;
    });

    public void Delete(Guid id) => Write(connection =>
    {
        using var transaction = connection.BeginTransaction();
        if (!Find(connection, transaction, id).Archived)
            throw new InvalidOperationException("请先归档会话，再永久删除。");
        RequireClosed(Id(id));
        Execute(connection, transaction, """
            INSERT OR IGNORE INTO purge SELECT owner, id, '' FROM sessions WHERE owner = $id;
            DELETE FROM messages WHERE owner = $id;
            DELETE FROM sessions WHERE owner = $id;
            """, ("$id", Id(id)));
        transaction.Commit();
        Purge(connection, Id(id));
        return true;
    });

    public MessageStore.TextMessage? Read(Message message)
    {
        try
        {
            return MessageStore.Read(Body(Id(message.Source), Id(message.Id), message.FileName is not null),
                message.Id, message.Outgoing, message.FileName);
        }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Another instance may have deleted the body after this window read its metadata.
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

    private IDisposable? Start(Guid id, PeerProof peer, bool live) => Write(connection =>
    {
        string key = Id(id);
        string folder = Path.Combine(directory, key);
        Directory.CreateDirectory(folder);
        var lease = live ? new FileStream(LiveLock(key), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;
        try
        {
            InsertConversation(connection, null, new Conversation(id, DateTimeOffset.UtcNow, peer));
            return lease;
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    });

    private bool InitializeDatabase()
    {
        Directory.CreateDirectory(directory);
        using var connection = OpenDatabase();
        using var version = Command(connection, null, "PRAGMA user_version");
        int schema = Convert.ToInt32(version.ExecuteScalar());
        if (schema == 0)
        {
            using var transaction = connection.BeginTransaction();
            Execute(connection, transaction, """
                CREATE TABLE sessions (
                    id TEXT PRIMARY KEY, owner TEXT NOT NULL, started INTEGER NOT NULL,
                    fingerprint TEXT NOT NULL, proof TEXT NOT NULL, archived INTEGER NOT NULL
                );
                CREATE INDEX history_by_date ON sessions(archived, started DESC, id DESC) WHERE owner = id;
                CREATE INDEX history_by_peer ON sessions(archived, fingerprint, started DESC, id DESC) WHERE owner = id;
                CREATE INDEX sessions_by_owner ON sessions(owner);
                CREATE TABLE messages (
                    sequence INTEGER PRIMARY KEY AUTOINCREMENT, owner TEXT NOT NULL, source TEXT NOT NULL, id TEXT NOT NULL,
                    timestamp INTEGER NOT NULL, outgoing INTEGER NOT NULL, delivery TEXT NOT NULL, file_name TEXT,
                    UNIQUE(source, id)
                );
                CREATE INDEX messages_by_date ON messages(owner, timestamp, sequence);
                CREATE TABLE purge (
                    owner TEXT NOT NULL, source TEXT NOT NULL, file TEXT NOT NULL, PRIMARY KEY(owner, source, file)
                );
                """);
            ImportLegacy(connection, transaction);
            Execute(connection, transaction, "PRAGMA user_version = 2");
            transaction.Commit();
        }
        else if (schema == 1)
        {
            using var transaction = connection.BeginTransaction();
            Execute(connection, transaction, "ALTER TABLE messages ADD COLUMN file_name TEXT; PRAGMA user_version = 2");
            transaction.Commit();
        }

        try
        {
            Purge(connection);
        }
        catch (IOException)
        {
            // A locked file remains queued so cleanup can be retried after restart.
        }
        catch (UnauthorizedAccessException)
        {
        }

        return true;
    }

    private void ImportLegacy(SqliteConnection connection, SqliteTransaction transaction)
    {
        foreach (string folder in Directory.EnumerateDirectories(directory))
        {
            string key = Path.GetFileName(folder);
            string index = Path.Combine(folder, "session.v1.json");
            if (!Guid.TryParseExact(key, "N", out Guid id) || !File.Exists(index))
                continue;
            Conversation record = LocalFiles.Read<Conversation>(index);
            if (record.Id != id || record.Peer is null || !record.Peer.IsValid())
                throw new InvalidDataException("本机保存的会话签名无效。");

            InsertConversation(connection, transaction, record);
            string path = Path.Combine(folder, "messages.v1.json");
            if (!File.Exists(path))
                continue;
            using var file = File.OpenRead(path);
            foreach (Message? message in JsonSerializer.DeserializeAsyncEnumerable<Message>(file).ToBlockingEnumerable())
            {
                if (message is not null && File.Exists(Path.Combine(folder, Id(message.Id) + ".txt")))
                    InsertMessage(connection, transaction, Id(id), message);
            }
        }
    }

    private void Purge(SqliteConnection connection, string? owner = null)
    {
        while (true)
        {
            var batch = new List<(string Owner, string Source, string File)>();
            using (var command = Command(connection, null, """
                SELECT owner, source, file FROM purge WHERE $owner IS NULL OR owner = $owner
                ORDER BY owner, source, file LIMIT 64
                """, ("$owner", owner)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                    batch.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }

            if (batch.Count == 0)
                return;
            using var transaction = connection.BeginTransaction();
            foreach (var item in batch)
            {
                string folder = Path.Combine(directory, Id(ParseId(item.Source)));
                if (Directory.Exists(folder))
                {
                    if (item.File.Length == 0)
                        Directory.Delete(folder, recursive: true);
                    else if (item.File == "messages.v1.json")
                        File.Delete(Path.Combine(folder, item.File));
                    else
                    {
                        string extension = Path.GetExtension(item.File);
                        if (extension is ".txt" or ".bin")
                            File.Delete(Path.Combine(folder, Id(ParseId(Path.GetFileNameWithoutExtension(item.File))) + extension));
                    }
                }

                Execute(connection, transaction, "DELETE FROM purge WHERE owner = $owner AND source = $source AND file = $file",
                    ("$owner", item.Owner), ("$source", item.Source), ("$file", item.File));
            }

            transaction.Commit();
        }
    }

    private void RequireClosed(string id)
    {
        string path = LiveLock(id);
        if (!File.Exists(path))
            return;
        try
        {
            // The connection worker holds this file open until the transfer has drained.
            using var lease = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException("请先结束这条会话的音频连接。", exception);
        }
    }

    private T Write<T>(Func<SqliteConnection, T> action)
    {
        Initialize();
        return LocalFiles.Synchronize(database, () =>
        {
            try
            {
                using var connection = OpenDatabase();
                return action(connection);
            }
            catch (SqliteException exception)
            {
                throw new IOException($"无法写入会话历史。{exception.Message}", exception);
            }
        });
    }

    private SqliteConnection Open()
    {
        Initialize();
        return OpenDatabase();
    }

    private SqliteConnection OpenDatabase()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static Conversation Find(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = Command(connection, transaction, """
            SELECT started, fingerprint, proof, archived FROM sessions WHERE id = $id AND owner = id
            """, ("$id", Id(id)));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("此会话已被删除或合并。");
        return new Conversation(id, Timestamp(reader.GetInt64(0)), ReadProof(reader.GetString(2), reader.GetString(1)),
            reader.GetBoolean(3));
    }

    private static PeerProof ReadProof(string json, string fingerprint)
    {
        PeerProof? proof = JsonSerializer.Deserialize<PeerProof>(json);
        if (proof is null || !proof.IsValid() || proof.Fingerprint != fingerprint)
            throw new InvalidDataException("本机保存的会话签名无效。");
        return proof;
    }

    private static void InsertConversation(SqliteConnection connection, SqliteTransaction? transaction, Conversation record) =>
        Execute(connection, transaction, """
            INSERT INTO sessions (id, owner, started, fingerprint, proof, archived)
            VALUES ($id, $id, $time, $peer, $proof, $archived)
            """, ("$id", Id(record.Id)), ("$time", record.StartedAt.UtcTicks), ("$peer", record.Peer.Fingerprint),
            ("$proof", JsonSerializer.Serialize(record.Peer)), ("$archived", record.Archived));

    private static int InsertMessage(SqliteConnection connection, SqliteTransaction transaction, string source, Message message) =>
        Execute(connection, transaction, """
            INSERT INTO messages (owner, source, id, timestamp, outgoing, delivery, file_name)
            SELECT id, id, $id, $time, $outgoing, $delivery, $file FROM sessions WHERE id = $source AND owner = id
            """, ("$source", source), ("$id", Id(message.Id)), ("$time", message.Timestamp.UtcTicks),
            ("$outgoing", message.Outgoing), ("$delivery", message.Delivery), ("$file", message.FileName));

    private static Message ReadMessage(SqliteDataReader reader) =>
        new(ParseId(reader.GetString(2)), Timestamp(reader.GetInt64(3)), reader.GetBoolean(4), reader.GetString(5))
        {
            Sequence = reader.GetInt64(0),
            Source = ParseId(reader.GetString(1)),
            FileName = reader.IsDBNull(6) ? null : reader.GetString(6),
        };

    private static Page<T> Limit<T>(List<T> items, int limit)
    {
        bool more = items.Count > limit;
        if (more)
            items.RemoveAt(limit);
        return new Page<T>(items, more);
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static string Id(Guid id) => id.ToString("N");

    private static Guid ParseId(string id) => Guid.ParseExact(id, "N");

    private static DateTimeOffset Timestamp(long ticks) => new(ticks, TimeSpan.Zero);

    private string LiveLock(string id) => Path.Combine(directory, id, ".live");

    private string Body(string source, string message, bool attachment) =>
        Path.Combine(directory, source, message + (attachment ? ".bin" : ".txt"));
}
