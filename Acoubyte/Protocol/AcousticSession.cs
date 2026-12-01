using System.Security.Cryptography;
using System.Threading.Channels;
using Acoubyte.Audio;
using Acoubyte.Modem;
using Acoubyte.Storage;
using Phase = Acoubyte.Protocol.LinkStatus.Phase;

namespace Acoubyte.Protocol;

public sealed partial class AcousticSession : IAsyncDisposable
{
    private const int Guard = 160;
    private const int SlotPadding = 360;
    private const int DiscoverySlots = 4;
    private const int DiscoveryRounds = 2;
    private const int ResponseMargin = 1150;
    private const int PlaybackAllowance = 250;
    private const int SecureOverhead = SessionCipher.PacketOverhead;
    private const int ExchangeOverhead = SecureOverhead + Turn.Header + TextTransfer.ChunkHeader;
    private const int KeepAlive = 1400;
    private const int PeerSilence = 100_000;
    private const byte PasswordFlag = 1;
    private const byte V34Flag = 2;
    private const byte ToneFlag = 4;
    private const byte SignatureFlag = 8;

    private readonly IAudioDuplex audio;
    private readonly MessageStore store;
    private readonly TimeProvider time;
    private readonly bool supportV34;
    private readonly bool supportFixedTone;
    private readonly bool supportCancellation;
    private readonly bool supportFiles;
    private readonly bool supportBurst;
    private readonly bool supportRescue;
    private readonly SigningAccount? account;
    private readonly ConversationArchive? archive;
    private readonly long started;
    private AcousticReceiver receiver;
    private readonly Channel<Func<Task>> jobs = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions
    {
        SingleReader = true,
    });
    private readonly CancellationTokenSource stop = new();
    private readonly object interruption = new();
    private CancellationTokenSource operationStop;
    private Task? forceCancel;
    private readonly ITimer timer;
    private readonly Task worker;
    private readonly Dictionary<ulong, byte> offers = new();
    private readonly Dictionary<FrameFormat, double> probeErrors = new();
    private readonly Queue<(long Time, int Sent, int Received)> throughput = new();

    private LinkStatus status = new(Phase.Idle, "音频通道待命", 0, 0, null, 0, 0, 0, 0, 0, null, false, null);
    private Phase phase = Phase.Idle;
    private string detail = "音频通道待命";
    private string? error;
    private Step step;
    private bool listen;
    private bool caller;
    private FrameFormat discoveryFormat;
    private bool rescueHandshake;
    private string incomingPassword = string.Empty;
    private string outgoingPassword = string.Empty;
    private string? expectedPeer;
    private PeerProof? peer;
    private Guid? conversationId;
    private IDisposable? conversationLease;
    private byte localCeiling = ModemProfile.Fastest;
    private byte commonCeiling;
    private TrainedModes txModes = TrainedModes.Fsk;
    private TrainedModes rxModes = TrainedModes.Fsk;
    private byte txLinePlan;
    private byte rxLinePlan;
    private byte txProfile;
    private byte rxProfile;
    private ulong callerId;
    private ulong canceledCallerId;
    private ulong answererId;
    private byte offerFlags;
    private int round;
    private int offeredRound = -1;
    private long due;
    private long expires;
    private long lastContact;
    private long nextIncomingCall;
    private int attempts;
    private bool detectedAnswer;
    private byte[]? selection;
    private byte[]? keyPacket;
    private KeyAgreement? agreement;
    private SessionCipher? cipher;
    private TextTransfer? transfer;
    private Turn? pendingTurn;
    private Turn? lastReply;
    private int expectedReplyCapacity;
    private ulong nextTurn = 1;
    private bool closeWanted;
    private bool peerClosing;
    private bool peerDrained;
    private bool peerQueued;
    private bool closeConfirmed;
    private int stableTurns;
    private int corrections;
    private int retries;
    private double? impairment;
    private int ticking;
    private int disposed;

    public AcousticSession(IAudioDuplex audio, MessageStore store, TimeProvider? time = null)
        : this(audio, store, time, supportV34: true)
    {
    }

    internal AcousticSession(IAudioDuplex audio, MessageStore store, TimeProvider? time, bool supportV34,
        bool supportFixedTone = true, SigningAccount? account = null, ConversationArchive? archive = null,
        bool supportCancellation = true, bool supportFiles = true, bool supportBurst = true, bool supportRescue = true)
    {
        this.audio = audio;
        this.store = store;
        this.time = time ?? TimeProvider.System;
        this.supportV34 = supportV34;
        this.supportFixedTone = supportV34 && supportFixedTone;
        this.supportCancellation = supportCancellation;
        this.supportFiles = supportCancellation && supportFiles;
        this.supportBurst = supportBurst;
        this.supportRescue = supportRescue;
        this.account = account;
        this.archive = archive;
        operationStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        receiver = CreateReceiver();
        started = this.time.GetTimestamp();
        audio.Input += AppendInput;
        audio.Faulted += AudioFailed;
        worker = Task.Run(WorkAsync);
        timer = this.time.CreateTimer(_ => EnqueueTick(), null, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(40));
    }

    public event Action<LinkStatus>? StatusChanged;

    public event Action<MessageStore.TextMessage, string>? MessageChanged;

    public LinkStatus Status => Volatile.Read(ref status);

    private long Now => (long)time.GetElapsedTime(started).TotalMilliseconds;

    private CancellationToken OperationToken => operationStop.Token;

    private bool InLink => step is Step.Active or Step.Linger;

    private bool Enhanced => (offerFlags & V34Flag) != 0;

    private bool NativeTone => (offerFlags & ToneFlag) != 0;

    private FrameFormat StartupControl => rescueHandshake ? FrameFormat.Rescue : new(0, FixedTone: NativeTone);

    private bool PasswordRequired => (offerFlags & PasswordFlag) != 0;

    private byte AdvertisedCeiling => discoveryFormat.IsRescue ? (byte)0
        : Enhanced ? localCeiling : Math.Min(localCeiling, ModemProfile.LegacyCeiling);

    public Task SetListeningAsync(bool enabled, string password, byte maxProfile, bool allowFullDuplex = false) => Submit(() =>
    {
        if (step is not (Step.Idle or Step.Listening or Step.Linger))
            throw new InvalidOperationException("请等待当前音频会话结束。");
        SetOptions(password, maxProfile);
        preferDuplex = allowFullDuplex;
        listen = enabled;
        Reset();
        return Task.CompletedTask;
    });

    public Task DialAsync(string inboundPassword, string remotePassword, byte maxProfile, string? expectedFingerprint = null,
        bool allowFullDuplex = false) => Submit(async () =>
    {
        if (step is not (Step.Idle or Step.Listening or Step.Linger))
            throw new InvalidOperationException("当前已有音频会话。");
        SetOptions(inboundPassword, maxProfile);
        preferDuplex = allowFullDuplex;
        Reset();
        expectedPeer = expectedFingerprint is null ? null : PeerProof.NormalizeFingerprint(expectedFingerprint);
        caller = true;
        discoveryFormat = new FrameFormat(0, FixedTone: supportFixedTone);
        callerId = Wire.FreshId();
        outgoingPassword = remotePassword;
        Set(Step.Discovery, Phase.Discovering, "正在广播呼叫并收集空闲应答");
        await BroadcastAsync().ConfigureAwait(false);
    });

    public Task CloseAsync() => Submit(async () =>
    {
        if (step == Step.Active)
        {
            closeWanted = true;
            ClosingStatus();
            WakeCaller();
        }
        else if (step is not (Step.Idle or Step.Listening or Step.Linger))
        {
            try
            {
                await PauseAsync(Guard).ConfigureAwait(false);
                if (caller)
                    await SendPlainAsync(Wire.Kind.Cancel, 0, []).ConfigureAwait(false);
                else
                    await SendPlainAsync(Wire.Kind.Reject, answererId, [0]).ConfigureAwait(false);
            }
            finally
            {
                if (!OperationToken.IsCancellationRequested)
                    Reset("已取消连接");
            }
        }
    });

    public Task ForceCancelAsync()
    {
        lock (interruption)
        {
            if (Volatile.Read(ref disposed) != 0)
                return Task.FromException(new ObjectDisposedException(nameof(AcousticSession)));
            if (forceCancel is { IsCompleted: false })
                return forceCancel;

            var previous = operationStop;
            Task interrupted = previous.CancelAsync();
            forceCancel = Submit(async () =>
            {
                try
                {
                    await interrupted.ConfigureAwait(false);
                    await FinishDuplexPlaybackAsync().ConfigureAwait(false);
                }
                finally
                {
                    lock (interruption)
                    {
                        operationStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        previous.Dispose();
                    }

                    Volatile.Write(ref receiver, CreateReceiver());
                    if (callerId != 0)
                        canceledCallerId = callerId;
                    Reset("已强制取消连接");
                }
            }, force: true);
            return forceCancel;
        }
    }

    public Task QueueAsync(MessageStore.TextMessage message, Guid? destination = null) =>
        QueueAsync(message, destination, CancellationToken.None);

    public async Task QueueAsync(MessageStore.TextMessage message, Guid? destination, CancellationToken cancellationToken)
    {
        string? staged = null;
        try
        {
            if (message.FileName is { } fileName)
            {
                AttachmentHeader.ValidateName(fileName);
                LinkStatus snapshot = Status;
                if (snapshot.State != Phase.Online || (destination.HasValue && destination != snapshot.ConversationId))
                    throw new InvalidOperationException("请先建立音频连接。关闭期间暂停接收新消息。");
                if (!snapshot.SupportsFileTransfer)
                    throw new InvalidOperationException("对端版本仅支持文本消息，请更新后发送文件。");
                destination ??= snapshot.ConversationId;
                if (archive is not null && destination is not null)
                    staged = await archive.StageAttachmentAsync(message.Path, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await Submit(() =>
            {
                if (step != Step.Active || phase != Phase.Online || (destination.HasValue && destination != conversationId))
                    throw new InvalidOperationException("请先建立音频连接。关闭期间暂停接收新消息。");
                if (message.FileName is not null && !transfer!.SupportsFiles)
                    throw new InvalidOperationException("对端版本仅支持文本消息，请更新后发送文件。");
                if (archive is not null && conversationId is { } id)
                {
                    try
                    {
                        archive.Append(id, message, "待确认", staged);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        throw new InvalidOperationException($"无法保存待发送消息。{exception.Message}", exception);
                    }
                }

                transfer!.Enqueue(message);
                MessageChanged?.Invoke(message, "待确认");
                Publish();
                WakeCaller();
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        finally
        {
            if (staged is not null)
                File.Delete(staged);
        }
    }

    public Task CancelSendAsync(Guid messageId) => Submit(() =>
    {
        if (step != Step.Active || transfer?.Cancel(messageId) != true)
            throw new InvalidOperationException("这条消息已进入最后一段确认，或当前连接无法终止此消息。");
        Publish();
        WakeCaller();
        return Task.CompletedTask;
    });

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        audio.Input -= AppendInput;
        audio.Faulted -= AudioFailed;
        await timer.DisposeAsync().ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        jobs.Writer.TryComplete();
        await worker.ConfigureAwait(false);
        await FinishDuplexPlaybackAsync().ConfigureAwait(false);
        lock (interruption)
        {
            operationStop.Dispose();
            stop.Dispose();
        }
    }

    private void AppendInput(ReadOnlyMemory<float> data) => Volatile.Read(ref receiver).Push(data.Span);

    private AcousticReceiver CreateReceiver()
    {
        var next = new AcousticReceiver();
        next.Received += frame =>
        {
            if (frame.Packet is not null)
                jobs.Writer.TryWrite(() => next == receiver && !OperationToken.IsCancellationRequested
                    ? ProcessFrameAsync(frame) : Task.CompletedTask);
        };
        return next;
    }

    private void AudioFailed(Exception exception) => jobs.Writer.TryWrite(() =>
    {
        listen = false;
        Reset(failure: $"音频设备中断。{exception.Message}");
        return Task.CompletedTask;
    });

    private void EnqueueTick()
    {
        if (Interlocked.Exchange(ref ticking, 1) != 0)
            return;
        jobs.Writer.TryWrite(async () =>
        {
            try
            {
                if (!OperationToken.IsCancellationRequested)
                    await TickAsync().ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref ticking, 0);
            }
        });
    }

    private Task Submit(Func<Task> action, bool force = false)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!jobs.Writer.TryWrite(async () =>
        {
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                if (!force)
                    OperationToken.ThrowIfCancellationRequested();
                await action().ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (OperationCanceledException exception) when (stop.IsCancellationRequested || OperationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
                if (exception is not InvalidOperationException)
                    throw;
            }
        }))
            completion.TrySetException(new ObjectDisposedException(nameof(AcousticSession)));
        return completion.Task;
    }

    private async Task WorkAsync()
    {
        await foreach (Func<Task> job in jobs.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await job().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested || OperationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                Reset(failure: $"音频会话中断。{exception.Message}");
            }
        }

        Reset();
    }

    private async Task TickAsync()
    {
        long now = Now;
        Publish();
        switch (step)
        {
            case Step.Discovery when now >= due:
                if (++round < DiscoveryRounds || (discoveryFormat == default && round == DiscoveryRounds && offers.Count == 0))
                    await BroadcastAsync().ConfigureAwait(false);
                else if (discoveryFormat.FixedTone && offers.Count == 0)
                {
                    discoveryFormat = default;
                    round = 0;
                    Set(Step.Discovery, Phase.Discovering, "固定载波未收到应答，正在用 8-FSK 查找对端");
                    await BroadcastAsync().ConfigureAwait(false);
                }
                else if (supportRescue && discoveryFormat == default && offers.Count == 0)
                {
                    discoveryFormat = FrameFormat.Rescue;
                    rescueHandshake = true;
                    round = 0;
                    Set(Step.Discovery, Phase.Discovering, "8-FSK 未收到应答，正在用 2-FSK 兜底查找对端");
                    await BroadcastAsync().ConfigureAwait(false);
                }
                else
                    await SelectAsync().ConfigureAwait(false);
                break;
            case Step.Offered when now >= expires:
            case Step.WaitConfirm or Step.WaitMeasure or Step.WaitConfigure or Step.AwaitFirst when now >= expires:
                Reset(failure: "对端已停止协商或音频通道超时。");
                break;
            case Step.Offered when now >= due:
                due = long.MaxValue;
                await SendPlainAsync(Wire.Kind.Offer, answererId, [(byte)offeredRound, offerFlags]).ConfigureAwait(false);
                break;
            case Step.WaitKey or Step.WaitConfirmed or Step.WaitReport or Step.WaitReady when now >= due:
                if (attempts >= (supportRescue && !rescueHandshake ? 4 : 3))
                {
                    Reset(failure: "协商超时。请检查两个方向的音频路径。");
                    break;
                }

                retries++;
                await SendHandshakeAsync().ConfigureAwait(false);
                break;
            case Step.Active or Step.Linger when duplexStarted:
                await TickDuplexAsync(now).ConfigureAwait(false);
                break;
            case Step.FirstPoll or Step.Active when caller && now >= due:
                await PollAsync().ConfigureAwait(false);
                break;
            case Step.Active when !caller && PeerTimedOut(now):
                Reset(failure: "对端已失联，未完成协商关闭。");
                break;
            case Step.Linger when now >= expires:
                Reset("双方已确认关闭");
                break;
        }
    }

    private async Task ProcessFrameAsync(AcousticReceiver.Frame frame)
    {
        if ((frame.Format.FixedTone && !supportFixedTone) || (frame.Format.IsRescue && !supportRescue))
            return;
        byte[] packet = frame.Packet!;
        var kind = (Wire.Kind)(packet[0] & 0x7f);
        if (kind < Wire.Kind.Confirm && (packet[0] & Wire.Direction) == 0)
        {
            if ((frame.Profile == 0 || frame.Format.IsRescue) && packet.Length >= Wire.PairHeader)
                await ProcessPlainAsync(kind, packet, frame).ConfigureAwait(false);
            return;
        }

        if (cipher is null || !cipher.IsIncoming(packet))
            return;

        if (!cipher.TryOpen(packet, out byte[] body))
        {
            if (step == Step.WaitConfirm && kind == Wire.Kind.Confirm)
                await RejectAuthenticationAsync(ControlReply(frame.Format)).ConfigureAwait(false);
            return;
        }

        Observe(frame);
        await ProcessSecureAsync(kind, body, frame).ConfigureAwait(false);
    }

    private async Task ProcessPlainAsync(Wire.Kind kind, byte[] packet, AcousticReceiver.Frame frame)
    {
        ulong from = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(1));
        ulong to = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(9));
        byte[] body = packet[Wire.PairHeader..];
        if (kind == Wire.Kind.Call && from != 0 && from != canceledCallerId && IsDiscoveryFormat(frame.Format)
            && body.Length == 1 && body[0] <= DiscoveryRounds
            && Now >= nextIncomingCall)
        {
            if (step is Step.Listening || (step == Step.Linger && listen)
                || (step == Step.Discovery && from < callerId))
            {
                string? pin = step == Step.Discovery ? expectedPeer : null;
                Reset();
                expectedPeer = pin;
                callerId = from;
                answererId = Wire.FreshId();
                discoveryFormat = frame.Format;
                rescueHandshake = discoveryFormat.IsRescue;
                offerFlags = incomingPassword.Length > 0 ? PasswordFlag : (byte)0;
                if (account is not null)
                    offerFlags |= SignatureFlag;
                Set(Step.Offered, Phase.Discovering, "收到呼叫，等待应答时隙及对端确认");
            }

            if (step == Step.Offered && from == callerId && discoveryFormat != frame.Format
                && (frame.Format.IsRescue || (discoveryFormat.FixedTone && frame.Format == default)))
            {
                discoveryFormat = frame.Format;
                rescueHandshake = discoveryFormat.IsRescue;
                offeredRound = -1;
                offerFlags &= unchecked((byte)~ToneFlag);
                if (rescueHandshake)
                    offerFlags &= unchecked((byte)~V34Flag);
            }

            if (step == Step.Offered && from == callerId && discoveryFormat == frame.Format && body[0] > offeredRound)
            {
                offeredRound = body[0];
                if (supportV34 && !rescueHandshake && to == Wire.V34Discovery)
                    offerFlags |= V34Flag;
                if ((offerFlags & V34Flag) != 0 && discoveryFormat.FixedTone)
                    offerFlags |= ToneFlag;
                int slot = DiscoverySlot(from, answererId, offeredRound);
                due = to == answererId ? long.MaxValue : Now + 460 + slot * OfferSlotLength();
                expires = Now + (rescueHandshake ? 62_000 : 26_000);
                Observe(frame);
            }

            return;
        }

        if (from != callerId || callerId == 0 || InLink)
            return;

        if (kind == Wire.Kind.Offer && caller && to is not (0 or Wire.V34Discovery) && body.Length == 2
            && ValidOffer(body[1], frame.Format.FixedTone) && frame.Format == discoveryFormat
            && body[0] <= round && step is Step.Discovery or Step.WaitKey or Step.WaitConfirmed or Step.WaitReport or Step.WaitReady or Step.FirstPoll)
        {
            offers.TryAdd(to, body[1]);
            Observe(frame);
            if (offers.Count > 1)
            {
                const string Multiple = "检测到多个通信目标，无法确认连接。";
                error = Multiple;
                Publish();
                await PauseAsync(Guard).ConfigureAwait(false);
                await SendPlainAsync(Wire.Kind.Cancel, 0, []).ConfigureAwait(false);
                Reset(failure: Multiple);
            }

            return;
        }

        if (kind == Wire.Kind.Cancel && !caller && to == 0 && body.Length == 0)
        {
            Reset("发起方取消了连接");
            return;
        }

        if (to != answererId || answererId == 0)
            return;

        if (kind == Wire.Kind.Reject && caller && body.Length == 1)
        {
            Reset(failure: body[0] switch
            {
                1 => "连接口令不匹配或对端未通过密钥验证。",
                2 => "对端拒绝了账号签名。",
                _ => "对端结束了协商。",
            });
            return;
        }

        if (body.Length != 2 + KeyAgreement.PublicSize || body[0] > ModemProfile.Fastest || body[1] != offerFlags)
            return;

        if (kind == Wire.Kind.Select && !caller && step is Step.Offered or Step.WaitConfirm)
        {
            bool first = step == Step.Offered;
            if (first)
            {
                selection = packet;
                commonCeiling = Math.Min(AdvertisedCeiling, body[0]);
                using var keys = new KeyAgreement(false, callerId, answererId, incomingPassword);
                keyPacket = Wire.Plain(Wire.Kind.Key, callerId, answererId, [AdvertisedCeiling, offerFlags, ..keys.Public]);
                cipher = keys.Complete(body.AsSpan(2), selection, keyPacket);
                Set(Step.WaitConfirm, Phase.Authenticating, "交换密钥，等待发起方确认");
            }
            else if (!packet.AsSpan().SequenceEqual(selection))
            {
                return;
            }

            Observe(frame);
            await PauseAsync(Guard).ConfigureAwait(false);
            FrameFormat format = frame.Format.IsRescue ? FrameFormat.Rescue
                : new(0, Enhanced && first ? FrameFormat.Signal.AnswerTone : FrameFormat.Signal.Legacy,
                    FixedTone: NativeTone && frame.Format.FixedTone);
            await SendAsync(keyPacket!, format).ConfigureAwait(false);
            expires = Now + HandshakeWait(32_000, format);
        }
        else if (kind == Wire.Kind.Key && caller && step == Step.WaitKey)
        {
            rescueHandshake |= frame.Format.IsRescue;
            commonCeiling = Math.Min(AdvertisedCeiling, body[0]);
            detectedAnswer = Enhanced && frame.DetectedAnswer;
            cipher = agreement!.Complete(body.AsSpan(2), selection!, packet);
            agreement.Dispose();
            agreement = null;
            attempts = 0;
            Set(Step.WaitConfirmed, Phase.Authenticating, detectedAnswer
                ? "已识别 V.8 应答音，等待密钥验证与线路探测" : "验证双方持有相同的会话密钥");
            Observe(frame);
            await PauseAsync(Guard).ConfigureAwait(false);
            await SendHandshakeAsync().ConfigureAwait(false);
        }
    }

    private async Task ProcessSecureAsync(Wire.Kind kind, byte[] body, AcousticReceiver.Frame frame)
    {
        switch (kind)
        {
            case Wire.Kind.Confirm when !caller && step is Step.WaitConfirm or Step.WaitMeasure:
                if (!VerifyConfirmation(body, out string? failure))
                {
                    await RejectAuthenticationAsync(ControlReply(frame.Format), failure).ConfigureAwait(false);
                    break;
                }

                bool lineReceived = Enhanced && frame.Format.SignalKind == FrameFormat.Signal.CallerLine;
                if (lineReceived && frame.MeasuredLine)
                    rxLinePlan = frame.LinePlan;
                Set(Step.WaitMeasure, Phase.Probing, lineReceived && frame.MeasuredLine
                    ? "已测量来向 L1/L2，发送反向线路探测" : "密钥已确认，等待对端训练");
                await PauseAsync(Guard).ConfigureAwait(false);
                byte[] confirmation = Confirmation();
                if (Enhanced)
                    confirmation = [.. confirmation, rxLinePlan];
                FrameFormat answerFormat = lineReceived ? LineFormat(true, frame.Format.Differential, frame.Format.FixedTone)
                    : ControlReply(frame.Format);
                await SendSecureAsync(Wire.Kind.Confirmed, confirmation, answerFormat).ConfigureAwait(false);
                expires = Now + HandshakeWait(42_000, answerFormat);
                break;
            case Wire.Kind.Confirmed when caller && step == Step.WaitConfirmed:
                var proof = body.AsMemory();
                if (Enhanced && body.Length == ConfirmationLength + 1 && V34Signals.ValidPlan(body[^1]))
                {
                    proof = proof[..^1];
                    txLinePlan = body[^1];
                    rxLinePlan = frame.MeasuredLine && frame.Format.SignalKind == FrameFormat.Signal.AnswerLine
                        ? frame.LinePlan : V34Signals.DefaultPlan;
                }
                else if (Enhanced)
                {
                    break;
                }

                if (!VerifyConfirmation(proof.Span, out string? confirmationFailure))
                {
                    if (confirmationFailure is not null)
                    {
                        await PauseAsync(Guard).ConfigureAwait(false);
                        await SendPlainAsync(Wire.Kind.Cancel, 0, []).ConfigureAwait(false);
                    }

                    Reset(failure: confirmationFailure ?? "未能确认对端的会话密钥。");
                    break;
                }

                rescueHandshake |= frame.Format.IsRescue;
                attempts = 0;
                Set(Step.WaitReport, Phase.Probing, Enhanced
                    ? "正在交换 PP/TRN 训练样本并测量可用档位" : "正在双向探测载波与可用速率");
                await PauseAsync(Guard).ConfigureAwait(false);
                await SendHandshakeAsync().ConfigureAwait(false);
                break;
            case Wire.Kind.Probe when step is Step.WaitMeasure or Step.WaitReport or Step.WaitConfigure:
                if (ProbeFormats(caller, rxLinePlan).Contains(frame.Format)
                    && frame.Impairment <= ModemProfile.All[frame.Profile].TrainingLimit
                    && body.AsSpan().SequenceEqual(Wire.ProbeData(frame.Profile)))
                    probeErrors[frame.Format] = Math.Min(frame.Impairment, probeErrors.GetValueOrDefault(frame.Format, double.PositiveInfinity));
                break;
            case Wire.Kind.Measure when !caller && step is Step.WaitMeasure or Step.WaitConfigure:
                if (Enhanced ? body.Length != 2 || !V34Signals.ValidPlan(body[0]) || body[1] > 1 : body.Length != 0)
                    break;
                bool reportOnly = Enhanced && body[1] == 1 && step == Step.WaitConfigure && body[0] == txLinePlan;
                txLinePlan = Enhanced ? body[0] : V34Signals.DefaultPlan;
                Set(Step.WaitConfigure, Phase.Probing, reportOnly ? "正在重发线路测量报告" : "正在发送反向探测和接收质量报告");
                await PauseAsync(Guard).ConfigureAwait(false);
                if (!reportOnly && !frame.Format.IsRescue)
                    await SendProbesAsync().ConfigureAwait(false);
                await SendSecureAsync(Wire.Kind.Report, MeasuredModes().Encode(Enhanced),
                    ControlReply(frame.Format)).ConfigureAwait(false);
                expires = Now + HandshakeWait(45_000, frame.Format);
                break;
            case Wire.Kind.Report when caller && step == Step.WaitReport:
                if (TrainedModes.Read(body, Enhanced, commonCeiling, txLinePlan) is not { } report)
                    break;
                rescueHandshake |= frame.Format.IsRescue;
                SetModes(report, MeasuredModes());
                attempts = 0;
                Set(Step.WaitReady, Phase.Negotiating, "已选择双向调制档位，等待对端就绪");
                await PauseAsync(Guard).ConfigureAwait(false);
                await SendHandshakeAsync().ConfigureAwait(false);
                break;
            case Wire.Kind.Configure when !caller && step is Step.WaitConfigure or Step.AwaitFirst:
                int size = Enhanced ? 2 : 1;
                if (body.Length == 2 * size
                    && TrainedModes.Read(body.AsSpan(0, size), Enhanced, commonCeiling, rxLinePlan) is { } incoming
                    && TrainedModes.Read(body.AsSpan(size, size), Enhanced, commonCeiling, txLinePlan) is { } outgoing
                    && HasTraining(incoming))
                {
                    SetModes(outgoing, incoming);
                    Set(Step.AwaitFirst, Phase.Negotiating, "速率协商完成，等待首个加密数据回合");
                    await PauseAsync(Guard).ConfigureAwait(false);
                    FrameFormat readyFormat = frame.Format.IsRescue || frame.Profile == 0
                        ? ControlReply(frame.Format) : ControlFormat(txModes);
                    await SendSecureAsync(Wire.Kind.Ready, body, readyFormat).ConfigureAwait(false);
                    expires = Now + HandshakeWait(52_000, readyFormat);
                }

                break;
            case Wire.Kind.Ready when caller && step == Step.WaitReady:
                if (body.AsSpan().SequenceEqual(Configuration()))
                {
                    rescueHandshake |= frame.Format.IsRescue;
                    if (rescueHandshake)
                        txProfile = rxProfile = ModemProfile.Rescue;
                    BeginTransfer();
                    attempts = 0;
                    due = Now + Guard;
                    Set(Step.FirstPoll, Phase.Negotiating, "双方已就绪，确认首个数据回合");
                }

                break;
            case Wire.Kind.Poll or Wire.Kind.PollPart when !caller && !duplexStarted && step is Step.AwaitFirst or Step.Active or Step.Linger:
                if (ReadTurn(body, kind == Wire.Kind.PollPart, frame) is { } poll && AcceptsDataProfile(poll.ReplyProfile, txModes)
                    && (poll.ReplyProfile == ModemProfile.Rescue) == frame.Format.IsRescue
                    && (!fullDuplex || poll.Number == 1))
                    await AnswerPollAsync(poll, frame.Profile).ConfigureAwait(false);
                break;
            case Wire.Kind.Reply or Wire.Kind.ReplyPart when caller && !duplexStarted && step is Step.FirstPoll or Step.Active:
                if (ReadTurn(body, kind == Wire.Kind.ReplyPart, frame) is { } reply && reply.Number == pendingTurn?.Number)
                    AnswerReceived(reply, frame.Profile);
                break;
            case Wire.Kind.Duplex or Wire.Kind.DuplexPart when fullDuplex && step is Step.Active or Step.Linger:
                if (ReadTurn(body, kind == Wire.Kind.DuplexPart, frame) is { } duplexTurn)
                    ReceiveDuplex(duplexTurn, frame.Profile);
                break;
            case Wire.Kind.RescueNotice when frame.Format.IsRescue && body.Length == 0 && step is Step.Active or Step.Linger:
                lastContact = Now;
                slowTurnUntil = lastContact + MaxRescueTurnTime;
                if (duplexStarted)
                    txProfile = ModemProfile.Rescue;
                break;
        }
    }

    private async Task BroadcastAsync()
    {
        // Once an answer is heard, it sits out the next sweep so a second answer can be heard alone.
        ulong silent = offers.Count == 1 ? offers.Keys.Single() : supportV34 && !discoveryFormat.IsRescue ? Wire.V34Discovery : 0;
        await SendPlainAsync(Wire.Kind.Call, silent, [(byte)round]).ConfigureAwait(false);
        due = Now + 460 + DiscoverySlots * OfferSlotLength() + 550;
        ShowResponseDeadline(due);
    }

    private async Task SelectAsync()
    {
        if (offers.Count == 0)
        {
            Reset(failure: "未收到可解码的应答。请确认对端正在监听，并检查两个方向的音频。");
            return;
        }

        (answererId, offerFlags) = offers.Single();
        if ((offerFlags & SignatureFlag) == 0 && (account is not null || expectedPeer is not null))
        {
            await SendPlainAsync(Wire.Kind.Cancel, 0, []).ConfigureAwait(false);
            Reset(failure: "对端版本不支持账号签名，请更新后重新连接。");
            return;
        }
        if (PasswordRequired && outgoingPassword.Length == 0)
        {
            await SendPlainAsync(Wire.Kind.Cancel, 0, []).ConfigureAwait(false);
            Reset(failure: "对端要求连接口令。填写对端口令后重新建立连接。");
            return;
        }

        agreement = new KeyAgreement(true, callerId, answererId, PasswordRequired ? outgoingPassword : string.Empty);
        outgoingPassword = string.Empty;
        selection = Wire.Plain(Wire.Kind.Select, callerId, answererId, [AdvertisedCeiling, offerFlags, ..agreement.Public]);
        attempts = 0;
        Set(Step.WaitKey, Phase.Authenticating, "已锁定一个应答方，正在交换密钥");
        await SendHandshakeAsync().ConfigureAwait(false);
    }

    private int ConfirmationLength => cipher!.Proof.Length + (account is null ? 0 : PeerProof.Size);

    private byte[] Confirmation() => account is null ? cipher!.Proof.ToArray()
        : [.. cipher!.Proof, .. account.Sign(cipher.Transcript.Span, caller)];

    private bool VerifyConfirmation(ReadOnlySpan<byte> body, out string? failure)
    {
        failure = null;
        int proofSize = cipher!.Proof.Length;
        if (body.Length < proofSize || !cipher.Verify(body[..proofSize]))
            return false;
        if (account is null)
            return body.Length == proofSize;
        ShowActivity("正在核验对端账号签名与指纹");
        if (PeerProof.Verify(body[proofSize..], cipher.Transcript.Span, !caller) is not { } signed
            || (peer is not null && signed != peer))
        {
            failure = "对端账号签名无效。";
            return false;
        }

        if (expectedPeer is not null && signed.Fingerprint != expectedPeer)
        {
            failure = "对端账号指纹与预期不符，已拒绝连接。";
            return false;
        }

        peer = signed;
        return true;
    }

    private async Task RejectAuthenticationAsync(FrameFormat format, string? failure = null)
    {
        nextIncomingCall = Now + 2000;
        await PauseAsync(Guard).ConfigureAwait(false);
        await SendAsync(Wire.Plain(Wire.Kind.Reject, callerId, answererId, [failure is null ? (byte)1 : (byte)2]),
            format).ConfigureAwait(false);
        Reset(failure: failure ?? "来电口令未通过验证。");
    }

    private async Task SendHandshakeAsync()
    {
        attempts++;
        switch (step)
        {
            case Step.WaitKey:
                FrameFormat keyRequest = RetryControl();
                await SendAsync(selection!, keyRequest).ConfigureAwait(false);
                FrameFormat keyFormat = Enhanced && attempts == 1 && !keyRequest.IsRescue
                    ? keyRequest with { SignalKind = FrameFormat.Signal.AnswerTone } : keyRequest;
                due = Now + AirTime(Wire.PairHeader + KeyAgreement.PublicSize + 2, keyFormat) + ResponseMargin;
                break;
            case Step.WaitConfirmed:
                bool withLine = Enhanced && !rescueHandshake && attempts < 3;
                bool differential = detectedAnswer && commonCeiling > 0 && attempts == 1;
                FrameFormat requestFormat = withLine ? LineFormat(false, differential, NativeTone) : RetryControl();
                FrameFormat replyFormat = withLine ? LineFormat(true, differential, NativeTone) : requestFormat;
                await SendSecureAsync(Wire.Kind.Confirm, Confirmation(), requestFormat).ConfigureAwait(false);
                due = Now + AirTime(SecureOverhead + Math.Max(KeyAgreement.ProofSize, ConfirmationLength) + (Enhanced ? 1 : 0),
                    replyFormat) + ResponseMargin;
                break;
            case Step.WaitReport:
                FrameFormat reportFormat = RetryControl();
                bool replayReport = Enhanced && attempts == 2;
                if (!replayReport && !reportFormat.IsRescue)
                    await SendProbesAsync().ConfigureAwait(false);
                await SendSecureAsync(Wire.Kind.Measure, Enhanced ? [rxLinePlan, replayReport ? (byte)1 : (byte)0] : [],
                    reportFormat).ConfigureAwait(false);
                int probeTime = reportFormat.IsRescue ? 0 : ProbeFormats(true, rxLinePlan).Sum(format =>
                    AirTime(SecureOverhead + Wire.ProbeData(format.Profile).Length, format) + (Enhanced ? PlaybackAllowance : 0));
                due = Now + probeTime + AirTime(SecureOverhead + (Enhanced ? 2 : 1), reportFormat) + ResponseMargin
                    + (Enhanced ? PlaybackAllowance : 0);
                break;
            case Step.WaitReady:
                byte[] configured = Configuration();
                FrameFormat configureFormat = attempts == 1 ? ControlFormat(txModes) : RetryControl();
                await SendSecureAsync(Wire.Kind.Configure, configured, configureFormat).ConfigureAwait(false);
                FrameFormat readyFormat = configureFormat.IsRescue || configureFormat.Profile == 0
                    ? configureFormat : ControlFormat(rxModes);
                due = Now + AirTime(SecureOverhead + configured.Length, readyFormat) + ResponseMargin
                    + (Enhanced ? PlaybackAllowance : 0);
                break;
        }

        ShowResponseDeadline(due);
    }

    private async Task SendProbesAsync()
    {
        foreach (FrameFormat format in ProbeFormats(!caller, txLinePlan))
            await SendSecureAsync(Wire.Kind.Probe, Wire.ProbeData(format.Profile), format).ConfigureAwait(false);
    }

    private IEnumerable<FrameFormat> ProbeFormats(bool answerer, byte linePlan)
    {
        byte maximum = Enhanced ? V34Signals.Ceiling(commonCeiling, linePlan) : commonCeiling;
        for (byte profile = 1; profile <= maximum; profile++)
        {
            yield return ProbeFormat(profile, answerer, alternate: false);
            if (Enhanced && V34Signals.Alternate(ModemProfile.All[profile], linePlan))
                yield return ProbeFormat(profile, answerer, alternate: true);
        }
    }

    private FrameFormat ProbeFormat(byte profile, bool answerer, bool alternate)
    {
        if (!Enhanced)
            return new FrameFormat(profile);

        // Each distinct V.34 symbol rate and carrier gets one full training sequence. Subsequent probes validate the data burst.
        FrameFormat.Signal signal = profile is 2 or 5
            ? answerer ? FrameFormat.Signal.AnswerTraining : FrameFormat.Signal.CallerTraining
            : FrameFormat.Signal.Data;
        return new FrameFormat(profile, signal, alternate, FixedTone: NativeTone);
    }

    private TrainedModes MeasuredModes()
    {
        if (!Enhanced)
            return TrainedModes.Legacy(probeErrors.Keys.Select(frame => frame.Profile).DefaultIfEmpty((byte)0).Max());

        byte mask = 1;
        byte alternates = 0;
        for (byte profile = 1; profile <= commonCeiling; profile++)
        {
            bool primary = probeErrors.TryGetValue(ProbeFormat(profile, caller, alternate: false), out double standardError);
            bool alternate = probeErrors.TryGetValue(ProbeFormat(profile, caller, alternate: true), out double alternateError);
            if (primary || alternate)
                mask |= (byte)(1 << profile);
            if (alternate && (!primary || alternateError <= standardError))
                alternates |= (byte)(1 << profile);
        }

        return new TrainedModes(mask, alternates);
    }

    private bool HasTraining(TrainedModes modes)
    {
        if (!Enhanced)
            return modes.Highest <= MeasuredModes().Highest;
        for (byte profile = 1; profile <= modes.Highest; profile++)
        {
            if (modes.Has(profile) && !probeErrors.ContainsKey(ProbeFormat(profile, caller, modes.Alternate(profile))))
                return false;
        }

        return true;
    }

    private void SetModes(TrainedModes outgoing, TrainedModes incoming)
    {
        txModes = outgoing;
        rxModes = incoming;
        txProfile = outgoing.Highest;
        rxProfile = incoming.Highest;
    }

    private bool IsDataFrame(AcousticReceiver.Frame frame) => AcceptsDataProfile(frame.Profile, rxModes)
        && frame.Format == DataFormat(frame.Profile, rxModes);

    private bool AcceptsDataProfile(byte profile, TrainedModes modes) => profile == ModemProfile.Rescue ? supportRescue : modes.Has(profile);

    private byte[] Configuration() => [.. txModes.Encode(Enhanced), .. rxModes.Encode(Enhanced)];

    private void BeginTransfer()
    {
        transfer = new TextTransfer(store);
        transfer.Delivered += message => CompleteOutgoing(message, "已送达");
        transfer.Cancelled += message => CompleteOutgoing(message, "已终止");
        transfer.Arrived += message =>
        {
            if (conversationId is { } id)
                archive?.Append(id, message, "已接收");
            MessageChanged?.Invoke(message, "已接收");
        };
        transfer.Failed += message => CompleteOutgoing(message, "发送未完成");
    }

    private void CompleteOutgoing(MessageStore.TextMessage message, string delivery)
    {
        if (archive is not null && conversationId is { } id)
        {
            try
            {
                archive.Update(id, message.Id, delivery);
                File.Delete(message.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                error = $"保存消息状态时出错。{exception.Message}";
            }
        }

        MessageChanged?.Invoke(message, delivery);
    }

    private void GoOnline()
    {
        if (account is not null && peer is null)
            throw new InvalidDataException("建立会话前必须验证对端签名。");
        if (peer is { } authenticated)
        {
            Guid id = Guid.NewGuid();
            conversationLease = archive?.StartLive(id, authenticated);
            conversationId = id;
        }

        Set(Step.Active, Phase.Online, "双向音频通道已建立");
    }

    private async Task PollAsync()
    {
        if (pendingTurn is not null)
        {
            if (++attempts > 6)
            {
                Reset(failure: phase == Phase.Closing ? "对端未能确认关闭，音频通道已中断。" : "连续重传未获应答，音频通道已中断。");
                return;
            }

            retries++;
            stableTurns = 0;
            txProfile = FallBack(txProfile, txModes, attempts);
            rxProfile = FallBack(rxProfile, rxModes, attempts);
            if (txProfile == ModemProfile.Rescue || rxProfile == ModemProfile.Rescue)
                txProfile = rxProfile = ModemProfile.Rescue;
            pendingTurn = pendingTurn with { ReplyProfile = rxProfile };
        }
        else
        {
            byte[] chunk = transfer!.Next(PayloadCapacity(txProfile));
            Turn.Flags state = LocalFlags();
            if (step == Step.FirstPoll && supportCancellation)
                state |= supportFiles ? Turn.FileCapability : Turn.CancellationCapability;
            if (phase == Phase.Closing && ClosingReady())
                state |= closeConfirmed ? Turn.Flags.Release : Turn.Flags.Finish;
            ulong ack = step == Step.FirstPoll ? Turn.FirstAcknowledgment(supportBurst, preferDuplex) : transfer.Acknowledgment;
            pendingTurn = new Turn(nextTurn, ack, state, rxProfile, chunk);
            expectedReplyCapacity = PayloadCapacity(rxProfile);
            attempts = 0;
        }

        Publish();
        await SendTurnAsync(Wire.Kind.Poll, Wire.Kind.PollPart, pendingTurn).ConfigureAwait(false);
        due = Now + TurnAirTime(ExchangeOverhead + expectedReplyCapacity, DataFormat(rxProfile, rxModes)) + ResponseMargin
            + (Enhanced ? PlaybackAllowance : 0);
        ShowResponseDeadline(due);
    }

    private async Task AnswerPollAsync(Turn poll, byte profile)
    {
        if (step == Step.Linger && poll.Number != lastReply?.Number)
            return;

        ulong previous = lastReply?.Number ?? 0;
        if (poll.Number == 0 || poll.Number < previous || poll.Number - previous > 1)
            return;
        if (step == Step.AwaitFirst)
        {
            BeginTransfer();
            transfer!.SupportsCancellation = supportCancellation && poll.AdvertisesCancellation;
            transfer.SupportsFiles = supportFiles && poll.AdvertisesFiles;
            ConfigureTransport(poll);
            GoOnline();
        }

        lastContact = Now;
        slowTurnUntil = 0;
        txProfile = poll.ReplyProfile;
        rxProfile = profile;
        if (poll.Number != previous)
        {
            Apply(poll);
            bool release = poll.State.HasFlag(Turn.Flags.Release) && closeConfirmed && ClosingReady();
            if (!poll.AdvertisesFiles && poll.State.HasFlag(Turn.Flags.Finish) && ClosingReady())
                closeConfirmed = true;

            byte[] chunk = transfer!.Next(PayloadCapacity(txProfile));
            Turn.Flags state = LocalFlags();
            if (poll.Number == 1 && transfer!.SupportsCancellation)
                state |= transfer.SupportsFiles ? Turn.FileCapability : Turn.CancellationCapability;
            if (release)
                state |= Turn.Flags.Release;
            else if (closeConfirmed && ClosingReady())
                state |= Turn.Flags.Finish;
            ulong ack = poll.Number == 1 ? Turn.FirstAcknowledgment(useBursts, fullDuplex) : transfer.Acknowledgment;
            lastReply = new Turn(poll.Number, ack, state, rxProfile, chunk);
            Publish();
        }

        await PauseAsync(Guard).ConfigureAwait(false);
        var reply = lastReply!;
        await SendTurnAsync(Wire.Kind.Reply, Wire.Kind.ReplyPart, reply).ConfigureAwait(false);
        if (reply.State.HasFlag(Turn.Flags.Release))
        {
            expires = Now + (txProfile == ModemProfile.Rescue ? RescueLinger : Linger);
            if (step != Step.Linger)
            {
                transfer?.Dispose();
                transfer = null;
                ReleaseConversation();
                Set(Step.Linger, listen ? Phase.Listening : Phase.Idle, "双方已确认关闭");
            }
        }

        Publish();
    }

    private void AnswerReceived(Turn reply, byte profile)
    {
        Turn request = pendingTurn!;
        pendingTurn = null;
        lastContact = Now;
        slowTurnUntil = 0;
        // A reply at the original higher rate confirms the earlier poll was received before the retry.
        if (Enhanced && profile != ModemProfile.Rescue && txProfile != ModemProfile.Rescue
            && profile > request.ReplyProfile && reply.ReplyProfile > txProfile && txModes.Has(reply.ReplyProfile))
            txProfile = reply.ReplyProfile;
        rxProfile = txProfile == ModemProfile.Rescue ? ModemProfile.Rescue : profile;
        if (step == Step.FirstPoll)
        {
            transfer!.SupportsCancellation = supportCancellation && reply.AdvertisesCancellation;
            transfer.SupportsFiles = supportFiles && reply.AdvertisesFiles;
            ConfigureTransport(reply);
            GoOnline();
        }

        Apply(reply);
        if (request.State.HasFlag(Turn.Flags.Release) && reply.State.HasFlag(Turn.Flags.Release) && ClosingReady())
        {
            Reset("双方已确认关闭");
            return;
        }

        if (!request.AdvertisesFiles && request.State.HasFlag(Turn.Flags.Finish)
            && reply.State.HasFlag(Turn.Flags.Finish) && ClosingReady())
            closeConfirmed = true;

        if (attempts == 0 && (request.Chunk.Length > 0 || reply.Chunk.Length > 0) && ++stableTurns >= 5)
        {
            if (txProfile != ModemProfile.Rescue)
                txProfile = txModes.Next(txProfile);
            if (rxProfile != ModemProfile.Rescue && impairment <= ModemProfile.All[rxProfile].TrainingLimit)
                rxProfile = rxModes.Next(rxProfile);
            stableTurns = 0;
        }

        nextTurn = checked(nextTurn + 1);
        due = Now + (transfer!.Queued != 0 || peerQueued || phase == Phase.Closing ? Guard : KeepAlive);
        Publish();
    }

    private void Apply(Turn turn)
    {
        bool awaiting = transfer!.AwaitingAcknowledgment;
        int sent = turn.AdvertisesBurst ? 0 : transfer!.Confirm(turn.Acknowledgment);
        if (awaiting && !transfer.AwaitingAcknowledgment)
        {
            if (transmission is { } previous && ReferenceEquals(activity?.Playback, previous.Playback))
                activity = new LinkActivity("已收到对端确认");
            transmission = null;
        }
        int received = transfer!.Accept(turn.Chunk);
        if (sent != 0 || received != 0)
            throughput.Enqueue((Now, sent, received));
        peerClosing |= turn.State.HasFlag(Turn.Flags.Closing);
        peerDrained = turn.State.HasFlag(Turn.Flags.Drained);
        peerQueued = turn.State.HasFlag(Turn.Flags.Queued) && !turn.AdvertisesCancellation;
        if (closeWanted || peerClosing)
            ClosingStatus();
    }

    private bool ClosingReady() => peerClosing && peerDrained && transfer is { Queued: 0, IncomingIncomplete: false };

    private Turn.Flags LocalFlags()
    {
        Turn.Flags flags = closeWanted || peerClosing ? Turn.Flags.Closing : Turn.Flags.None;
        return flags | (transfer!.Queued > 0 ? Turn.Flags.Queued : Turn.Flags.Drained);
    }

    private void ClosingStatus() => Set(Step.Active, Phase.Closing,
        ClosingReady() ? "等待双方确认释放通道" : "正在排空消息并交换关闭意向");

    private void WakeCaller()
    {
        if (duplexStarted)
            duplexRespond |= phase == Phase.Closing;
        else if (caller && pendingTurn is null)
            due = Math.Min(due, Now + Guard);
    }

    private void Observe(AcousticReceiver.Frame frame)
    {
        impairment = impairment.HasValue ? impairment * 0.68 + frame.Impairment * 0.32 : frame.Impairment;
        corrections += frame.CorrectedBits;
    }

    private FrameFormat DataFormat(byte profile, TrainedModes modes) => profile == ModemProfile.Rescue ? FrameFormat.Rescue : Enhanced && profile > 0
        ? new FrameFormat(profile, FrameFormat.Signal.Data, modes.Alternate(profile), FixedTone: NativeTone) : new FrameFormat(profile);

    private FrameFormat ControlFormat(TrainedModes modes)
    {
        byte robustQam = modes.Next(0);
        return !rescueHandshake && Enhanced && robustQam is 1 or 2 ? DataFormat(robustQam, modes) : StartupControl;
    }

    private FrameFormat RetryControl() => rescueHandshake || attempts >= 4 ? FrameFormat.Rescue : attempts < 3 ? StartupControl : default;

    // A signed 2-FSK confirmation and its reply can occupy the line for nearly a minute per attempt.
    private int HandshakeWait(int legacyWait, FrameFormat format) => !supportRescue ? legacyWait
        : format.IsRescue ? 170_000 : 100_000;

    private static FrameFormat ControlReply(FrameFormat request) => request.IsRescue ? FrameFormat.Rescue : new(0, FixedTone: request.FixedTone);

    private static bool IsDiscoveryFormat(FrameFormat format) => format.IsRescue || format == ControlReply(format);

    private bool ValidOffer(byte flags, bool fixedTone)
    {
        byte supported = (byte)(PasswordFlag | (supportV34 ? V34Flag : 0) | (supportFixedTone ? ToneFlag : 0));
        if (account is not null)
            supported |= SignatureFlag;
        return (flags & ~supported) == 0 && ((flags & ToneFlag) != 0) == fixedTone
            && (!fixedTone || (flags & V34Flag) != 0);
    }

    private static FrameFormat LineFormat(bool answerer, bool differential, bool fixedTone) => new(0,
        answerer ? FrameFormat.Signal.AnswerLine : FrameFormat.Signal.CallerLine, Differential: differential, FixedTone: fixedTone);

    private Task SendPlainAsync(Wire.Kind kind, ulong target, byte[] bytes) => SendAsync(Wire.Plain(kind, callerId, target, bytes),
        kind is Wire.Kind.Call or Wire.Kind.Offer || !rescueHandshake ? discoveryFormat : FrameFormat.Rescue);

    private Task SendSecureAsync(Wire.Kind kind, byte[] bytes, FrameFormat format) => SendAsync(cipher!.Seal(kind, bytes), format);

    private async Task SendAsync(byte[] packet, FrameFormat format)
    {
        OperationToken.ThrowIfCancellationRequested();
        await FinishDuplexPlaybackAsync().ConfigureAwait(false);
        OperationToken.ThrowIfCancellationRequested();
        var wave = AcousticModem.Encode(packet, format);
        var progress = new PlaybackProgress(wave.Length);
        activity = ControlActivity((Wire.Kind)(packet[0] & 0x7f), format, progress);
        Publish();
        await PlayTrackedAsync(wave, progress, OperationToken).ConfigureAwait(false);
    }

    private Task PauseAsync(int milliseconds) => Task.Delay(TimeSpan.FromMilliseconds(milliseconds), time, OperationToken);

    private static int AirTime(int packetBytes, FrameFormat format) => (int)Math.Ceiling(1000.0 *
        AcousticModem.WaveLength(packetBytes, format) / ModemProfile.SampleRate);

    private int OfferSlotLength() => AirTime(Wire.PairHeader + 2, discoveryFormat) + SlotPadding;

    private static int DiscoverySlot(ulong callerId, ulong answererId, int cycle)
    {
        ulong n = callerId ^ answererId ^ ((ulong)(cycle + 1) * 0x9e3779b97f4a7c15UL);
        n ^= n >> 30;
        n *= 0xbf58476d1ce4e5b9UL;
        n ^= n >> 27;
        n *= 0x94d049bb133111ebUL;
        return (int)((n ^ (n >> 31)) % DiscoverySlots);
    }

    private byte FallBack(byte profile, TrainedModes modes, int attempt) => profile switch
    {
        ModemProfile.Rescue => ModemProfile.Rescue,
        0 when supportRescue && attempt >= 2 => ModemProfile.Rescue,
        _ => modes.AtMost(profile switch { 6 or 5 => 4, 4 or 3 => 2, 2 => 1, _ => 0 }),
    };

    private void SetOptions(string password, byte maxProfile)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(maxProfile, (byte)ModemProfile.All.Count);
        incomingPassword = password;
        // The 2-FSK wire ID follows the fast modes, but it is a fallback below the whole training ladder.
        localCeiling = Math.Min(maxProfile, ModemProfile.Fastest);
    }

    private void Reset(string? info = null, string? failure = null)
    {
        ResetTransport();
        activity = null;
        transmission = null;
        agreement?.Dispose();
        cipher?.Dispose();
        transfer?.Dispose();
        ReleaseConversation();
        agreement = null;
        cipher = null;
        transfer = null;
        offers.Clear();
        probeErrors.Clear();
        throughput.Clear();
        caller = false;
        discoveryFormat = default;
        rescueHandshake = false;
        callerId = answererId = 0;
        outgoingPassword = string.Empty;
        expectedPeer = null;
        peer = null;
        conversationId = null;
        offerFlags = commonCeiling = txLinePlan = rxLinePlan = 0;
        detectedAnswer = false;
        SetModes(TrainedModes.Fsk, TrainedModes.Fsk);
        offeredRound = -1;
        round = attempts = stableTurns = corrections = retries = 0;
        impairment = null;
        selection = keyPacket = null;
        pendingTurn = lastReply = null;
        nextTurn = 1;
        closeWanted = peerClosing = peerDrained = peerQueued = closeConfirmed = false;
        error = failure;
        Set(listen ? Step.Listening : Step.Idle, listen ? Phase.Listening : Phase.Idle,
            info ?? (listen ? "已开启监听，等待空闲呼叫" : "音频通道待命"));
    }

    private void ReleaseConversation()
    {
        conversationLease?.Dispose();
        conversationLease = null;
    }

    private void Set(Step newStep, Phase newPhase, string message)
    {
        if (step != newStep)
            activity = null;
        step = newStep;
        phase = newPhase;
        detail = message;
        Publish();
    }

    private void Publish()
    {
        long now = Now;
        while (throughput.TryPeek(out var entry) && now - entry.Time > 10_000)
            throughput.Dequeue();

        bool visibleLink = phase is Phase.Online or Phase.Closing;
        MessageSendProgress? sendProgress = visibleLink ? transfer?.SendProgress : null;
        var next = new LinkStatus(phase, detail, txProfile, rxProfile, impairment,
            visibleLink ? throughput.Sum(entry => (double)entry.Sent * 0.8) : 0,
            visibleLink ? throughput.Sum(entry => (double)entry.Received * 0.8) : 0,
            corrections, retries, transfer?.Queued ?? 0, visibleLink ? cipher?.Fingerprint : null,
            visibleLink && PasswordRequired, error)
        {
            ConversationId = visibleLink ? conversationId : null,
            SendProgress = sendProgress,
            SendDetails = CurrentSendDetails(sendProgress),
            Activity = activity,
            SupportsFileTransfer = visibleLink && transfer?.SupportsFiles == true,
            BurstMode = visibleLink && useBursts,
            FullDuplex = visibleLink && fullDuplex,
            TransmitCarrierHz = visibleLink && txProfile is > 0 and <= ModemProfile.Fastest ? ModemProfile.All[txProfile].CarrierHz(txModes.Alternate(txProfile)) : 0,
            ReceiveCarrierHz = visibleLink && rxProfile is > 0 and <= ModemProfile.Fastest ? ModemProfile.All[rxProfile].CarrierHz(rxModes.Alternate(rxProfile)) : 0,
        };
        if (next == status)
            return;
        Volatile.Write(ref status, next);
        StatusChanged?.Invoke(next);
    }

    private enum Step
    {
        Idle,
        Listening,
        Discovery,
        Offered,
        WaitKey,
        WaitConfirm,
        WaitConfirmed,
        WaitMeasure,
        WaitReport,
        WaitConfigure,
        WaitReady,
        AwaitFirst,
        FirstPoll,
        Active,
        Linger,
    }
}
