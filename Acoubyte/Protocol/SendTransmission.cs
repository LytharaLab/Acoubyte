namespace Acoubyte.Protocol;

internal sealed record SendTransmission(Guid MessageId, int ChunkNumber, bool Retrying, PlaybackProgress Playback,
    IReadOnlyList<PayloadWaveRange> PayloadRanges)
{
    public double PlayedBytes
    {
        get
        {
            int position = Playback.Samples;
            double bytes = 0;
            // Coding and interleaving spread the payload across each frame body.
            foreach (var range in PayloadRanges)
                bytes += range.PlayedBytes(position);
            return bytes;
        }
    }
}

internal readonly record struct PayloadWaveRange(int Start, int Length, int DataBytes)
{
    public double PlayedBytes(int position) => DataBytes * Math.Clamp((double)(position - Start) / Length, 0, 1);
}
