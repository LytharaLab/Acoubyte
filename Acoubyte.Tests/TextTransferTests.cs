using Acoubyte.Protocol;
using Xunit;

namespace Acoubyte.Tests;

public sealed class TextTransferTests
{
    [Fact]
    public async Task CancelWaitsForInflightAcknowledgmentAndDiscardsPartialUtf8BeforeNextMessage()
    {
        using var sendStore = new MessageStore();
        using var receiveStore = new MessageStore();
        using var sender = new TextTransfer(sendStore) { SupportsCancellation = true };
        using var receiver = new TextTransfer(receiveStore) { SupportsCancellation = true };
        var first = await sendStore.FromTextAsync("部分消息");
        var next = await sendStore.FromTextAsync("下一条");
        var cancelled = new List<Guid>();
        var arrived = new List<MessageStore.TextMessage>();
        sender.Cancelled += message => cancelled.Add(message.Id);
        receiver.Arrived += arrived.Add;
        sender.Enqueue(first);
        sender.Enqueue(next);

        byte[] inFlight = sender.Next(2);
        Assert.Equal(0, sender.SendProgress!.Value.ConfirmedBytes);
        Assert.Equal(2, receiver.Accept(inFlight));
        Assert.Equal(0, receiver.Accept(inFlight));
        Assert.True(sender.Cancel(first.Id));
        Assert.Same(inFlight, sender.Next(2));
        Assert.Equal(0, sender.Confirm(0));
        Assert.Equal(2, sender.Confirm(receiver.Acknowledgment));
        Assert.Equal(MessageSendState.Cancelling, sender.SendProgress!.Value.State);
        Assert.Equal(2, sender.SendProgress.Value.ConfirmedBytes);
        Assert.True(receiver.IncomingIncomplete);

        byte[] abort = sender.Next(2);
        Assert.Equal(0, receiver.Accept(abort));
        Assert.Equal(0, receiver.Accept(abort));
        Assert.False(receiver.IncomingIncomplete);
        Assert.Empty(arrived);
        Assert.Equal(0, sender.Confirm(receiver.Acknowledgment));
        Assert.Equal(first.Id, Assert.Single(cancelled));
        Assert.Equal(next.Id, sender.SendProgress!.Value.MessageId);
        Assert.Equal(0, sender.SendProgress.Value.ConfirmedBytes);

        Assert.Equal(next.ByteCount, receiver.Accept(sender.Next(100)));
        Assert.False(sender.Cancel(next.Id));
        sender.Confirm(receiver.Acknowledgment);
        Assert.Equal(next.Preview, Assert.Single(arrived).Preview);
        Assert.Equal(new MessageSendProgress(next.Id, next.ByteCount, next.ByteCount, MessageSendState.Delivered, false),
            sender.SendProgress);
    }

    [Fact]
    public async Task LegacyPeersOnlyPermitStoppingBeforeTheFirstChunk()
    {
        using var store = new MessageStore();
        using var sender = new TextTransfer(store);
        var first = await store.FromTextAsync("待发送");
        sender.Enqueue(first);
        Assert.True(sender.Cancel(first.Id));
        Assert.Empty(sender.Next(2));
        Assert.Equal(MessageSendState.Cancelled, sender.SendProgress!.Value.State);

        var next = await store.FromTextAsync("已开始");
        sender.Enqueue(next);
        sender.Next(2);
        Assert.False(sender.Cancel(next.Id));
        Assert.False(sender.SendProgress!.Value.CanCancel);
    }
}
