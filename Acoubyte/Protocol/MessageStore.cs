using System.Text;

namespace Acoubyte.Protocol;

public sealed class MessageStore : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Lazy<string> directory;

    public MessageStore()
        : this(null)
    {
    }

    internal MessageStore(string? dataRoot)
    {
        directory = new Lazy<string>(() => dataRoot is null
            ? Directory.CreateTempSubdirectory("Acoubyte-").FullName
            : Directory.CreateDirectory(Path.Combine(dataRoot, $".spool-{Guid.NewGuid():N}")).FullName);
    }

    public sealed record TextMessage(Guid Id, string Path, string Preview, long ByteCount, bool Truncated, bool Outgoing)
    {
        public string? FileName { get; init; }
    }

    public async Task<TextMessage> FromTextAsync(string text, CancellationToken cancellationToken = default)
    {
        using var reader = new StringReader(text);
        return await ImportAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TextMessage> FromFileAsync(Stream source, CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(source, Utf8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return await ImportAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TextMessage> FromAttachmentAsync(Stream source, string fileName, CancellationToken cancellationToken = default)
    {
        AttachmentHeader.ValidateName(fileName);
        Guid id = Guid.NewGuid();
        string path = NewPath(id, attachment: true);
        try
        {
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            await source.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            return new TextMessage(id, path, "", file.Length, false, true) { FileName = fileName };
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    public string NewPath(Guid id) => NewPath(id, attachment: false);

    internal string NewPath(Guid id, bool attachment) => Path.Combine(directory.Value, id.ToString("N") + (attachment ? ".bin" : ".txt"));

    public TextMessage Finish(Guid id, bool outgoing) => Read(NewPath(id), id, outgoing);

    internal TextMessage FinishAttachment(Guid id, string fileName) => Read(NewPath(id, attachment: true), id, false, fileName);

    internal static TextMessage Read(string path, Guid id, bool outgoing, string? fileName = null)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (fileName is not null)
            return new TextMessage(id, path, "", file.Length, false, outgoing) { FileName = fileName };
        using var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: false);
        var buffer = new char[4001];
        int count = reader.ReadBlock(buffer, 0, buffer.Length);
        int displayed = Math.Min(count, 4000);
        if (displayed == 4000 && char.IsHighSurrogate(buffer[displayed - 1]))
            displayed--;
        return new TextMessage(id, path, new string(buffer, 0, displayed), file.Length, count > displayed, outgoing);
    }

    public void Dispose()
    {
        if (!directory.IsValueCreated)
            return;
        foreach (string file in Directory.EnumerateFiles(directory.Value))
            File.Delete(file);
        Directory.Delete(directory.Value);
    }

    private async Task<TextMessage> ImportAsync(TextReader reader, CancellationToken cancellationToken)
    {
        Guid id = Guid.NewGuid();
        string path = NewPath(id);
        try
        {
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16384, true))
            await using (var writer = new StreamWriter(file, Utf8, 16384, leaveOpen: false))
            {
                var buffer = new char[16384];
                int count;
                while ((count = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                    await writer.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            }

            return Finish(id, true);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }
}
