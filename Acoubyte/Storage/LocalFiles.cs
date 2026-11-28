using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Acoubyte.Storage;

internal static class LocalFiles
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string Root { get; } = Path.GetFullPath(
        Environment.GetEnvironmentVariable("ACOUBYTE_DATA_DIR") is { Length: > 0 } custom
            ? custom : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Acoubyte"));

    public static T Read<T>(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(input, Json) ?? throw new InvalidDataException($"无法读取 {Path.GetFileName(path)}。");
    }

    public static void Write<T>(string path, T value, bool overwrite = true) =>
        Write(path, stream => JsonSerializer.Serialize(stream, value, Json), overwrite);

    public static void Write(string path, Action<Stream> write, bool overwrite = true)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(file);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static T Synchronize<T>(string path, Func<T> action)
    {
        string canonical = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
            canonical = canonical.ToUpperInvariant();
        string name = "Acoubyte-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        using var mutex = new Mutex(false, name);
        try
        {
            mutex.WaitOne();
        }
        catch (AbandonedMutexException)
        {
            // The previous owner exited. Atomic replacement keeps the previous committed file readable.
        }

        try
        {
            return action();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }
}
