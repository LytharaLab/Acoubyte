using Acoubyte.Storage;
using Acoubyte.Ui;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Acoubyte;

public sealed partial class MainWindow
{
    private readonly ConversationArchive archive = new(LocalFiles.Root);
    private ConversationArchive.Conversation? selectedConversation;
    private HashSet<string> verifiedAccounts = [];
    private string? liveDraft;
    private bool rebuildingHistory;

    private bool ViewingLiveConversation => state.ConversationId is { } id && selectedConversation?.Id == id;

    private void RefreshHistory(Guid? selected)
    {
        verifiedAccounts = archive.Verified();
        var items = archive.List().Select(record =>
            new ConversationListItem(record, record.Id == state.ConversationId, verifiedAccounts.Contains(record.Peer.Fingerprint))).ToArray();
        var item = items.FirstOrDefault(item => item.Record.Id == selected);
        rebuildingHistory = true;
        try
        {
            History.ItemsSource = items;
            History.SelectedItem = item;
        }
        finally
        {
            rebuildingHistory = false;
        }

        ShowConversation(item?.Record);
    }

    private void HistoryChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!initialized || rebuildingHistory)
            return;
        try
        {
            ShowConversation(History.SelectedItem is ConversationListItem item ? archive.Find(item.Record.Id) : null);
        }
        catch (Exception exception)
        {
            History.SelectedItem = null;
            ShowConversation(null);
            ShowError(exception.Message);
        }
    }

    private void NewConversationClicked(object? sender, RoutedEventArgs args)
    {
        if (!state.Busy && !closing)
            History.SelectedItem = null;
    }

    private void ShowConversation(ConversationArchive.Conversation? record)
    {
        bool wasLive = ViewingLiveConversation;
        selectedConversation = record;
        if (wasLive && !ViewingLiveConversation)
        {
            liveDraft = Composer.Text;
            Composer.Clear();
        }
        else if (!wasLive && ViewingLiveConversation)
        {
            Composer.Text = liveDraft;
        }

        byId.Clear();
        conversation.Clear();
        if (record is not null)
        {
            foreach (ConversationArchive.Message message in archive.Messages(record.Id))
                AddMessage(record.Id, message);
            ScrollToLast();
        }

        UpdateUi();
    }

    private void ShowMessage(Guid conversationId, Guid messageId)
    {
        if (selectedConversation?.Id != conversationId || closing)
            return;
        try
        {
            if (archive.Messages(conversationId).Find(item => item.Id == messageId) is { } message)
            {
                if (byId.TryGetValue(messageId, out ChatEntry? entry))
                    entry.Update(message.Status(ViewingLiveConversation));
                else
                {
                    AddMessage(conversationId, message);
                    ScrollToLast();
                }
            }

            UpdateHistoryUi(!operating && !closing);
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private void AddMessage(Guid id, ConversationArchive.Message message)
    {
        if (archive.Read(id, message) is not { } body)
            return;
        var entry = new ChatEntry(body, message.Status(ViewingLiveConversation), message.Timestamp);
        byId.Add(message.Id, entry);
        conversation.Add(entry);
    }

    private void ScrollToLast()
    {
        if (conversation.LastOrDefault() is { } entry)
            Dispatcher.UIThread.Post(() =>
            {
                if (byId.ContainsKey(entry.Message.Id))
                    Conversation.ScrollIntoView(entry);
            }, DispatcherPriority.Background);
    }

    private async void PeerAccountClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (selectedConversation is not { } record)
            return;
        var dialog = new AccountWindow(record.Peer, verifiedAccounts.Contains(record.Peer.Fingerprint),
            expected => archive.Verify(record.Id, expected));
        await dialog.ShowDialog(this);
        if (dialog.Verified)
            RefreshHistory(selectedConversation?.Id);
    });

    private async void ClearConversationClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (selectedConversation is not { } record)
            return;
        if (await Confirmation.AskAsync(this, "清空对话",
            "永久删除本机当前会话里的全部文本。会话记录、对端账号和签名仍会保留。", "清空对话"))
        {
            try
            {
                archive.Clear(record.Id);
            }
            finally
            {
                RefreshHistory(selectedConversation?.Id);
            }
        }
    });

    private void UpdateHistoryUi(bool available)
    {
        bool live = ViewingLiveConversation;
        NewConversationButton.IsEnabled = available && !state.Busy && selectedConversation is not null;
        PeerAccountButton.IsEnabled = available && selectedConversation is not null;
        ClearButton.IsEnabled = available && selectedConversation is not null;
        EmptyChat.IsVisible = conversation.Count == 0;
        EmptyText.Text = live ? "通道已接通，可以发送消息" : selectedConversation is not null
            ? "这条会话没有本机消息" : "选择历史会话或建立音频连接";
        QueueLabel.Text = live && state.Queued > 0 ? $"待确认 {state.Queued} 条" : "";
        if (selectedConversation is { } record)
        {
            string fingerprint = record.Peer.Fingerprint;
            string trust = verifiedAccounts.Contains(fingerprint) ? "指纹已核对" : "签名有效 · 指纹待核对";
            ConversationCaption.Text = $"{fingerprint[..12]}  ·  {trust}";
            ToolTip.SetTip(ConversationCaption, fingerprint);
        }
        else
        {
            ConversationCaption.Text = "尚未选择会话";
            ToolTip.SetTip(ConversationCaption, null);
        }
    }
}
