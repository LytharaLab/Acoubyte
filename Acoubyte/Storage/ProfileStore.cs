using System.Security.Cryptography;
using System.Text;

namespace Acoubyte.Storage;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class ProfileStore(string root)
{
    private const string PasswordPurpose = "profile passwords version 1";
    private readonly string path = Path.Combine(root, "profiles.v1.json");

    public sealed record Settings(string? InputId = null, bool InputLoopback = false, string? OutputId = null,
        bool RobustMode = false, bool MonitorOutput = false, string? MonitorId = null, string InboundPassword = "",
        string OutboundPassword = "", string ExpectedPeer = "", bool MonitorInput = false, bool FullDuplex = true,
        bool UseAudioBridge = false, string? AudioBridgeEndpoint = null);

    public sealed record Summary(Guid Id, string Name)
    {
        public override string ToString() => Name;
    }

    public (Guid Active, Summary[] Profiles) List()
    {
        Database data = Read();
        return (data.Active, data.Entries.Select(profile => new Summary(profile.Id, profile.Name)).ToArray());
    }

    public Settings Load(Guid id, bool activate = false) => LocalFiles.Synchronize(path, () =>
    {
        Database data = Read();
        Entry entry = Find(data, id);
        Settings settings = entry.Settings with
        {
            InboundPassword = Decode(entry.Inbound),
            OutboundPassword = Decode(entry.Outbound),
        };
        if (activate && data.Active != id)
            LocalFiles.Write(path, data with { Active = id });
        return settings;
    });

    public Summary Save(Guid? id, string name, Settings settings) => LocalFiles.Synchronize(path, () =>
    {
        Database data = Read();
        name = name.Trim();
        if (name.Length is < 1 or > 48)
            throw new ArgumentException("配置名称须为 1 至 48 个字符。");
        if (id is { } existing)
            Find(data, existing);
        if (data.Entries.Any(profile => profile.Id != id && profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("已有同名配置。");
        Guid saved = id ?? Guid.NewGuid();
        var entry = new Entry(saved, name, settings with { InboundPassword = "", OutboundPassword = "" },
            Encode(settings.InboundPassword), Encode(settings.OutboundPassword));
        if (id is null)
            data.Entries.Add(entry);
        else
            data.Entries[data.Entries.FindIndex(profile => profile.Id == saved)] = entry;
        LocalFiles.Write(path, data with { Active = saved });
        return new Summary(saved, name);
    });

    public void Delete(Guid id) => LocalFiles.Synchronize(path, () =>
    {
        Database data = Read();
        if (id == Guid.Empty || id == data.Active)
            throw new InvalidOperationException("请先切换配置。默认配置始终保留。");
        data.Entries.Remove(Find(data, id));
        LocalFiles.Write(path, data);
        return true;
    });

    private Database Read() => File.Exists(path) ? LocalFiles.Read<Database>(path)
        : new Database(Guid.Empty, [new Entry(Guid.Empty, "默认", new Settings(), null, null)]);

    private static Entry Find(Database data, Guid id) => data.Entries.Find(profile => profile.Id == id)
        ?? throw new KeyNotFoundException("找不到这份配置。");

    private static byte[]? Encode(string value)
    {
        if (value.Length == 0)
            return null;
        byte[] text = Encoding.UTF8.GetBytes(value);
        try
        {
            return UserSecrets.Protect(text, PasswordPurpose);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(text);
        }
    }

    private static string Decode(byte[]? value)
    {
        if (value is null)
            return "";
        byte[] text = UserSecrets.Unprotect(value, PasswordPurpose);
        try
        {
            return Encoding.UTF8.GetString(text);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(text);
        }
    }

    private sealed record Database(Guid Active, List<Entry> Entries);

    private sealed record Entry(Guid Id, string Name, Settings Settings, byte[]? Inbound, byte[]? Outbound);
}
