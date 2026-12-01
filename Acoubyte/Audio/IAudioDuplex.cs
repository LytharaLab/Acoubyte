namespace Acoubyte.Audio;

public interface IAudioDuplex : IAsyncDisposable
{
    event Action<ReadOnlyMemory<float>>? Input;

    event Action<Exception>? Faulted;

    Task PlayAsync(ReadOnlyMemory<float> waveform, CancellationToken cancellationToken);
}

internal interface IProgressAudioDuplex : IAudioDuplex
{
    Task PlayAsync(ReadOnlyMemory<float> waveform, Action<int> samplesWritten, CancellationToken cancellationToken);
}
