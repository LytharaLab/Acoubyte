using Acoubyte.Modem;

namespace Acoubyte.Protocol;

internal sealed class PlaybackProgress(int totalSamples)
{
    private int samples;
    private long finishedAt = -1;

    public int TotalSamples { get; } = totalSamples;

    public int Samples => Volatile.Read(ref samples);

    public long FinishedAt => Volatile.Read(ref finishedAt);

    public double RemainingMilliseconds => (TotalSamples - Samples) * (1000d / ModemProfile.SampleRate);

    public void Report(int written) => Volatile.Write(ref samples, written);

    public void Finish(long now)
    {
        Report(TotalSamples);
        Volatile.Write(ref finishedAt, now);
    }
}
