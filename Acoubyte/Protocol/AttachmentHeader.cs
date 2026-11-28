using System.Buffers.Binary;
using System.Text;

namespace Acoubyte.Protocol;

internal sealed class AttachmentHeader
{
    private const int PrefixSize = sizeof(ushort) + sizeof(long);
    private const int MaxNameBytes = 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly byte[] buffer = new byte[PrefixSize + MaxNameBytes];
    private int length;

    public string? FileName { get; private set; }

    public long FileLength { get; private set; }

    public static byte[] Encode(string name, long size)
    {
        ValidateName(name);
        int byteCount = Utf8.GetByteCount(name);
        var header = new byte[PrefixSize + byteCount];
        BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)byteCount);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(sizeof(ushort)), size);
        Utf8.GetBytes(name, header.AsSpan(PrefixSize));
        return header;
    }

    public ReadOnlySpan<byte> Read(ReadOnlySpan<byte> payload)
    {
        if (FileName is not null)
            return payload;
        payload = Copy(payload, PrefixSize);
        if (length < PrefixSize)
            return [];

        int nameBytes = BinaryPrimitives.ReadUInt16LittleEndian(buffer);
        long fileLength = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(sizeof(ushort)));
        if (nameBytes is 0 or > MaxNameBytes || fileLength < 0)
            throw new InvalidDataException("对端发来了无效的文件信息。");
        int headerLength = PrefixSize + nameBytes;
        payload = Copy(payload, headerLength);
        if (length < headerLength)
            return [];

        string name = Utf8.GetString(buffer, PrefixSize, nameBytes);
        ValidateName(name);
        FileName = name;
        FileLength = fileLength;
        return payload;
    }

    public static void ValidateName(string name)
    {
        if (name.Length is 0 or > 255 || name[^1] is ' ' or '.'
            || name.AsSpan().IndexOfAny("<>:\"/\\|?*") >= 0 || name.Any(char.IsControl))
            throw new InvalidDataException("文件名必须是可保存的单个文件名。");
        if (Utf8.GetByteCount(name) > MaxNameBytes)
            throw new InvalidDataException("文件名过长。");
        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "123456789¹²³".Contains(stem[3])))
            throw new InvalidDataException("文件名使用了 Windows 保留名称。");
    }

    private ReadOnlySpan<byte> Copy(ReadOnlySpan<byte> payload, int target)
    {
        int count = Math.Min(Math.Max(0, target - length), payload.Length);
        payload[..count].CopyTo(buffer.AsSpan(length));
        length += count;
        return payload[count..];
    }
}
