using Acoubyte.Audio;
using Acoubyte.Protocol;
using Acoubyte.Storage;
using Acoubyte.Ui;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Acoubyte;

public sealed partial class MainWindow
{
    private readonly ProfileStore profileStore = new(LocalFiles.Root);
    private readonly AccountStore accountStore = new(LocalFiles.Root);
    private ProfileStore.Summary activeProfile = new(Guid.Empty, "默认");
    private ProfileStore.Settings settings = new();
    private AccountStore.Account? account;
    private WasapiMonitor? outputMonitor;
    private WasapiMonitor? inputMonitor;

    private void LoadStartupSettings()
    {
        var data = profileStore.List();
        activeProfile = data.Profiles.Single(item => item.Id == data.Active);
        ApplySettings(profileStore.Load(data.Active));
    }

    private void ApplySettings(ProfileStore.Settings value)
    {
        settings = value;
        changingDevices = true;
        InboundPassword.Text = settings.InboundPassword;
        OutboundPassword.Text = settings.OutboundPassword;
        ExpectedPeer.Text = settings.ExpectedPeer;
        ModeBox.SelectedIndex = settings.RobustMode ? 1 : 0;
        DuplexEnabled.IsChecked = settings.FullDuplex;
        MonitorEnabled.IsChecked = settings.MonitorOutput;
        InputMonitorEnabled.IsChecked = settings.MonitorInput;
        SelectConfiguredDevices();
        UpdateUi();
    }

    private void SelectConfiguredDevices()
    {
        changingDevices = true;
        try
        {
            var inputs = InputDevice.ItemsSource as IReadOnlyList<WasapiDuplex.Endpoint> ?? [];
            var outputs = OutputDevice.ItemsSource as IReadOnlyList<WasapiDuplex.Endpoint> ?? [];
            InputDevice.SelectedItem = settings.InputId is null ? inputs.FirstOrDefault()
                : inputs.FirstOrDefault(item => item.Id == settings.InputId && item.Loopback == settings.InputLoopback);
            OutputDevice.SelectedItem = settings.OutputId is null ? outputs.FirstOrDefault()
                : outputs.FirstOrDefault(item => item.Id == settings.OutputId);
            MonitorDevice.SelectedItem = settings.MonitorId is null ? outputs.FirstOrDefault()
                : outputs.FirstOrDefault(item => item.Id == settings.MonitorId);
            InputDevice.PlaceholderText = settings.InputId is null ? "选择输入设备" : "已保存的输入设备不可用";
            OutputDevice.PlaceholderText = settings.OutputId is null ? "选择输出设备" : "已保存的输出设备不可用";
            MonitorDevice.PlaceholderText = settings.MonitorId is null ? "选择监听扬声器" : "已保存的监听扬声器不可用";
        }
        finally
        {
            changingDevices = false;
        }
    }

    private ProfileStore.Settings CaptureSettings()
    {
        var input = InputDevice.SelectedItem as WasapiDuplex.Endpoint;
        return settings with
        {
            InputId = input?.Id ?? settings.InputId,
            InputLoopback = input?.Loopback ?? settings.InputLoopback,
            OutputId = (OutputDevice.SelectedItem as WasapiDuplex.Endpoint)?.Id ?? settings.OutputId,
            MonitorId = (MonitorDevice.SelectedItem as WasapiDuplex.Endpoint)?.Id ?? settings.MonitorId,
            MonitorOutput = MonitorEnabled.IsChecked == true,
            MonitorInput = InputMonitorEnabled.IsChecked == true,
            InboundPassword = InboundPassword.Text ?? "",
            OutboundPassword = OutboundPassword.Text ?? "",
            RobustMode = ModeBox.SelectedIndex == 1,
            FullDuplex = DuplexEnabled.IsChecked == true,
            ExpectedPeer = ExpectedPeer.Text?.Trim() ?? "",
        };
    }

    private async void ProfilesClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (listening || state.Busy)
            return;
        var dialog = new ProfileWindow(profileStore, CaptureSettings(), activeProfile);
        await dialog.ShowDialog(this);
        activeProfile = dialog.Active;
        if (dialog.SelectedSettings is { } loaded)
        {
            await CloseAudioAsync();
            ApplySettings(loaded);
        }
    });

    private async void LocalAccountClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        account ??= accountStore.Open();
        var dialog = new AccountWindow(accountStore, account, canChange: !listening && !state.Busy);
        await dialog.ShowDialog(this);
        if (dialog.Account is not { } current)
            return;
        account = current;
        if (dialog.AccountChanged)
            await CloseAudioAsync();
    });

    private string? ExpectedFingerprint()
    {
        if (selectedConversation is { } previous)
            return previous.Peer.Fingerprint;
        return string.IsNullOrWhiteSpace(ExpectedPeer.Text) ? null : PeerProof.NormalizeFingerprint(ExpectedPeer.Text);
    }

    private async void MonitorChanged(object? sender, RoutedEventArgs args)
    {
        if (!initialized || changingDevices)
            return;
        settings = settings with
        {
            MonitorOutput = MonitorEnabled.IsChecked == true,
            MonitorInput = InputMonitorEnabled.IsChecked == true,
            MonitorId = (MonitorDevice.SelectedItem as WasapiDuplex.Endpoint)?.Id ?? settings.MonitorId,
        };
        await OperateAsync(() => sender == InputMonitorEnabled && settings.MonitorInput && audio is null && HaveDevices
            ? OpenAudioAsync() : ApplyMonitorAsync());
    }

    private async Task ApplyMonitorAsync()
    {
        if (audio is not { } device)
            return;
        WasapiDuplex.Endpoint? target = MonitorDevice.SelectedItem as WasapiDuplex.Endpoint;
        bool playOutput = MonitorEnabled.IsChecked == true;
        bool playInput = InputMonitorEnabled.IsChecked == true;
        try
        {
            await CloseMonitorAsync(device);
            if ((!playInput && !playOutput) || audio != device)
                return;
            if (target is null)
                throw new InvalidOperationException("请选择可用的监听扬声器。");

            if (playOutput && target.Id != (OutputDevice.SelectedItem as WasapiDuplex.Endpoint)?.Id)
                outputMonitor = await OpenMonitorAsync(device, target, input: false);
            if (playInput && audio == device)
            {
                if (InputDevice.SelectedItem is WasapiDuplex.Endpoint { Loopback: true } source && source.Id == target.Id)
                    throw new InvalidOperationException("输入回采与监听扬声器是同一个设备，请选择其他监听扬声器。");
                inputMonitor = await OpenMonitorAsync(device, target, input: true);
            }
        }
        catch (Exception exception)
        {
            ShowError($"通道声音播放。{exception.Message}");
        }
    }

    private async Task<WasapiMonitor?> OpenMonitorAsync(WasapiDuplex device, WasapiDuplex.Endpoint target, bool input)
    {
        var next = await Task.Run(() => new WasapiMonitor(target, input ? device.CaptureRate : null, (monitor, exception) =>
            Dispatcher.UIThread.Post(() => MonitorFault(monitor, exception))));
        Exception? failure = next.Failure;
        if (audio != device || failure is not null)
        {
            await next.DisposeAsync();
            if (failure is not null)
                ShowError($"监听扬声器故障。{failure.Message}");
            return null;
        }

        device.SetMonitor(next, input);
        return next;
    }

    private async Task CloseMonitorAsync(WasapiDuplex? owner)
    {
        try
        {
            await CloseMonitorAsync(owner, input: true);
        }
        finally
        {
            await CloseMonitorAsync(owner, input: false);
        }
    }

    private async Task CloseMonitorAsync(WasapiDuplex? owner, bool input)
    {
        owner?.SetMonitor(null, input);
        var old = input ? inputMonitor : outputMonitor;
        if (input)
            inputMonitor = null;
        else
            outputMonitor = null;
        if (old is not null)
            await old.DisposeAsync();
    }

    private async void MonitorFault(WasapiMonitor monitor, Exception exception)
    {
        bool input = monitor == inputMonitor;
        if (!input && monitor != outputMonitor)
            return;
        try
        {
            await CloseMonitorAsync(audio, input);
            ShowError($"监听扬声器故障。{exception.Message}");
        }
        catch (Exception cleanup)
        {
            ShowError($"监听扬声器故障。{exception.Message} {cleanup.Message}");
        }
    }

    private void UpdateSettingsUi(bool available, bool canChange)
    {
        bool windows = OperatingSystem.IsWindows();
        ProfileButton.Content = $"配置 · {activeProfile.Name}";
        ProfileButton.IsEnabled = windows && canChange;
        LocalAccountButton.IsEnabled = windows && available;
        MonitorEnabled.IsEnabled = windows && available;
        InputMonitorEnabled.IsEnabled = windows && available;
        MonitorDevice.IsEnabled = windows && available && (MonitorEnabled.IsChecked == true || InputMonitorEnabled.IsChecked == true);
    }
}
