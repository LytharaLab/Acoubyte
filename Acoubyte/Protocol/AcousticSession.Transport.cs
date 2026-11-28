using Acoubyte.Modem;
using Phase = Acoubyte.Protocol.LinkStatus.Phase;

namespace Acoubyte.Protocol;

public sealed partial class AcousticSession
{
    private readonly TurnFragments fragments = new();
    private bool preferDuplex;
    private bool useBursts;
    private bool fullDuplex;
    private bool duplexStarted;
    private Task? duplexPlayback;
    private ulong duplexTurn = 1;
    private ulong lastDuplexTurn;
    private long duplexLastSent;
    private long duplexRetryAt;
    private int duplexRetries;
    private bool duplexRespond;
    private bool duplexRelease;
    private bool duplexReleaseSent;

    private void ConfigureTransport(Turn peerTurn)
    {
        useBursts = supportBurst && peerTurn.AdvertisesBurst;
        fullDuplex = useBursts && preferDuplex && peerTurn.AdvertisesDuplex;
        duplexStarted = fullDuplex && caller;
    }

    private int PayloadCapacity(byte profile)
    {
        int payload = ModemProfile.All[profile].PayloadBytes;
        return useBursts && profile >= 3 ? payload * TurnFragments.Frames : payload;
    }

    private Turn? ReadTurn(byte[] body, bool fragmented, AcousticReceiver.Frame frame)
    {
        if (!IsDataFrame(frame) || (fragmented && !useBursts))
            return null;
        if (fragmented)
        {
            lastContact = Now;
            return fragments.Accept(body) is { } complete ? Turn.Read(complete) : null;
        }

        fragments.Clear();
        return Turn.Read(body);
    }

    private async Task SendTurnAsync(Wire.Kind kind, Wire.Kind part, Turn turn)
    {
        stop.Token.ThrowIfCancellationRequested();
        await FinishDuplexPlaybackAsync().ConfigureAwait(false);
        await audio.PlayAsync(TurnWave(kind, part, turn, DataFormat(txProfile, txModes)), stop.Token).ConfigureAwait(false);
    }

    private float[] TurnWave(Wire.Kind kind, Wire.Kind part, Turn turn, FrameFormat format)
    {
        byte[] body = turn.Encode();
        if (body.Length <= TurnFragments.SingleBody)
            return AcousticModem.Encode(cipher!.Seal(kind, body), format);

        var waves = new List<float[]>(TurnFragments.Frames);
        for (int offset = 0; offset < body.Length; offset += TurnFragments.PartBody)
            waves.Add(AcousticModem.Encode(cipher!.Seal(part, TurnFragments.Pack(body, offset)), format));
        var result = new float[waves.Sum(wave => wave.Length)];
        int position = 0;
        foreach (float[] wave in waves)
        {
            wave.CopyTo(result, position);
            position += wave.Length;
        }

        return result;
    }

    private static int TurnAirTime(int packetSize, FrameFormat format)
    {
        int remaining = packetSize - SecureOverhead;
        if (remaining <= TurnFragments.SingleBody)
            return AirTime(packetSize, format);
        int duration = 0;
        while (remaining > 0)
        {
            int length = Math.Min(remaining, TurnFragments.PartBody);
            duration += AirTime(ModemProfile.MaxFrameBytes - TurnFragments.PartBody + length, format);
            remaining -= length;
        }

        return duration;
    }

    private async Task TickDuplexAsync(long now)
    {
        if (duplexPlayback is { IsCompleted: false })
            return;
        await FinishDuplexPlaybackAsync().ConfigureAwait(false);

        if (step == Step.Linger)
        {
            if (now >= expires)
                Reset("双方已确认关闭");
            else if (duplexRespond)
                PlayDuplex([], Turn.Flags.Closing | Turn.Flags.Drained | Turn.Flags.Release);
            return;
        }

        if (now - lastContact > PeerSilence)
        {
            Reset(failure: "全双工线路已失联。请检查输入与输出是否串音。");
            return;
        }

        if (duplexReleaseSent && !caller)
        {
            ReleaseConversation();
            expires = now + 32_000;
            Set(Step.Linger, listen ? Phase.Listening : Phase.Idle, "双方已确认关闭");
            return;
        }

        bool waiting = transfer!.AwaitingAcknowledgment;
        bool retry = waiting && now >= duplexRetryAt;
        if (retry)
        {
            if (++duplexRetries > 6)
            {
                Reset(failure: "全双工传输连续重传未获确认，音频通道已中断。");
                return;
            }

            retries++;
            stableTurns = 0;
            txProfile = txModes.AtMost(FallBack(txProfile));
        }

        byte[] chunk = retry || (!waiting && transfer.Queued > 0) ? transfer.Next(PayloadCapacity(txProfile)) : [];
        Turn.Flags flags = LocalFlags();
        if (ClosingReady())
        {
            if (duplexRelease || (caller && closeConfirmed))
                flags |= Turn.Flags.Release;
            else if (caller || closeConfirmed)
                flags |= Turn.Flags.Finish;
        }

        if (chunk.Length == 0 && !duplexRespond && now - duplexLastSent < KeepAlive)
            return;
        if (chunk.Length > 0)
        {
            int reverseTime = TurnAirTime(ExchangeOverhead + PayloadCapacity(rxProfile), DataFormat(rxProfile, rxModes));
            duplexRetryAt = now + TurnAirTime(SecureOverhead + Turn.Header + chunk.Length, DataFormat(txProfile, txModes))
                + reverseTime + ResponseMargin + PlaybackAllowance;
        }

        PlayDuplex(chunk, flags);
    }

    private void PlayDuplex(byte[] chunk, Turn.Flags flags)
    {
        var turn = new Turn(checked(++duplexTurn), transfer!.Acknowledgment, flags, rxProfile, chunk);
        var waveform = TurnWave(Wire.Kind.Duplex, Wire.Kind.DuplexPart, turn, DataFormat(txProfile, txModes));
        duplexRespond = false;
        duplexLastSent = Now;
        duplexReleaseSent |= flags.HasFlag(Turn.Flags.Release);
        duplexPlayback = audio.PlayAsync(waveform, stop.Token);
        Publish();
    }

    private void ReceiveDuplex(Turn turn, byte profile)
    {
        if (turn.Number <= lastDuplexTurn)
            return;
        lastDuplexTurn = turn.Number;
        lastContact = Now;
        rxProfile = profile;
        if (step == Step.Linger)
        {
            duplexRespond |= turn.State.HasFlag(Turn.Flags.Release);
            return;
        }

        duplexStarted = true;
        duplexRespond |= turn.Chunk.Length > 0;
        bool waiting = transfer!.AwaitingAcknowledgment;
        Apply(turn);
        if (waiting && !transfer.AwaitingAcknowledgment)
        {
            duplexRetries = 0;
            if (++stableTurns >= 5)
            {
                txProfile = txModes.Next(txProfile);
                stableTurns = 0;
            }
        }

        if (ClosingReady())
        {
            if (turn.State.HasFlag(Turn.Flags.Finish) && !closeConfirmed)
            {
                closeConfirmed = true;
                duplexRespond = true;
            }

            if (turn.State.HasFlag(Turn.Flags.Release) && closeConfirmed)
            {
                if (caller && duplexReleaseSent)
                {
                    Reset("双方已确认关闭");
                    return;
                }

                if (!caller)
                    duplexRelease = duplexRespond = true;
            }
        }

        Publish();
    }

    private async Task FinishDuplexPlaybackAsync()
    {
        if (duplexPlayback is not { } playing)
            return;
        duplexPlayback = null;
        try
        {
            await playing.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private void ResetTransport()
    {
        fragments.Clear();
        useBursts = fullDuplex = duplexStarted = duplexRespond = duplexRelease = duplexReleaseSent = false;
        duplexTurn = 1;
        lastDuplexTurn = 0;
        duplexLastSent = duplexRetryAt = 0;
        duplexRetries = 0;
    }
}
