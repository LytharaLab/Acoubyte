namespace Acoubyte.Audio;

public interface IAudioDuplex : IAsyncDisposable
{
    event Action<ReadOnlyMemory<float>>? Input;

    event Action<Exception>? Faulted;

    Task PlayAsync(ReadOnlyMemory<float> waveform, CancellationToken cancellationToken);
}
