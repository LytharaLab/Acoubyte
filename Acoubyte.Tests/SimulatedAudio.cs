using System.Diagnostics;
using Acoubyte.Audio;
using Acoubyte.Modem;

namespace Acoubyte.Tests;

internal sealed class SimulatedAudio(SimulatedAudio.Clock clock) : IProgressAudioDuplex
{
    private readonly List<SimulatedAudio> recipients = [];
    private readonly object capture = new();
    private long airSamples;
    private int bursts;
    private int playingSamples;

    public event Action<ReadOnlyMemory<float>>? Input;

    public event Action<Exception>? Faulted;

    public Func<ReadOnlyMemory<float>, float[]?> Path { get; set; } = wave => wave.ToArray();

    public Func<float[], Task<float[]>>? Codec { get; init; }

    public Func<CancellationToken, Task>? AtMidpoint { get; set; }

    public long AirSamples => Interlocked.Read(ref airSamples);

    public int Bursts => Volatile.Read(ref bursts);

    public int PlayingSamples => Volatile.Read(ref playingSamples);

    public void Connect(params SimulatedAudio[] targets) => recipients.AddRange(targets);

    public void ReportFault(Exception exception) => Faulted?.Invoke(exception);

    public Task PlayAsync(ReadOnlyMemory<float> waveform, CancellationToken cancellationToken) => PlayAsync(waveform, null, cancellationToken);

    public async Task PlayAsync(ReadOnlyMemory<float> waveform, Action<int>? samplesWritten, CancellationToken cancellationToken)
    {
        Interlocked.Add(ref airSamples, waveform.Length);
        Interlocked.Increment(ref bursts);
        Volatile.Write(ref playingSamples, waveform.Length);
        try
        {
            float[]? heard = Path(waveform);
            Task<float[]>? encoded = heard is not null && Codec is { } run ? run(heard) : null;
            double seconds = (double)waveform.Length / ModemProfile.SampleRate;
            if (AtMidpoint is { } checkpoint && samplesWritten is not null)
            {
                seconds /= 2;
                await Task.Delay(TimeSpan.FromSeconds(seconds), clock, cancellationToken);
                samplesWritten(waveform.Length / 2);
                await checkpoint(cancellationToken);
            }
            await Task.Delay(TimeSpan.FromSeconds(seconds), clock, cancellationToken);
            samplesWritten?.Invoke(waveform.Length);
            if (encoded is not null)
                heard = await encoded;
            if (heard is null)
                return;

            foreach (SimulatedAudio recipient in recipients)
                recipient.Deliver(heard);
        }
        finally
        {
            Volatile.Write(ref playingSamples, 0);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void Deliver(float[] wave)
    {
        lock (capture)
        {
            for (int i = 0; i < wave.Length; i += 237)
                Input?.Invoke(wave.AsMemory(i, Math.Min(237, wave.Length - i)));
        }
    }

    internal sealed class Clock(double speed) : TimeProvider
    {
        private readonly long start = Stopwatch.GetTimestamp();

        public override long GetTimestamp() => start + (long)((Stopwatch.GetTimestamp() - start) * speed);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => System.CreateTimer(callback, state, Scale(dueTime), Scale(period));

        private TimeSpan Scale(TimeSpan input) => input == Timeout.InfiniteTimeSpan ? input : input / speed;
    }
}
