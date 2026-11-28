using System.Numerics;

namespace Acoubyte.Modem;

internal static class TrellisCode
{
    private const int States = 64;
    private const int Memory = 6;
    private static readonly byte[] Output = Enumerable.Range(0, States * 2)
        .Select(register => (byte)(((BitOperations.PopCount((uint)register & 0x79) & 1) << 1)
            | (BitOperations.PopCount((uint)register & 0x5b) & 1))).ToArray();

    public static int CodedLength(int bytes, bool punctured)
    {
        int full = 2 * (8 * bytes + Memory);
        return punctured ? (full / 6 * 4) + (full % 6 == 2 ? 2 : full % 6 == 4 ? 3 : 0) : full;
    }

    public static byte[] Encode(ReadOnlySpan<byte> bytes, bool punctured)
    {
        var coded = new byte[CodedLength(bytes.Length, punctured)];
        int register = 0;
        int index = 0;
        for (int step = 0; step < bytes.Length * 8 + Memory; step++)
        {
            int bit = step < bytes.Length * 8 ? (bytes[step / 8] >> (7 - step % 8)) & 1 : 0;
            register = ((register << 1) | bit) & 127;
            if (!punctured || step % 3 != 2)
                coded[index++] = (byte)(Output[register] >> 1);
            if (!punctured || step % 3 != 1)
                coded[index++] = (byte)(Output[register] & 1);
        }

        var interleaved = new byte[coded.Length];
        Interleave(coded, interleaved);
        return interleaved;
    }

    public static byte[] Decode(ReadOnlySpan<float> soft, int bytes, bool punctured, out int corrected)
    {
        var ordered = new float[CodedLength(bytes, punctured)];
        Interleave(ordered, soft[..ordered.Length]);
        int steps = bytes * 8 + Memory;
        var survivor = new byte[steps * States];
        Span<float> old = stackalloc float[States];
        Span<float> next = stackalloc float[States];
        old.Fill(float.NegativeInfinity);
        old[0] = 0;
        int index = 0;
        for (int step = 0; step < steps; step++)
        {
            float a = !punctured || step % 3 != 2 ? ordered[index++] : 0;
            float b = !punctured || step % 3 != 1 ? ordered[index++] : 0;
            for (int state = 0; state < States; state++)
            {
                int p = state >> 1;
                byte first = Output[state];
                byte second = Output[state | States];
                float firstScore = old[p] + ((first & 2) == 0 ? a : -a) + ((first & 1) == 0 ? b : -b);
                float secondScore = old[p | (States / 2)] + ((second & 2) == 0 ? a : -a)
                    + ((second & 1) == 0 ? b : -b);
                survivor[step * States + state] = (byte)(secondScore > firstScore ? States / 2 : 0);
                next[state] = Math.Max(firstScore, secondScore);
            }

            Span<float> swap = old;
            old = next;
            next = swap;
        }

        var result = new byte[bytes];
        int traceback = 0;
        for (int step = steps - 1; step >= 0; step--)
        {
            if (step < bytes * 8)
                result[step / 8] |= (byte)((traceback & 1) << (7 - step % 8));
            traceback = (traceback >> 1) | survivor[step * States + traceback];
        }

        byte[] encoded = Encode(result, punctured);
        corrected = 0;
        for (int i = 0; i < encoded.Length; i++)
        {
            if (Math.Abs(soft[i]) > 0.0001f && (soft[i] < 0) != (encoded[i] != 0))
                corrected++;
        }

        return result;
    }

    private static void Interleave(ReadOnlySpan<byte> ordered, Span<byte> interleaved)
    {
        int columns = (ordered.Length + 30) / 31;
        int index = 0;
        for (int col = 0; col < columns; col++)
        for (int i = col; i < ordered.Length; i += columns)
            interleaved[index++] = ordered[i];
    }

    private static void Interleave(Span<float> ordered, ReadOnlySpan<float> interleaved)
    {
        int columns = (ordered.Length + 30) / 31;
        int index = 0;
        for (int col = 0; col < columns; col++)
        for (int i = col; i < ordered.Length; i += columns)
            ordered[i] = interleaved[index++];
    }
}
