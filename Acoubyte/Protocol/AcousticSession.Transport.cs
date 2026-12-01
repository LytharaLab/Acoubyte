using Acoubyte.Modem;
using Phase = Acoubyte.Protocol.LinkStatus.Phase;

namespace Acoubyte.Protocol;

public sealed partial class AcousticSession
{
    private const int RescueSilence = 30_000;
    private const int SlowPacketBytes = 160;
    private const int Linger = 32_000;
    private const int RescueLinger = 75_000;
    private static readonly int MaxRescueTurnTime = TurnAirTime(SecureOverhead + TurnFragments.Frames * TurnFragments.PartBody,
        FrameFormat.Rescue) + ResponseMargin;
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
    private long slowTurnUntil;

    private void ConfigureTransport(Turn peerTurn)
    {
        useBursts = supportBurst && peerTurn.AdvertisesBurst;
        fullDuplex = useBursts && preferDuplex && peerTurn.AdvertisesDuplex;
        duplexStarted = fullDuplex && caller;
    }

    private int PayloadCapacity(byte profile)
    {
        int payload = ModemProfile.All[profile].PayloadBytes;
        return useBursts && profile is >= 3 and <= ModemProfile.Fastest ? payload * TurnFragments.Frames : payload;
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
        OperationToken.ThrowIfCancellationRequested();
        await FinishDuplexPlaybackAsync().ConfigureAwait(false);
        await PlayTurnAsync(kind, part, turn, DataFormat(txProfile, txModes)).ConfigureAwait(false);
    }

    private Task PlayTurnAsync(Wire.Kind kind, Wire.Kind part, Turn turn, FrameFormat format)
    {
        CancellationToken token = OperationToken;
        token.ThrowIfCancellationRequested();
        MessageSendProgress? message = ReferenceEquals(transfer?.PendingChunk, turn.Chunk) ? transfer?.SendProgress : null;
        OutgoingChunk? chunkDetails = message is null ? null : transfer!.Details.Chunk;
        if (chunkDetails is { } preparing)
            ShowActivity(preparing.Termination ? "正在组装终止帧" : $"正在为第 {preparing.Number} 块组帧与调制");
        float[]? notice = format.IsRescue && SecureOverhead + Turn.Header + turn.Chunk.Length > SlowPacketBytes
            ? AcousticModem.Encode(cipher!.Seal(Wire.Kind.RescueNotice, []), format) : null;
        List<PayloadWaveRange>? ranges = chunkDetails is not null ? [] : null;
        int lead = notice?.Length ?? 0;
        float[] wave = TurnWave(kind, part, turn, format, ranges, chunkDetails?.DataBytes ?? 0, lead);
        var progress = new PlaybackProgress(lead + wave.Length);
        if (message is { } sending && chunkDetails is { } chunk)
        {
            bool retrying = transmission is { } previous && previous.MessageId == sending.MessageId && previous.ChunkNumber == chunk.Number;
            transmission = new SendTransmission(sending.MessageId, chunk.Number, retrying, progress, ranges!);
            string action = chunk.Termination ? "正在发送终止指令" : retrying ? $"正在重传第 {chunk.Number} 块" : $"正在发送第 {chunk.Number} 块";
            activity = new LinkActivity(action, chunk.Termination ? "等待对端确认终止" : "等待对端确认数据块", progress);
        }
        else
        {
            (string sendingControl, string waiting) = kind switch
            {
                Wire.Kind.Poll => ("正在发送轮转请求", "等待对端响应"),
                Wire.Kind.Reply => ("正在发送轮转回执", "等待下一轮请求"),
                _ => ("正在发送确认或保活帧", ""),
            };
            activity = new LinkActivity(sendingControl, waiting, progress);
        }

        Publish();
        return PlayTrackedAsync(wave, progress, token, notice);
    }

    private float[] TurnWave(Wire.Kind kind, Wire.Kind part, Turn turn, FrameFormat format, List<PayloadWaveRange>? ranges,
        int payloadBytes, int lead)
    {
        byte[] body = turn.Encode();
        if (body.Length <= TurnFragments.SingleBody)
        {
            var packet = cipher!.Seal(kind, body);
            AddRange(packet.Length, lead, payloadBytes);
            return AcousticModem.Encode(packet, format);
        }

        var waves = new List<float[]>(TurnFragments.Frames);
        int position = lead;
        int payloadStart = body.Length - payloadBytes;
        for (int offset = 0; offset < body.Length; offset += TurnFragments.PartBody)
        {
            var packet = cipher!.Seal(part, TurnFragments.Pack(body, offset));
            int end = Math.Min(body.Length, offset + TurnFragments.PartBody);
            AddRange(packet.Length, position, end - Math.Max(offset, payloadStart));
            var wave = AcousticModem.Encode(packet, format);
            waves.Add(wave);
            position += wave.Length;
        }

        var result = new float[position - lead];
        position = 0;
        foreach (float[] wave in waves)
        {
            wave.CopyTo(result, position);
            position += wave.Length;
        }

        return result;

        void AddRange(int packetSize, int start, int bytes)
        {
            if (ranges is null || bytes <= 0)
                return;
            int gap = format.Profile is > 0 and <= ModemProfile.Fastest ? AcousticModem.QamGap : 0;
            ranges.Add(new PayloadWaveRange(start + AcousticModem.BodyStart(format) + gap,
                AcousticModem.BodyLength(packetSize, format) - gap, bytes));
        }
    }

    private static int TurnAirTime(int packetSize, FrameFormat format)
    {
        int remaining = packetSize - SecureOverhead;
        int duration = format.IsRescue && packetSize > SlowPacketBytes ? AirTime(SecureOverhead, format) : 0;
        if (remaining <= TurnFragments.SingleBody)
            return duration + AirTime(packetSize, format);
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

        if (PeerTimedOut(now))
        {
            Reset(failure: "全双工线路已失联。请检查输入与输出是否串音。");
            return;
        }

        if (duplexReleaseSent && !caller)
        {
            ReleaseConversation();
            expires = now + (txProfile == ModemProfile.Rescue ? RescueLinger : Linger);
            Set(Step.Linger, listen ? Phase.Listening : Phase.Idle, "双方已确认关闭");
            return;
        }

        bool waiting = transfer!.AwaitingAcknowledgment;
        if (supportRescue && now >= slowTurnUntil && now - lastContact > RescueSilence && rxProfile != ModemProfile.Rescue)
            txProfile = ModemProfile.Rescue;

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
            txProfile = FallBack(txProfile, txModes, duplexRetries);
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
            byte replyProfile = txProfile == ModemProfile.Rescue ? ModemProfile.Rescue : rxProfile;
            int reverseTime = TurnAirTime(ExchangeOverhead + PayloadCapacity(replyProfile), DataFormat(replyProfile, rxModes));
            duplexRetryAt = now + TurnAirTime(SecureOverhead + Turn.Header + chunk.Length, DataFormat(txProfile, txModes))
                + reverseTime + ResponseMargin + PlaybackAllowance;
        }

        PlayDuplex(chunk, flags);
    }

    private void PlayDuplex(byte[] chunk, Turn.Flags flags)
    {
        var turn = new Turn(checked(++duplexTurn), transfer!.Acknowledgment, flags, rxProfile, chunk);
        duplexRespond = false;
        duplexLastSent = Now;
        duplexReleaseSent |= flags.HasFlag(Turn.Flags.Release);
        duplexPlayback = PlayTurnAsync(Wire.Kind.Duplex, Wire.Kind.DuplexPart, turn, DataFormat(txProfile, txModes));
        Publish();
    }

    private void ReceiveDuplex(Turn turn, byte profile)
    {
        if (turn.Number <= lastDuplexTurn)
            return;
        lastDuplexTurn = turn.Number;
        lastContact = Now;
        slowTurnUntil = 0;
        rxProfile = profile;
        if (profile == ModemProfile.Rescue && txProfile != ModemProfile.Rescue)
        {
            txProfile = ModemProfile.Rescue;
            duplexRespond = true;
        }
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
                if (txProfile != ModemProfile.Rescue)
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
        catch (OperationCanceledException) when (OperationToken.IsCancellationRequested)
        {
        }
    }

    private bool PeerTimedOut(long now)
    {
        long silence = now - lastContact;
        if (now < slowTurnUntil || silence <= PeerSilence)
            return false;

        // A peer can be retrying a burst composed before it fell back to 8-FSK.
        return !supportRescue || silence > PeerSilence + 2 * TurnAirTime(ExchangeOverhead + PayloadCapacity(rxModes.Highest), default);
    }

    private void ResetTransport()
    {
        fragments.Clear();
        useBursts = fullDuplex = duplexStarted = duplexRespond = duplexRelease = duplexReleaseSent = false;
        duplexTurn = 1;
        lastDuplexTurn = 0;
        duplexLastSent = duplexRetryAt = 0;
        slowTurnUntil = 0;
        duplexRetries = 0;
    }
}
