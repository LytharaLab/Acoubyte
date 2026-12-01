using Acoubyte.Audio;

namespace Acoubyte.AudioBridge;

internal sealed class BridgeDirection
{
    private static readonly byte[] Silence = new byte[PcmWebSocket.BytesPerFrame];
    private ImpairmentSettings settings = ImpairmentSettings.Clean;
    private ImpairmentSettings? applied;
    private BridgePeer? lastSource;
    private ImpairmentProcessor? processor;
    private long received;
    private long forwarded;
    private long dropped;
    private long clipped;
    private long underruns;
    private long overflows;
    private double inputRms;
    private double outputRms;

    public void Configure(ImpairmentSettings next) => Volatile.Write(ref settings, next);

    public object Snapshot()
    {
        var current = Volatile.Read(ref settings);
        return new
        {
            settings = current.Values,
            clean = current.IsClean,
            received = Interlocked.Read(ref received),
            forwarded = Interlocked.Read(ref forwarded),
            dropped = Interlocked.Read(ref dropped),
            clipped = Interlocked.Read(ref clipped),
            underruns = Interlocked.Read(ref underruns),
            overflows = Interlocked.Read(ref overflows),
            inputRms = Volatile.Read(ref inputRms),
            outputRms = Volatile.Read(ref outputRms),
        };
    }

    public void Tick(BridgePeer? source, BridgePeer? destination)
    {
        var current = Volatile.Read(ref settings);
        if (current != applied || source != lastSource)
        {
            processor = current.IsClean ? null : new ImpairmentProcessor(current);
            applied = current;
            lastSource = source;
        }

        byte[]? frame = source?.ReadFrame();
        if (frame is not null)
            Interlocked.Increment(ref received);
        else if (source is not null)
            Interlocked.Increment(ref underruns);
        if (source is null && destination is null)
        {
            Volatile.Write(ref inputRms, 0);
            Volatile.Write(ref outputRms, 0);
            return;
        }

        Span<float> samples = stackalloc float[PcmWebSocket.SamplesPerFrame];
        byte[] output = frame ?? Silence;
        PcmWebSocket.Decode(output, samples);
        double before = Rms(samples);
        double after = before;
        if (processor is not null)
        {
            var result = processor.Process(samples);
            if (result.Dropped)
                Interlocked.Increment(ref dropped);
            Interlocked.Add(ref clipped, result.Clipped);
            output = new byte[PcmWebSocket.BytesPerFrame];
            PcmWebSocket.Encode(samples, output);
            after = Rms(samples);
        }
        Volatile.Write(ref inputRms, Math.Max(before, 0.89 * inputRms));
        Volatile.Write(ref outputRms, Math.Max(after, 0.89 * outputRms));
        if (destination is null)
            return;
        if (destination.SendFrame(output))
            Interlocked.Increment(ref forwarded);
        else
        {
            Interlocked.Increment(ref overflows);
            destination.Abort();
        }
    }

    private static double Rms(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (float sample in samples)
            sum += sample * sample;
        return Math.Sqrt(sum / samples.Length);
    }
}
