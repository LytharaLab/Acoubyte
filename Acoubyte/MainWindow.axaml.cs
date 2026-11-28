using System.Collections.ObjectModel;
using Acoubyte.Audio;
using Acoubyte.Modem;
using Acoubyte.Protocol;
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
    private readonly Dictionary<Guid, ChatEntry> byId = [];
    private readonly MessageStore store = new();
    private readonly DispatcherTimer spectrumTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly CancellationTokenSource lifetime = new();

    private WasapiDuplex? audio;
    private AcousticSession? link;
    private LinkStatus state = new(Phase.Idle, "监听来电，或建立新连接", 0, 0, null, 0, 0, 0, 0, 0, null, false, null);
    private string? lastLinkError;
    private bool listening;
    private bool changingDevices;
    private bool operating;
    private bool importing;
    private bool initialized;
    private bool closing;
    private bool closeComplete;

    public MainWindow()
    {
        InitializeComponent();
        OutputPlot.Accent = Color.Parse("#B0B5FF");
        Conversation.ItemsSource = conversation;
        spectrumTimer.Tick += UpdateSpectra;
        initialized = true;
        UpdateUi();
    }

    private bool HaveDevices => InputDevice.SelectedItem is WasapiDuplex.Endpoint && OutputDevice.SelectedItem is WasapiDuplex.Endpoint;

    private byte ModeCeiling => ModeBox.SelectedIndex == 1 ? (byte)0 : (byte)(ModemProfile.All.Count - 1);

    private async void WindowOpened(object? sender, EventArgs args)
    {
        spectrumTimer.Start();
        await OperateAsync(RefreshDevicesAsync);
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
        var previousInput = InputDevice.SelectedItem as WasapiDuplex.Endpoint;
        var previousOutput = OutputDevice.SelectedItem as WasapiDuplex.Endpoint;
        var (inputs, outputs) = await Task.Run(WasapiDuplex.Enumerate);
        changingDevices = true;
        InputDevice.ItemsSource = inputs;
        OutputDevice.ItemsSource = outputs;
        InputDevice.SelectedItem = inputs.FirstOrDefault(device => device.Id == previousInput?.Id && device.Loopback == previousInput.Loopback)
            ?? inputs.FirstOrDefault();
        OutputDevice.SelectedItem = outputs.FirstOrDefault(device => device.Id == previousOutput?.Id) ?? outputs.FirstOrDefault();
        changingDevices = false;
        if (inputs.Count == 0 || outputs.Count == 0)
            ShowError("没有找到可用的输入和输出组合。接入音频设备后点击刷新。");
    }

    private async void DeviceChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!initialized || changingDevices || listening || state.Busy)
            return;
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
        await OpenAudioAsync();
        bool next = !listening;
        await link!.SetListeningAsync(next, InboundPassword.Text ?? string.Empty, ModeCeiling);
        listening = next;
        ApplyState(link.Status);
    });

    private async void ConnectClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (state.Busy)
        {
            if (link is not null)
                await link.CloseAsync();
            return;
        }

        await OpenAudioAsync();
        await link!.DialAsync(InboundPassword.Text ?? string.Empty, OutboundPassword.Text ?? string.Empty, ModeCeiling);
        ApplyState(link.Status);
    });

    private async Task OpenAudioAsync()
    {
        if (audio is not null)
            return;
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("需要 Windows WASAPI 音频设备。");
        if (InputDevice.SelectedItem is not WasapiDuplex.Endpoint input || OutputDevice.SelectedItem is not WasapiDuplex.Endpoint output)
            throw new InvalidOperationException("请分别选择输入和输出设备。");

        WasapiDuplex device = await Task.Run(() => new WasapiDuplex(input, output));
        audio = device;
        var current = new AcousticSession(device, store);
        link = current;
        device.Faulted += exception => Dispatcher.UIThread.Post(() => AudioFault(device, exception));
        current.StatusChanged += snapshot => Dispatcher.UIThread.Post(() =>
        {
            if (link == current)
                ApplyState(snapshot);
        });
        current.MessageChanged += (message, delivery) => Dispatcher.UIThread.Post(() => ShowMessage(message, delivery));
        UpdateUi();
    }

    private async void AudioFault(WasapiDuplex device, Exception exception)
    {
        if (audio != device)
            return;
        try
        {
            await CloseAudioAsync();
        }
        catch (Exception cleanup)
        {
            ShowError($"音频设备故障。{exception.Message} {cleanup.Message}");
            return;
        }

        ShowError($"音频设备故障。{exception.Message}");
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
            if (oldLink is not null)
                await oldLink.DisposeAsync();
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

    private async void FileClicked(object? sender, RoutedEventArgs args) => await ImportAsync(async token =>
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择要发送的文本文件",
            FileTypeFilter = [PlainText, FilePickerFileTypes.All],
        });
        if (files.Count == 0)
            return (null, null);
        using IStorageFile file = files[0];
        await using Stream stream = await file.OpenReadAsync();
        return (await store.FromFileAsync(stream, token), null);
    });

    private async Task ImportAsync(Func<CancellationToken, Task<(MessageStore.TextMessage? Message, string? Draft)>> import)
    {
        if (importing || closing || state.State != Phase.Online || link is not { } current)
            return;
        importing = true;
        UpdateComposer();
        MessageStore.TextMessage? prepared = null;
        try
        {
            var (message, draft) = await import(lifetime.Token);
            prepared = message;
            if (prepared is null)
                return;
            if (link != current)
                throw new IOException("音频连接已经结束，文本未发送。");
            await current.QueueAsync(prepared);
            prepared = null;
            if (draft is not null && Composer.Text == draft)
                Composer.Clear();
        }
        catch (Exception exception)
        {
            if (!closing)
                ShowError(exception is System.Text.DecoderFallbackException ? "文件包含无效文本编码。" : exception.Message);
        }
        finally
        {
            if (prepared is not null)
                File.Delete(prepared.Path);
            importing = false;
            UpdateComposer();
        }
    }

    private async void CopyClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ChatEntry entry } && Clipboard is not null)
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
            using IStorageFile? destination = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存完整消息",
                SuggestedFileName = $"Acoubyte-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                DefaultExtension = "txt",
                FileTypeChoices = [PlainText],
            });
            if (destination is null)
                return;
            await using Stream source = File.OpenRead(entry.Message.Path);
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

    private void ShowMessage(MessageStore.TextMessage message, string delivery)
    {
        if (byId.TryGetValue(message.Id, out ChatEntry? existing))
        {
            existing.Update(delivery);
            return;
        }

        var entry = new ChatEntry(message, delivery);
        byId.Add(message.Id, entry);
        conversation.Add(entry);
        EmptyChat.IsVisible = false;
        Dispatcher.UIThread.Post(() => Conversation.ScrollIntoView(entry), DispatcherPriority.Background);
    }

    private void ApplyState(LinkStatus snapshot)
    {
        state = snapshot;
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
            Phase.Authenticating => "密钥确认",
            Phase.Probing => "线路探测",
            Phase.Negotiating => "速率协商",
            Phase.Online => "已连接",
            _ => "正在关闭",
        };
        StateBadge.Text = label;
        StateLight.Fill = state.Error is not null ? Danger : state.State is Phase.Listening or Phase.Online ? Mint : state.Busy ? Caution : Quiet;
        LinkTitle.Text = state.State == Phase.Idle ? "音频通道待命" : label;
        LinkDescription.Text = state.Detail;
        TxRate.Text = Rate(state.TransmitBitsPerSecond);
        RxRate.Text = Rate(state.ReceiveBitsPerSecond);
        TxProfile.Text = state.Connected ? Profile(state.TransmitProfile) : "—";
        RxProfile.Text = state.Connected ? Profile(state.ReceiveProfile) : "—";
        ToolTip.SetTip(TxProfile, state.TransmitCarrierHz > 0 ? $"发送载波 {state.TransmitCarrierHz} Hz" : null);
        ToolTip.SetTip(RxProfile, state.ReceiveCarrierHz > 0 ? $"接收载波 {state.ReceiveCarrierHz} Hz" : null);
        Interference.Text = state.Impairment is { } noise ? $"{100 * noise:0.0}%" : "—";
        InterferenceBar.Value = 100 * (state.Impairment ?? 0);
        InterferenceBar.Foreground = state.Impairment > 0.25 ? Caution : Mint;
        Interference.Foreground = state.Impairment > 0.25 ? Caution : state.Impairment is not null ? Mint : Quiet;
        CorrectionCount.Text = $"纠错 {state.Corrections:N0} bit   ·   重传 {state.Retries:N0}";
        Fingerprint.Text = state.Fingerprint is null ? "会话指纹  —" :
            $"会话指纹  {state.Fingerprint}   ·   {(state.PasswordAuthenticated ? "口令已验证" : "对端身份待核对")}";
        QueueLabel.Text = state.Queued > 0 ? $"待确认 {state.Queued} 条" : "";
        EmptyText.Text = state.Connected ? "通道已接通，可以发送第一条消息" : "建立音频连接后即可交换文本";
        InputCapture.Text = audio is null ? "监看未开启" : "正在采样";

        bool available = !operating && !closing;
        bool canChange = available && !listening && !state.Busy;
        InputDevice.IsEnabled = canChange;
        OutputDevice.IsEnabled = canChange;
        PreviewButton.IsEnabled = canChange && HaveDevices;
        ToneButton.IsEnabled = canChange && HaveDevices;
        RefreshButton.IsEnabled = canChange;
        InboundPassword.IsEnabled = canChange;
        ModeBox.IsEnabled = canChange;
        OutboundPassword.IsEnabled = available && !state.Busy;
        ListenButton.Content = listening ? "停止监听" : "开始监听";
        ListenButton.IsEnabled = available && !state.Busy && HaveDevices;
        PreviewButton.Content = audio is null ? "开启监看" : "关闭监看";
        ConnectButton.IsEnabled = available && HaveDevices && state.State != Phase.Closing;
        ConnectButton.Content = state.State switch
        {
            Phase.Online => "结束连接",
            Phase.Closing => "正在关闭…",
            _ when state.Busy => "取消连接",
            _ => "建立连接",
        };
        ConnectButton.Classes.Set("primary", !state.Busy);
        ConnectButton.Classes.Set("danger", state.Busy);
        UpdateComposer();
    }

    private void UpdateComposer()
    {
        bool online = state.State == Phase.Online && !closing;
        Composer.IsEnabled = online;
        SendButton.IsEnabled = online && !importing && !string.IsNullOrEmpty(Composer.Text);
        FileButton.IsEnabled = online && !importing;
        FileButton.Content = importing ? "正在处理…" : "发送文本文件";
    }

    private void UpdateSpectra(object? sender, EventArgs args)
    {
        double input = InputPlot.Update(OperatingSystem.IsWindows() ? audio?.InputMeter : null);
        double output = OutputPlot.Update(OperatingSystem.IsWindows() ? audio?.OutputMeter : null);
        InputLevel.Text = audio is null ? "— dBFS" : $"{input:0.0} dBFS";
        OutputLevel.Text = audio is null ? "— dBFS" : $"{output:0.0} dBFS";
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
            while (operating || importing)
                await Task.Delay(80);
            if (link is { } current && current.Status.Busy)
            {
                await current.CloseAsync();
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
}
