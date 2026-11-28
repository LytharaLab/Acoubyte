using System.Text;

namespace Acoubyte.Protocol;

public sealed class MessageStore : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string directory = Directory.CreateTempSubdirectory("Acoubyte-").FullName;

    public sealed record TextMessage(Guid Id, string Path, string Preview, long ByteCount, bool Truncated, bool Outgoing);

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

    public string NewPath(Guid id) => Path.Combine(directory, id.ToString("N") + ".txt");

    public TextMessage Finish(Guid id, bool outgoing) => Read(NewPath(id), id, outgoing);

    internal static TextMessage Read(string path, Guid id, bool outgoing)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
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
        foreach (string file in Directory.EnumerateFiles(directory))
            File.Delete(file);
        Directory.Delete(directory);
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
