namespace Acoubyte.Modem;

internal static class Checksums
{
    private static readonly uint[] Crc32Table = Enumerable.Range(0, 256).Select(value =>
    {
        var state = (uint)value;
        for (int bit = 0; bit < 8; bit++)
            state = (state & 1) == 0 ? state >> 1 : (state >> 1) ^ 0x82f63b78;
        return state;
    }).ToArray();

    public static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
            crc = (crc >> 8) ^ Crc32Table[(byte)(crc ^ value)];
        return ~crc;
    }

    public static ushort Crc16(ReadOnlySpan<byte> bytes)
    {
        ushort crc = ushort.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= (ushort)(value << 8);
            for (int bit = 0; bit < 8; bit++)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x1021 : 0));
        }

        return crc;
    }
}
