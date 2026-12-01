using Acoubyte.Audio;
using Acoubyte.Modem;

namespace Acoubyte.Protocol;

public sealed partial class AcousticSession
{
    private LinkActivity? activity;
    private SendTransmission? transmission;

    internal long ElapsedMilliseconds => Now;

    private void ShowActivity(string description)
    {
        activity = new LinkActivity(description);
        Publish();
    }

    private void ShowResponseDeadline(long deadline)
    {
        if (activity is { Waiting.Length: > 0 } current)
        {
            activity = current with { WaitUntil = deadline };
            Publish();
        }
    }

    private async Task PlayTrackedAsync(float[] wave, PlaybackProgress progress, CancellationToken token, float[]? notice = null)
    {
        int offset = 0;
        if (notice is not null)
        {
            // Send the notice separately so the receiver can extend its deadline before the long frame starts.
            await PlayWithProgressAsync(notice, progress.Report, token).ConfigureAwait(false);
            offset = notice.Length;
            progress.Report(offset);
        }

        await PlayWithProgressAsync(wave, samples => progress.Report(offset + samples), token).ConfigureAwait(false);
        progress.Finish(Now);
    }

    private Task PlayWithProgressAsync(float[] wave, Action<int> report, CancellationToken token) =>
        audio is IProgressAudioDuplex tracked ? tracked.PlayAsync(wave, report, token) : audio.PlayAsync(wave, token);

    private LinkActivity ControlActivity(Wire.Kind kind, FrameFormat format, PlaybackProgress progress)
    {
        (string sending, string waiting) = kind switch
        {
            Wire.Kind.Call => ("正在发送呼叫帧", "等待对端应答"),
            Wire.Kind.Offer => ("正在发送应答帧", "等待对端选择"),
            Wire.Kind.Select => ("正在发送会话公钥", "等待对端公钥"),
            Wire.Kind.Key => ("正在回送会话公钥", "等待对端密钥证明"),
            Wire.Kind.Confirm => account is null ? ("正在发送密钥证明", "等待对端密钥证明")
                : ("正在发送密钥证明与账号签名", "等待对端签名与指纹核验信息"),
            Wire.Kind.Confirmed => (account is null ? "正在回送密钥证明" : "正在回送密钥证明与账号签名", "等待线路训练请求"),
            Wire.Kind.Probe => ($"正在发送 {format.Mode.Name} 线路探测帧", ""),
            Wire.Kind.Measure => ("正在请求对端测量线路", "等待对端的训练和测量报告"),
            Wire.Kind.Report => ("正在发送线路测量报告", "等待对端选定档位"),
            Wire.Kind.Configure => ("正在发送收发调制档位", "等待对端确认档位"),
            Wire.Kind.Ready => ("正在确认协商结果", "等待首个加密数据回合"),
            Wire.Kind.Cancel => ("正在发送取消连接通知", ""),
            Wire.Kind.Reject => ("正在发送拒绝连接通知", ""),
            _ => ("正在发送控制帧", ""),
        };
        return new LinkActivity(sending, waiting, progress);
    }

    private SendDetails? CurrentSendDetails(MessageSendProgress? snapshot)
    {
        if (snapshot is not { } progress || transfer is null)
            return null;
        SendDetails details = transfer.Details;
        if (progress.State is MessageSendState.Delivered or MessageSendState.Cancelled)
            return details;

        SendTransmission? current = transmission is { } active && progress.MessageId == active.MessageId
            && details.Chunk?.Number == active.ChunkNumber ? active : null;
        byte replyProfile = txProfile == ModemProfile.Rescue ? ModemProfile.Rescue : rxProfile;
        int replyBytes = peerQueued ? ExchangeOverhead + PayloadCapacity(replyProfile) : SecureOverhead + Turn.Header;
        int responseMs = TurnAirTime(replyBytes, DataFormat(replyProfile, rxModes)) + Guard + PlaybackAllowance;
        long remaining = progress.TotalBytes - progress.ConfirmedBytes + transfer.RemainingFileHeaderBytes;
        if (current is not null)
            remaining -= details.Chunk!.Value.DataBytes;

        double tailMs = 0;
        if (progress.State == MessageSendState.Sending)
        {
            int capacity = PayloadCapacity(txProfile);
            FrameFormat format = DataFormat(txProfile, txModes);
            int fullTurn = TurnAirTime(ExchangeOverhead + capacity, format) + Guard + responseMs;
            tailMs = (double)(remaining / capacity) * fullTurn;
            int last = (int)(remaining % capacity);
            if (last != 0 || (remaining == 0 && current is null))
                tailMs += TurnAirTime(ExchangeOverhead + last, format) + Guard + responseMs;
        }

        return details with { Timing = new SendTiming(current, tailMs, responseMs) };
    }
}
