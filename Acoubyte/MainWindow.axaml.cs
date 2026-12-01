using System.Collections.ObjectModel;
using Acoubyte.Audio;
using Acoubyte.Modem;
using Acoubyte.Protocol;
using Acoubyte.Storage;
using Acoubyte.Ui;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Phase = Acoubyte.Protocol.LinkStatus.Phase;

namespace Acoubyte;

public sealed partial class MainWindow : Window
{
    private static readonly IBrush Quiet = new SolidColorBrush(Color.Parse("#8195AA"));
    private static readonly IBrush Mint = new SolidColorBrush(Color.Parse("#67E4C4"));
    private static readonly IBrush Caution = new SolidColorBrush(Color.Parse("#FFD08D"));
    private static readonly IBrush Danger = new SolidColorBrush(Color.Parse("#FFAAA7"));
    private static readonly FilePickerFileType PlainText = new("文本文件") { Patterns = ["*.txt", "*.md", "*.csv", "*.log"] };
    private readonly ObservableCollection<ChatEntry> conversation = [];
    private readonly Dictionary<long, ChatEntry> byId = [];
    private readonly MessageStore store = new(LocalFiles.Root);
    private readonly DispatcherTimer spectrumTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly CancellationTokenSource lifetime = new();

    private IMeteredAudioDuplex? audio;
    private AcousticSession? link;
    private CancellationTokenSource? dialing;
    private bool forceCanceling;
    private LinkStatus state = new(Phase.Idle, "监听来电，或建立新连接", 0, 0, null, 0, 0, 0, 0, 0, null, false, null);
    private string? lastLinkError;
    private bool listening;
    private bool changingDevices;
    private bool operating;
    private CancellationTokenSource? importStop;
    private bool initialized;
    private bool closing;
    private bool closeComplete;

    public MainWindow()
    {
        InitializeComponent();
        DuplexEnabled.IsChecked = settings.FullDuplex;
        OutputPlot.Accent = Color.Parse("#B0B5FF");
        Conversation.ItemsSource = conversation;
        spectrumTimer.Tick += UpdateSpectra;
        initialized = true;
        UpdateUi();
    }

    private bool HaveDevices => settings.UseAudioBridge
        || (InputDevice.SelectedItem is WasapiDuplex.Endpoint && OutputDevice.SelectedItem is WasapiDuplex.Endpoint);

    private byte ModeCeiling => ModeBox.SelectedIndex == 1 ? (byte)0 : ModemProfile.Fastest;

    private bool FullDuplexRequested()
    {
        if (DuplexEnabled.IsChecked != true)
            return false;
        return settings.UseAudioBridge || !(InputDevice.SelectedItem is WasapiDuplex.Endpoint { Loopback: true } input
            && OutputDevice.SelectedItem is WasapiDuplex.Endpoint output && input.Id == output.Id);
    }

    private async void WindowOpened(object? sender, EventArgs args)
    {
        spectrumTimer.Start();
        await OperateAsync(async () =>
        {
            await Task.Run(archive.Initialize);
            RefreshHistory(null);
            if (OperatingSystem.IsWindows())
                LoadStartupSettings();
            await RefreshDevicesAsync();
        });
    }

    private void WindowResized(object? sender, SizeChangedEventArgs args)
    {
        if (initialized)
            LayoutRoot.RowDefinitions[1].Height = new GridLength(args.NewSize.Height < 740 ? 146 : 178);
    }

    private async void RefreshClicked(object? sender, RoutedEventArgs args) => await OperateAsync(RefreshDevicesAsync);

    private async Task RefreshDevicesAsync()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("音频设备后端需要 Windows WASAPI。");
        await CloseAudioAsync();
        var (inputs, outputs) = await Task.Run(WasapiDuplex.Enumerate);
        changingDevices = true;
        InputDevice.ItemsSource = inputs;
        OutputDevice.ItemsSource = outputs;
        MonitorDevice.ItemsSource = outputs;
        SelectConfiguredDevices();
        if (!settings.UseAudioBridge && (inputs.Count == 0 || outputs.Count == 0))
            ShowError("没有找到可用的输入和输出组合。接入音频设备后点击刷新。");
    }

    private async void DeviceChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!initialized || changingDevices || listening || state.Busy)
            return;
        if (InputDevice.SelectedItem is WasapiDuplex.Endpoint input)
            settings = settings with { InputId = input.Id, InputLoopback = input.Loopback };
        if (OutputDevice.SelectedItem is WasapiDuplex.Endpoint output)
            settings = settings with { OutputId = output.Id };
        if (audio is not null)
            await OperateAsync(CloseAudioAsync);
        else
            UpdateUi();
    }

    private async void PreviewClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (audio is null)
            await OpenAudioAsync();
        else
            await CloseAudioAsync();
    });

    private async void ToneClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        await OpenAudioAsync();
        var tone = new float[ModemProfile.SampleRate * 2];
        double phase = 0;
        for (int i = 0; i < tone.Length; i++)
        {
            double fraction = (double)i / tone.Length;
            phase += 2 * Math.PI * (450 + 2500 * fraction) / ModemProfile.SampleRate;
            tone[i] = (float)(0.22 * Math.Min(1, Math.Min(fraction, 1 - fraction) * 24) * Math.Sin(phase));
        }

        await audio!.PlayAsync(tone, lifetime.Token);
    });

    private async void ListenClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        bool next = !listening;
        bool fullDuplex = next && FullDuplexRequested();
        await OpenAudioAsync();
        await link!.SetListeningAsync(next, InboundPassword.Text ?? string.Empty, ModeCeiling, fullDuplex);
        listening = next;
        ApplyState(link.Status);
    });

    private async void ConnectClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (state.Busy)
        {
            if (link is not null)
            {
                try
                {
                    await link.CloseAsync();
                }
                catch (OperationCanceledException)
                {
                }
            }
            return;
        }

        string? expected = ExpectedFingerprint();
        bool fullDuplex = FullDuplexRequested();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        dialing = cancellation;
        UpdateUi();
        try
        {
            await OpenAudioAsync(cancellationToken: cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            var current = link!;
            await current.DialAsync(InboundPassword.Text ?? string.Empty, OutboundPassword.Text ?? string.Empty, ModeCeiling,
                expected, fullDuplex);
            if (link == current && !cancellation.IsCancellationRequested)
                ApplyState(current.Status);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            dialing = null;
        }
    });

    private async void ForceCancelClicked(object? sender, RoutedEventArgs args)
    {
        if (forceCanceling || (!state.Busy && dialing is null))
            return;

        forceCanceling = true;
        ErrorBanner.IsVisible = false;
        UpdateUi();
        try
        {
            dialing?.Cancel();
            importStop?.Cancel();
            if (link is { } current)
            {
                await current.ForceCancelAsync();
                if (link == current)
                    ApplyState(current.Status);
            }
            else
            {
                ApplyState(state with { Detail = "已强制取消连接", Error = null });
            }
        }
        catch (Exception exception)
        {
            if (!closing)
                ShowError(exception.Message);
        }
        finally
        {
            forceCanceling = false;
            UpdateUi();
        }
    }

    private async Task OpenAudioAsync(WebSocketDuplex? ready = null, CancellationToken cancellationToken = default)
    {
        if (audio is not null)
            return;
        CancellationToken token = cancellationToken.CanBeCanceled ? cancellationToken : lifetime.Token;
        account ??= accountStore.Open();
        IMeteredAudioDuplex device;
        if (settings.UseAudioBridge)
        {
            Uri endpoint = WebSocketDuplex.ParseEndpoint(settings.AudioBridgeEndpoint ?? PcmWebSocket.DefaultEndpoint);
            device = ready ?? await WebSocketDuplex.ConnectAsync(endpoint, token);
        }
        else
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("需要 Windows WASAPI 音频设备。");
            if (InputDevice.SelectedItem is not WasapiDuplex.Endpoint input || OutputDevice.SelectedItem is not WasapiDuplex.Endpoint output)
                throw new InvalidOperationException("请分别选择输入和输出设备。");
            device = await Task.Run(() => new WasapiDuplex(input, output), token);
        }

        if (token.IsCancellationRequested)
        {
            await device.DisposeAsync();
            token.ThrowIfCancellationRequested();
        }

        audio = device;
        var current = new AcousticSession(device, store, null, supportV34: true, account: account.Signing, archive: archive);
        link = current;
        device.Faulted += exception => Dispatcher.UIThread.Post(() => AudioFault(device, exception));
        current.StatusChanged += snapshot => Dispatcher.UIThread.Post(() =>
        {
            if (link == current)
                ApplyState(snapshot);
        });
        current.MessageChanged += (message, _) =>
        {
            if (current.Status.ConversationId is { } id)
                Dispatcher.UIThread.Post(() => ShowMessage(id, message.Id));
        };
        if (device is WebSocketDuplex bridge)
            bridge.Start();
        await ApplyMonitorAsync();
        if (audio != device)
            throw new IOException("音频通道已不可用。");
        UpdateUi();
    }

    private async void AudioFault(IMeteredAudioDuplex device, Exception exception)
    {
        if (audio != device)
            return;
        try
        {
            await CloseAudioAsync();
        }
        catch (Exception cleanup)
        {
            ShowError($"音频通道故障。{exception.Message} {cleanup.Message}");
            return;
        }

        ShowError($"音频通道故障。{exception.Message}");
    }

    private async Task CloseAudioAsync()
    {
        var oldLink = link;
        var oldAudio = audio;
        link = null;
        audio = null;
        listening = false;
        try
        {
            try
            {
                await CloseMonitorAsync(oldAudio);
            }
            finally
            {
                if (oldLink is not null)
                    await oldLink.DisposeAsync();
            }
        }
        finally
        {
            if (oldAudio is not null)
                await oldAudio.DisposeAsync();
            ApplyState(new LinkStatus(Phase.Idle, "监听来电，或建立新连接", 0, 0, null, 0, 0, 0, 0, 0, null, false, null));
        }
    }

    private async Task OperateAsync(Func<Task> operation)
    {
        if (operating || closing)
            return;
        operating = true;
        ErrorBanner.IsVisible = false;
        UpdateUi();
        try
        {
            await operation();
        }
        catch (Exception exception)
        {
            if (!closing)
                ShowError(exception.Message);
        }
        finally
        {
            operating = false;
            UpdateUi();
        }
    }

    private async void SendClicked(object? sender, RoutedEventArgs args) => await SendTextAsync();

    private void ComposeChanged(object? sender, TextChangedEventArgs args)
    {
        if (initialized)
            UpdateComposer();
    }

    private async void ComposeKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && args.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            args.Handled = true;
            await SendTextAsync();
        }
    }

    private Task SendTextAsync()
    {
        string? text = Composer.Text;
        return string.IsNullOrEmpty(text) ? Task.CompletedTask : ImportAsync(async token =>
        {
            MessageStore.TextMessage message = await store.FromTextAsync(text, token);
            return (message, text);
        });
    }

    private async void FileClicked(object? sender, RoutedEventArgs args) =>
        await SendFileAsync(asText: !state.SupportsFileTransfer);

    private async void SendTextFileClicked(object? sender, RoutedEventArgs args) => await SendFileAsync(asText: true);

    private Task SendFileAsync(bool asText) => ImportAsync(async token =>
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = asText ? "选择要作为消息发送的文本文件" : "选择要发送的文件",
            FileTypeFilter = asText ? [PlainText, FilePickerFileTypes.All] : [FilePickerFileTypes.All],
        });
        if (files.Count == 0)
            return (null, null);
        using IStorageFile file = files[0];
        await using Stream stream = await file.OpenReadAsync();
        var message = asText ? await store.FromFileAsync(stream, token) : await store.FromAttachmentAsync(stream, file.Name, token);
        return (message, null);
    });

    private async Task ImportAsync(Func<CancellationToken, Task<(MessageStore.TextMessage? Message, string? Draft)>> import)
    {
        if (importStop is not null || closing || forceCanceling || !ViewingLiveConversation || state.State != Phase.Online
            || selectedConversation is not { } destination || link is not { } current)
            return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        importStop = cancellation;
        CancellationToken token = cancellation.Token;
        UpdateComposer();
        MessageStore.TextMessage? prepared = null;
        try
        {
            var (message, draft) = await import(token);
            prepared = message;
            token.ThrowIfCancellationRequested();
            if (prepared is null)
                return;
            if (link != current || current.Status.ConversationId != destination.Id)
                throw new IOException("音频连接已经结束，消息未发送。");
            await current.QueueAsync(prepared, destination.Id, token);
            prepared = null;
            if (draft is not null)
            {
                if (ViewingLiveConversation && selectedConversation?.Id == destination.Id && Composer.Text == draft)
                    Composer.Clear();
                else if (state.ConversationId == destination.Id && liveDraft == draft)
                    liveDraft = null;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!closing)
                ShowError(exception is System.Text.DecoderFallbackException ? "文件包含无效文本编码。" : exception.Message);
        }
        finally
        {
            importStop = null;
            if (prepared is not null)
                File.Delete(prepared.Path);
            UpdateComposer();
        }
    }

    private async void CopyClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ChatEntry { CanCopy: true } entry } && Clipboard is not null)
        {
            try
            {
                await Clipboard.SetTextAsync(entry.Preview);
            }
            catch (Exception exception)
            {
                ShowError(exception.Message);
            }
        }
    }

    private async void SaveClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ChatEntry entry })
            return;
        try
        {
            string? fileName = entry.Message.FileName;
            if (fileName is not null)
                AttachmentHeader.ValidateName(fileName);
            using IStorageFile? destination = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = fileName is null ? "保存完整消息" : "保存文件",
                SuggestedFileName = fileName ?? $"Acoubyte-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                DefaultExtension = fileName is null ? "txt" : null,
                FileTypeChoices = fileName is null ? [PlainText] : [FilePickerFileTypes.All],
            });
            if (destination is null)
                return;
            await using Stream source = new FileStream(entry.Message.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            await using Stream target = await destination.OpenWriteAsync();
            if (target.CanSeek)
                target.SetLength(0);
            await source.CopyToAsync(target, lifetime.Token);
        }
        catch (Exception exception)
        {
            if (!closing)
                ShowError(exception.Message);
        }
    }

    private void ApplyState(LinkStatus snapshot)
    {
        Guid? previous = state.ConversationId;
        state = snapshot;
        if (state.ConversationId != previous)
        {
            liveDraft = null;
            Composer.Clear();
            if (!closing)
                TryRefreshHistory(state.ConversationId ?? selectedConversation?.Id, resetFilters: state.ConversationId is not null);
        }

        if (snapshot.Error is { } failure && failure != lastLinkError)
            ShowError(failure);
        lastLinkError = snapshot.Error;
        UpdateUi();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBanner.IsVisible = true;
    }

    private void DismissError(object? sender, RoutedEventArgs args) => ErrorBanner.IsVisible = false;

    private void UpdateUi()
    {
        string label = state.State switch
        {
            Phase.Idle => "待命",
            Phase.Listening => "监听中",
            Phase.Discovering => "发现对端",
            Phase.Authenticating => "密钥与账号验证",
            Phase.Probing => "线路探测",
            Phase.Negotiating => "速率协商",
            Phase.Online => "已连接",
            _ => "正在关闭",
        };
        StateBadge.Text = label;
        StateLight.Fill = state.Error is not null ? Danger : state.State is Phase.Listening or Phase.Online ? Mint : state.Busy ? Caution : Quiet;
        LinkTitle.Text = state.State == Phase.Idle ? "音频通道待命" : label;
        UpdateLinkActivity(state);
        TxRate.Text = Rate(state.TransmitBitsPerSecond);
        RxRate.Text = Rate(state.ReceiveBitsPerSecond);
        TxProfile.Text = state.Connected ? Profile(state.TransmitProfile) : "—";
        RxProfile.Text = state.Connected ? Profile(state.ReceiveProfile) : "—";
        ToolTip.SetTip(TxProfile, state.Connected ? ProfileTip(state.TransmitCarrierHz) : null);
        ToolTip.SetTip(RxProfile, state.Connected ? ProfileTip(state.ReceiveCarrierHz) : null);
        double? interference = state.InterferencePercent;
        var interferenceBrush = interference > 50 ? Caution : Mint;
        Interference.Text = interference is { } percent ? $"{percent:0.0}%" : "—";
        InterferenceBar.Value = interference ?? 0;
        InterferenceBar.Foreground = interferenceBrush;
        Interference.Foreground = interference is null ? Quiet : interferenceBrush;
        CorrectionCount.Text = $"纠错 {state.Corrections:N0} bit   ·   重传 {state.Retries:N0}";
        Fingerprint.Text = state.Fingerprint is null ? "会话指纹  —" :
            $"会话指纹  {state.Fingerprint}{(state.PasswordAuthenticated ? "   ·   口令已验证" : "")}";
        InputCapture.Text = audio is null ? "监看未开启" : "正在采样";

        bool available = !operating && !closing && !forceCanceling;
        bool canChange = available && !listening && !state.Busy;
        InputDevice.IsEnabled = canChange;
        OutputDevice.IsEnabled = canChange;
        UpdateSettingsUi(available, canChange);
        PreviewButton.IsEnabled = canChange && HaveDevices;
        ToneButton.IsEnabled = canChange && HaveDevices;
        RefreshButton.IsEnabled = canChange;
        InboundPassword.IsEnabled = canChange;
        ModeBox.IsEnabled = canChange;
        DuplexEnabled.IsEnabled = canChange;
        OutboundPassword.IsEnabled = available && !state.Busy;
        ExpectedPeer.IsEnabled = available && !state.Busy && selectedConversation is null;
        ListenButton.Content = listening ? "停止监听" : "开始监听";
        ListenButton.IsEnabled = available && !state.Busy && HaveDevices;
        PreviewButton.Content = audio is null ? "开启监看" : "关闭监看";
        ConnectButton.IsEnabled = available && HaveDevices && state.State != Phase.Closing;
        ConnectButton.Content = state.State switch
        {
            Phase.Online => "结束连接",
            Phase.Closing => "正在关闭…",
            _ when state.Busy => "取消连接",
            _ => selectedConversation is null ? "建立连接" : "重拨此账号",
        };
        ConnectButton.Classes.Set("primary", !state.Busy);
        ConnectButton.Classes.Set("danger", state.Busy);
        ForceCancelButton.IsVisible = state.Busy || dialing is not null || forceCanceling;
        ForceCancelButton.IsEnabled = !forceCanceling && (state.Busy || dialing is not null);
        UpdateHistoryUi(available);
        UpdateComposer();
    }

    private void UpdateComposer()
    {
        bool online = state.State == Phase.Online && ViewingLiveConversation && !closing && !forceCanceling;
        Composer.IsEnabled = online;
        SendButton.IsEnabled = online && importStop is null && !string.IsNullOrEmpty(Composer.Text);
        FileButton.IsEnabled = online && importStop is null;
        FileButton.Content = importStop is not null ? "正在处理…" : online && !state.SupportsFileTransfer ? "发送文本文件" : "发送文件";
        ToolTip.SetTip(FileButton, online && !state.SupportsFileTransfer ? "对端版本仅支持文本消息" : null);
    }

    private void UpdateSpectra(object? sender, EventArgs args)
    {
        double input = InputPlot.Update(audio?.InputMeter);
        double output = OutputPlot.Update(audio?.OutputMeter);
        InputLevel.Text = audio is null ? "— dBFS" : $"{input:0.0} dBFS";
        OutputLevel.Text = audio is null ? "— dBFS" : $"{output:0.0} dBFS";
        if (link?.Status is { } snapshot)
        {
            UpdateLinkActivity(snapshot);
            UpdateSendProgress(snapshot, ViewingLiveConversation && snapshot.ConversationId == state.ConversationId,
                !operating && !closing && !forceCanceling);
        }
    }

    private void UpdateLinkActivity(LinkStatus snapshot)
    {
        string summary = snapshot.State != Phase.Online ? snapshot.Detail : snapshot.FullDuplex
            ? "全双工 · 可同时收发"
            : snapshot.BurstMode ? "轮转收发 · 高档位合并确认" : "轮转收发 · 兼容模式";
        if (snapshot.Activity is { } current && (snapshot.State != Phase.Online
            || snapshot.SendProgress?.State is MessageSendState.Sending or MessageSendState.Cancelling))
        {
            if (current.Playback is null)
                summary = current.Sending;
            else if (current.Playback.FinishedAt < 0)
                summary = $"{current.Sending} · {100d * current.Playback.Samples / current.Playback.TotalSamples:0}%"
                    + (current.Playback.RemainingMilliseconds > 0 ? $" · 约 {FormatDuration(current.Playback.RemainingMilliseconds)}" : "");
            else if (current.Waiting.Length > 0)
            {
                summary = current.Waiting;
                if (current.WaitUntil is { } deadline && deadline - (link?.ElapsedMilliseconds ?? 0) is > 0 and var remaining)
                    summary += $" · 本轮剩余 {FormatDuration(remaining)}";
            }
        }

        LinkDescription.Text = summary;
    }

    private async void WindowClosing(object? sender, WindowClosingEventArgs args)
    {
        if (closeComplete)
            return;
        args.Cancel = true;
        if (closing)
            return;
        closing = true;
        UpdateUi();
        try
        {
            await lifetime.CancelAsync();
            while (operating || importStop is not null || forceCanceling)
                await Task.Delay(80);
            if (link is { } current && current.Status.Busy)
            {
                try
                {
                    await current.CloseAsync();
                }
                catch (OperationCanceledException)
                {
                }
                while (link == current && current.Status.Busy)
                    await Task.Delay(150);
            }

            await CloseAudioAsync();
            store.Dispose();
        }
        catch (Exception exception)
        {
            closing = false;
            ShowError($"关闭时遇到错误。{exception.Message}");
            UpdateUi();
            return;
        }

        spectrumTimer.Stop();
        lifetime.Dispose();
        closeComplete = true;
        Close();
    }

    private static string Rate(double bitsPerSecond) => bitsPerSecond < 1000
        ? $"{bitsPerSecond:0} bit/s" : $"{bitsPerSecond / 1000:0.00} kb/s";

    private static string Profile(byte mode)
    {
        ModemProfile profile = ModemProfile.All[mode];
        return $"{profile.Name} · {Rate(profile.CodedBitsPerSecond)}";
    }

    private static string ProfileTip(int carrier) => carrier > 0
        ? $"物理层档位上限 · 载波 {carrier} Hz" : "物理层档位上限";
}
