using Acoubyte.Audio;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Acoubyte.Ui;

internal sealed partial class AudioChannelWindow : Window
{
    public AudioChannelWindow(bool useBridge, string? endpoint, bool inCall)
    {
        InitializeComponent();
        Endpoint.Text = endpoint ?? PcmWebSocket.DefaultEndpoint;
        SwitchNotice.IsVisible = inCall;
        Backend.SelectedIndex = useBridge ? 1 : 0;
    }

    public sealed record Selection(bool UseBridge, string? Endpoint);

    private void BackendChanged(object? sender, SelectionChangedEventArgs args) =>
        BridgeFields.IsVisible = Backend.SelectedIndex == 1;

    private void ApplyClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            bool useBridge = Backend.SelectedIndex == 1;
            Close(new Selection(useBridge, useBridge ? WebSocketDuplex.ParseEndpoint(Endpoint.Text).AbsoluteUri : null));
        }
        catch (ArgumentException exception)
        {
            Feedback.Text = exception.Message;
            Feedback.IsVisible = true;
        }
    }

    private void CancelClicked(object? sender, RoutedEventArgs args) => Close();
}
