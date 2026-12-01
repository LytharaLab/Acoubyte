namespace Acoubyte.Protocol;

internal readonly record struct SendTiming(SendTransmission? Transmission, double RemainingChunksMs, int ResponseMs)
{
    public double? EstimateMilliseconds(long now)
    {
        if (Transmission is not { } current)
            return RemainingChunksMs;

        long finishedAt = current.Playback.FinishedAt;
        if (finishedAt < 0)
            return current.Playback.RemainingMilliseconds + ResponseMs + RemainingChunksMs;

        long remainingResponse = ResponseMs - Math.Max(0, now - finishedAt);
        return remainingResponse > 0 ? remainingResponse + RemainingChunksMs : null;
    }
}

internal readonly record struct OutgoingChunk(int Number, int DataBytes, bool Termination);

internal readonly record struct SendDetails(int ConfirmedChunks, string? FileName, OutgoingChunk? Chunk, SendTiming? Timing = null);
