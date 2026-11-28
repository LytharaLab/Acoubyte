using System.ComponentModel;
using Acoubyte.Protocol;
using Avalonia.Layout;
using Avalonia.Media;

namespace Acoubyte.Ui;

public sealed class ChatEntry(MessageStore.TextMessage message, string delivery, DateTimeOffset timestamp) : INotifyPropertyChanged
{
    private static readonly IBrush Outgoing = new SolidColorBrush(Color.Parse("#173831"));
    private static readonly IBrush Incoming = new SolidColorBrush(Color.Parse("#1A2A3A"));
    private static readonly IBrush OutgoingEdge = new SolidColorBrush(Color.Parse("#2D5C51"));
    private static readonly IBrush IncomingEdge = new SolidColorBrush(Color.Parse("#374E65"));
    private readonly string time = timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    private string delivery = delivery;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MessageStore.TextMessage Message { get; } = message;

    public string Preview => Message.FileName ?? Message.Preview;

    public bool Truncated => Message.Truncated;

    public bool CanCopy => Message.FileName is null && !Message.Truncated;

    public string SaveCaption => Message.FileName is null ? "保存全文" : "保存文件";

    public string Metadata => $"{(Message.Outgoing ? "我" : "对端")}  ·  {time}  ·  {delivery}  ·  {Message.ByteCount:N0} B";

    public HorizontalAlignment Alignment => Message.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;

    public IBrush Fill => Message.Outgoing ? Outgoing : Incoming;

    public IBrush Edge => Message.Outgoing ? OutgoingEdge : IncomingEdge;

    public void Update(string state)
    {
        delivery = state;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Metadata)));
    }
}
