using Acoubyte.Protocol;
using Acoubyte.Storage;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Acoubyte.Ui;

internal sealed partial class AccountWindow : Window
{
    private readonly Action<string>? verify;
    private readonly AccountStore? store;
    private readonly bool canChange;
    private AccountStore.Account? account;

    public AccountWindow(string fingerprint, string publicKey)
    {
        InitializeComponent();
        Title = "本机账号";
        Summary.Text = "本机签名账号";
        FingerprintValue.Text = fingerprint;
        PublicKeyValue.Text = publicKey;
    }

    public AccountWindow(AccountStore store, AccountStore.Account account, bool canChange)
        : this(account.Fingerprint, account.PublicKey)
    {
        this.store = store;
        this.canChange = canChange;
        LocalDetails.IsVisible = true;
        Show(account);
    }

    public AccountWindow(PeerProof peer, bool verified, Action<string> verify) : this(peer.Fingerprint, peer.PublicKey)
    {
        this.verify = verify;
        Title = "对端账号";
        Summary.Text = verified ? "对端指纹已核对" : "签名有效，等待核对对端指纹";
        PeerDetails.IsVisible = true;
        SignatureValue.Text = peer.Signature;
    }

    public bool Verified { get; private set; }

    public AccountStore.Account? Account => account;

    public bool AccountChanged { get; private set; }

    private void Show(AccountStore.Account value)
    {
        account = value;
        FingerprintValue.Text = value.Fingerprint;
        PublicKeyValue.Text = value.PublicKey;
        SeedValue.Text = value.Seed;
        SeedValue.RevealPassword = false;
        RevealSeedButton.Content = "显示";
        SeedSource.Text = value.IsMachineDefault ? "本机默认种子" : "自定义种子";
        SeedHint.Text = canChange
            ? value.IsMachineDefault
                ? "本机默认种子保存在账号配置中，可复制到其他设备恢复同一账号。"
                : "自定义种子保存在账号配置中，不绑定当前电脑；「恢复本机默认」可返回默认账号。"
            : "连接进行中，暂时只能查看或复制账号信息。";
        RefreshActions();
    }

    private void RefreshActions()
    {
        if (account is null)
            return;
        bool idle = canChange && !ChangePanel.IsVisible;
        ChangeSeedButton.IsEnabled = idle;
        ResetSeedButton.IsEnabled = idle && !account.IsMachineDefault;
        ToolTip.SetTip(ChangeSeedButton, canChange ? null : "结束连接后才能更换账号种子。");
        ToolTip.SetTip(ResetSeedButton, account.IsMachineDefault ? "当前已是本机默认账号。"
            : canChange ? null : "结束连接后才能恢复本机默认账号。");
    }

    private async void CopyClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            if (Clipboard is not null)
                await Clipboard.SetTextAsync(FingerprintValue.Text!);
            ShowFeedback("已复制账号指纹。", true);
        }
        catch (Exception exception)
        {
            ShowFeedback(exception.Message, false);
        }
    }

    private async void CopySeedClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            if (Clipboard is null || account is null)
                return;
            await Clipboard.SetTextAsync(account.Seed);
            ShowFeedback("已复制账号种子。请妥善保管。", true);
        }
        catch (Exception exception)
        {
            ShowFeedback(exception.Message, false);
        }
    }

    private void RevealSeedClicked(object? sender, RoutedEventArgs args)
    {
        SeedValue.RevealPassword = !SeedValue.RevealPassword;
        RevealSeedButton.Content = SeedValue.RevealPassword ? "隐藏" : "显示";
    }

    private void ChangeSeedClicked(object? sender, RoutedEventArgs args)
    {
        if (store is null || !canChange)
            return;
        ChangePanel.IsVisible = true;
        NewSeed.Clear();
        NewSeed.Focus();
        Feedback.IsVisible = false;
        RefreshActions();
    }

    private void CancelSeedClicked(object? sender, RoutedEventArgs args)
    {
        ChangePanel.IsVisible = false;
        NewSeed.Clear();
        RefreshActions();
    }

    private async void ApplySeedClicked(object? sender, RoutedEventArgs args)
    {
        if (store is null || account is null || !canChange)
            return;
        string normalized;
        try
        {
            normalized = AccountStore.NormalizeSeed(NewSeed.Text ?? "");
        }
        catch (FormatException exception)
        {
            ShowFeedback(exception.Message, false);
            return;
        }

        if (normalized == account.Seed)
        {
            ChangePanel.IsVisible = false;
            NewSeed.Clear();
            RefreshActions();
            ShowFeedback("新种子与当前账号相同，未做更改。", true);
            return;
        }

        if (!await Confirmation.AskAsync(this, "更换账号种子",
                "更换后账号指纹和公钥会立即改变。已保存的会话和对端核对结果不会迁移，对端必须重新核对新指纹；请确认已备份当前自定义种子。",
                "更换账号"))
            return;

        try
        {
            AccountStore.Account updated = store.UseSeed(normalized);
            ChangePanel.IsVisible = false;
            NewSeed.Clear();
            Show(updated);
            AccountChanged = true;
            ShowFeedback("已更换账号种子。请把新指纹交给对端重新核对。", true);
        }
        catch (Exception exception)
        {
            ShowFeedback(exception.Message, false);
        }
    }

    private async void ResetSeedClicked(object? sender, RoutedEventArgs args)
    {
        if (store is null || account is null || !canChange || account.IsMachineDefault)
            return;
        if (!await Confirmation.AskAsync(this, "恢复本机默认账号",
                "移除当前自定义种子并恢复到本机默认账号？账号指纹会改变，对端需要重新核对；未备份的自定义种子将无法找回。",
                "恢复本机默认"))
            return;

        try
        {
            AccountStore.Account updated = store.Reset();
            ChangePanel.IsVisible = false;
            NewSeed.Clear();
            Show(updated);
            AccountChanged = true;
            ShowFeedback("已恢复本机默认账号。请把新指纹交给对端重新核对。", true);
        }
        catch (Exception exception)
        {
            ShowFeedback(exception.Message, false);
        }
    }

    private void VerifyClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            verify?.Invoke(VerifyValue.Text ?? "");
            Verified = true;
            Summary.Text = "对端指纹已核对";
            ShowFeedback("已保存对该账号的核对结果。", true);
        }
        catch (Exception exception)
        {
            ShowFeedback(exception.Message, false);
        }
    }

    private void CloseClicked(object? sender, RoutedEventArgs args) => Close();

    private void ShowFeedback(string message, bool success)
    {
        Feedback.Text = message;
        Feedback.Foreground = success ? Brushes.LightGreen : Brushes.LightSalmon;
        Feedback.IsVisible = true;
    }
}
