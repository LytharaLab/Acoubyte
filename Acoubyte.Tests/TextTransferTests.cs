using Acoubyte.Protocol;
using Xunit;

namespace Acoubyte.Tests;

public sealed class TextTransferTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1027)]
    public async Task AttachmentsPreserveRawBytesAndExcludeTheFragmentedNameFromProgress(int length)
    {
        using var sendStore = new MessageStore();
        using var receiveStore = new MessageStore();
        using var sender = new TextTransfer(sendStore) { SupportsFiles = true };
        using var receiver = new TextTransfer(receiveStore) { SupportsFiles = true };
        byte[] bytes = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        using var source = new MemoryStream(bytes);
        string name = string.Concat(Enumerable.Repeat("原始文件🌊", 18));
        var file = await sendStore.FromAttachmentAsync(source, name);
        var received = new List<MessageStore.TextMessage>();
        receiver.Arrived += received.Add;
        sender.Enqueue(file);

        while (sender.Queued != 0)
        {
            byte[] chunk = sender.Next(17);
            int accepted = receiver.Accept(chunk);
            Assert.Same(chunk, sender.Next(17));
            Assert.Equal(0, receiver.Accept(chunk));
            Assert.Equal(accepted, sender.Confirm(receiver.Acknowledgment));
        }

        var result = Assert.Single(received);
        Assert.Equal(name, result.FileName);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(result.Path));
        Assert.Equal(new MessageSendProgress(file.Id, length, length, MessageSendState.Delivered, false), sender.SendProgress);
    }

    [Fact]
    public async Task CancellingAFileRemovesThePartialSpoolAndKeepsNextMessageIntact()
    {
        using var sendStore = new MessageStore();
        using var receiveStore = new MessageStore();
        using var sender = new TextTransfer(sendStore) { SupportsFiles = true, SupportsCancellation = true };
        using var receiver = new TextTransfer(receiveStore) { SupportsFiles = true, SupportsCancellation = true };
        using var source = new MemoryStream(new byte[1024]);
        var file = await sendStore.FromAttachmentAsync(source, "binary.dat");
        var next = await sendStore.FromTextAsync("下一条");
        var received = new List<MessageStore.TextMessage>();
        receiver.Arrived += received.Add;
        sender.Enqueue(file);
        sender.Enqueue(next);

        Assert.True(receiver.Accept(sender.Next(80)) > 0);
        sender.Confirm(receiver.Acknowledgment);
        Assert.True(sender.Cancel(file.Id));
        receiver.Accept(sender.Next(80));
        sender.Confirm(receiver.Acknowledgment);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(receiveStore.NewPath(Guid.Empty))!));

        receiver.Accept(sender.Next(80));
        sender.Confirm(receiver.Acknowledgment);
        Assert.Equal("下一条", Assert.Single(received).Preview);
    }

    [Theory]
    [InlineData("../escape.bin")]
    [InlineData("file.txt:other")]
    [InlineData("COM¹.txt")]
    public async Task AttachmentNamesCannotBePathsOrDeviceNames(string name)
    {
        using var store = new MessageStore();
        using var source = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.FromAttachmentAsync(source, name));
    }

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
