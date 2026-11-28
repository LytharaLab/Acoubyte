using Acoubyte.Protocol;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Acoubyte.Ui;

internal sealed partial class AccountWindow : Window
{
    private readonly Action<string>? verify;

    public AccountWindow(string fingerprint, string publicKey)
    {
        InitializeComponent();
        Title = "本机账号";
        Summary.Text = "本机签名账号";
        FingerprintValue.Text = fingerprint;
        PublicKeyValue.Text = publicKey;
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
