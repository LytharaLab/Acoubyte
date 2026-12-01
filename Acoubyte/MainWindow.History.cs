using Acoubyte.Protocol;
using Acoubyte.Storage;
using Acoubyte.Ui;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Acoubyte;

public sealed partial class MainWindow
{
    private const int HistoryPageSize = 40;
    private const int MessagePageSize = 40;
    private readonly ConversationArchive archive = new(LocalFiles.Root);
    private readonly List<ConversationArchive.Message> messagePage = [];
    private ConversationArchive.Conversation? selectedConversation;
    private HashSet<string> verifiedAccounts = [];
    private string? liveDraft;
    private int historyPage;
    private int messageRequest;
    private bool hasMoreConversations;
    private bool hasOlderMessages;
    private bool followingLatest = true;
    private bool loadingMessages;
    private bool messagesChangedWhileLoading;
    private bool rebuildingHistory;
    private CancellationTokenSource? messageLoad;

    private bool ViewingLiveConversation => state.ConversationId is { } id && selectedConversation?.Id == id;

    private bool ViewingArchive => HistoryMode.SelectedIndex == 1;

    private string? SelectedAccount => (AccountFilter.SelectedItem as AccountChoice)?.Fingerprint;

    private void RefreshHistory(Guid? selected, bool resetFilters = false)
    {
        verifiedAccounts = archive.Verified();
        string? fingerprint = resetFilters ? null : SelectedAccount;
        rebuildingHistory = true;
        try
        {
            if (resetFilters)
            {
                HistoryMode.SelectedIndex = 0;
                historyPage = 0;
            }

            var accounts = archive.Accounts(ViewingArchive).Select(account =>
                new AccountChoice(account.Fingerprint, account.Count, verifiedAccounts.Contains(account.Fingerprint))).ToList();
            accounts.Insert(0, new AccountChoice(null, 0, false));
            AccountFilter.ItemsSource = accounts;
            var filter = accounts.Find(item => item.Fingerprint == fingerprint);
            if (filter is null)
                historyPage = 0;
            AccountFilter.SelectedItem = filter ?? accounts[0];
            var page = archive.List(ViewingArchive, SelectedAccount, historyPage * HistoryPageSize, HistoryPageSize);
            if (historyPage > 0 && page.Items.Count == 0)
            {
                historyPage = 0;
                page = archive.List(ViewingArchive, SelectedAccount, limit: HistoryPageSize);
            }

            hasMoreConversations = page.HasMore;
            var items = page.Items.Select(record =>
                new ConversationListItem(record, record.Id == state.ConversationId, verifiedAccounts.Contains(record.Fingerprint))).ToArray();
            History.ItemsSource = items;
            History.SelectedItem = items.FirstOrDefault(item => item.Record.Id == selected);
            ShowConversation(History.SelectedItem is ConversationListItem item ? archive.Find(item.Record.Id) : null);
        }
        finally
        {
            rebuildingHistory = false;
        }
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
            ShowError(exception.Message);
        }
    }

    private void HistoryFilterChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!initialized || rebuildingHistory || operating || closing)
            return;
        historyPage = 0;
        TryRefreshHistory(null);
    }

    private void PreviousHistoryClicked(object? sender, RoutedEventArgs args)
    {
        historyPage--;
        TryRefreshHistory(null);
    }

    private void NextHistoryClicked(object? sender, RoutedEventArgs args)
    {
        historyPage++;
        TryRefreshHistory(null);
    }

    private void TryRefreshHistory(Guid? id, bool resetFilters = false)
    {
        try
        {
            RefreshHistory(id, resetFilters);
        }
        catch (Exception exception)
        {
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

        ++messageRequest;
        messageLoad?.Cancel();
        messageLoad = null;
        loadingMessages = false;
        followingLatest = true;
        hasOlderMessages = false;
        messagePage.Clear();
        byId.Clear();
        conversation.Clear();
        if (record is not null && !closing)
            _ = LoadMessagesAsync();
        UpdateUi();
    }

    private async void OlderMessagesClicked(object? sender, RoutedEventArgs args) =>
        await LoadMessagesAsync(messagePage.FirstOrDefault());

    private async void NewerMessagesClicked(object? sender, RoutedEventArgs args) =>
        await LoadMessagesAsync(messagePage.LastOrDefault(), newer: true);

    private async void LatestMessagesClicked(object? sender, RoutedEventArgs args) => await LoadMessagesAsync();

    private async Task LoadMessagesAsync(ConversationArchive.Message? boundary = null, bool newer = false)
    {
        if (selectedConversation is not { } record || loadingMessages || closing)
            return;
        int request = ++messageRequest;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        messageLoad = cancellation;
        CancellationToken token = cancellation.Token;
        loadingMessages = true;
        messagesChangedWhileLoading = false;
        UpdateHistoryUi(!operating);
        bool refresh = false;
        try
        {
            var (page, previews) = await Task.Run(() =>
            {
                var page = archive.Messages(record.Id, boundary, newer, MessagePageSize);
                var previews = new MessageStore.TextMessage?[page.Items.Count];
                for (int i = 0; i < previews.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    previews[i] = archive.Read(page.Items[i]);
                }

                return (page, previews);
            }, token);
            if (request != messageRequest || closing)
                return;

            if (page.Items.Count == 0 && boundary is not null)
            {
                if (newer)
                    followingLatest = true;
                else
                    hasOlderMessages = false;
                return;
            }

            messagePage.Clear();
            messagePage.AddRange(page.Items);
            conversation.Clear();
            byId.Clear();
            for (int i = 0; i < page.Items.Count; i++)
                AddMessage(page.Items[i], previews[i]);

            hasOlderMessages = newer || page.HasMore;
            followingLatest = boundary is null || (newer && !page.HasMore);
            refresh = followingLatest && messagesChangedWhileLoading;
            ScrollMessages(toBottom: !newer);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (request == messageRequest && !closing)
                ShowError(exception.Message);
        }
        finally
        {
            if (request == messageRequest)
            {
                messageLoad = null;
                loadingMessages = false;
                UpdateHistoryUi(!operating && !closing);
            }
        }

        if (refresh && request == messageRequest)
            await LoadMessagesAsync();
    }

    private void ShowMessage(Guid conversationId, Guid messageId)
    {
        if (selectedConversation?.Id != conversationId || closing)
            return;
        if (loadingMessages)
        {
            messagesChangedWhileLoading = true;
            return;
        }

        try
        {
            if (archive.FindMessage(conversationId, messageId) is not { } message)
                return;
            if (byId.TryGetValue(message.Sequence, out ChatEntry? entry))
            {
                entry.Update(message.Status(ViewingLiveConversation));
                return;
            }

            if (!followingLatest)
                return;
            if (messagePage.LastOrDefault() is { } last && message.Timestamp < last.Timestamp)
            {
                _ = LoadMessagesAsync();
                return;
            }

            bool atBottom = Conversation.Scroll is not { } scroll
                || scroll.Extent.Height - scroll.Offset.Y - scroll.Viewport.Height <= 24;
            messagePage.Add(message);
            AddMessage(message, archive.Read(message));
            if (messagePage.Count > MessagePageSize)
            {
                if (byId.Remove(messagePage[0].Sequence, out ChatEntry? removed))
                    conversation.Remove(removed);
                messagePage.RemoveAt(0);
                hasOlderMessages = true;
            }

            if (atBottom || message.Outgoing)
                ScrollMessages(toBottom: true);
            UpdateHistoryUi(!operating);
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private void AddMessage(ConversationArchive.Message message, MessageStore.TextMessage? body)
    {
        if (body is null)
            return;
        var entry = new ChatEntry(body, message.Status(ViewingLiveConversation), message.Timestamp);
        byId.Add(message.Sequence, entry);
        conversation.Add(entry);
    }

    private void ScrollMessages(bool toBottom)
    {
        int request = messageRequest;
        Dispatcher.UIThread.Post(() =>
        {
            if (request != messageRequest || closing || conversation.Count == 0)
                return;

            Conversation.ScrollIntoView(toBottom ? conversation.Count - 1 : 0);
            if (Conversation.Scroll is ScrollViewer scroll)
            {
                if (toBottom)
                    scroll.ScrollToEnd();
                else
                    scroll.ScrollToHome();
            }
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

    private async void ArchiveConversationClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (selectedConversation is not { } record || ViewingLiveConversation)
            return;
        await ChangeHistoryAsync(() => archive.SetArchived(record.Id, !record.Archived), null);
    });

    private async void MergeConversationsClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (selectedConversation is not { } record || ViewingLiveConversation)
            return;
        int count = archive.MergeCount(record.Id, record.Peer.Fingerprint);
        if (count == 0)
        {
            ShowError("没有其他同账号会话可以合并。");
            return;
        }

        if (await Confirmation.AskAsync(this, "合并同账号会话",
            $"将同一对端账号的其他 {count} 条会话合并到当前会话，包括已归档的记录。消息按原时间排列，当前会话的归档状态保留。合并后无法拆分。",
            "合并会话"))
            await ChangeHistoryAsync(() => archive.Merge(record.Id, count), record.Id);
    });

    private async void DeleteConversationClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (selectedConversation is not { Archived: true } record || ViewingLiveConversation)
            return;
        if (await Confirmation.AskAsync(this, "永久删除会话",
            "永久删除此归档会话及其本机消息和签名记录。已保存的对端账号核对状态会保留。", "永久删除"))
            await ChangeHistoryAsync(() => archive.Delete(record.Id), null);
    });

    private async void ClearConversationClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (selectedConversation is not { } record)
            return;
        if (await Confirmation.AskAsync(this, "清空对话",
            "永久删除本机当前会话里的全部文本和附件。会话记录、对端账号和签名仍会保留。", "清空对话"))
            await ChangeHistoryAsync(() => archive.Clear(record.Id), record.Id);
    });

    private async Task ChangeHistoryAsync(Action change, Guid? keepSelected)
    {
        Guid? before = selectedConversation?.Id;
        try
        {
            await Task.Run(change);
        }
        finally
        {
            TryRefreshHistory(selectedConversation?.Id == before ? keepSelected : selectedConversation?.Id);
        }
    }

    private async void CancelSendClicked(object? sender, RoutedEventArgs args) => await OperateAsync(async () =>
    {
        if (ViewingLiveConversation && state.SendProgress is { CanCancel: true } progress && link is { } current)
            await current.CancelSendAsync(progress.MessageId);
    });

    private void UpdateHistoryUi(bool available)
    {
        bool live = ViewingLiveConversation;
        bool selected = selectedConversation is not null;
        bool canManage = available && selected && !live;
        History.IsEnabled = available;
        HistoryMode.IsEnabled = available;
        AccountFilter.IsEnabled = available;
        HistoryPager.IsVisible = historyPage > 0 || hasMoreConversations;
        HistoryPageNumber.Text = (historyPage + 1).ToString();
        PreviousHistoryButton.IsEnabled = available && historyPage > 0;
        NextHistoryButton.IsEnabled = available && hasMoreConversations;
        NewConversationButton.IsEnabled = available && !state.Busy && selected;
        PeerAccountButton.IsEnabled = available && selected;
        ArchiveButton.IsEnabled = canManage;
        ArchiveButton.Content = selectedConversation?.Archived == true ? "取消归档" : "归档";
        ManageConversationButton.IsEnabled = available && selected;
        MergeButton.IsEnabled = canManage;
        ClearButton.IsEnabled = available && selected;
        DeleteButton.IsVisible = selectedConversation?.Archived == true;
        DeleteButton.IsEnabled = canManage;
        OlderMessagesButton.IsVisible = hasOlderMessages;
        OlderMessagesButton.IsEnabled = available && !loadingMessages;
        NewerMessagesPanel.IsVisible = !followingLatest;
        NewerMessagesPanel.IsEnabled = available && !loadingMessages;
        EmptyChat.IsVisible = conversation.Count == 0;
        EmptyText.Text = loadingMessages ? "正在加载消息…" : live ? "通道已接通，可以发送消息" : selected
            ? "这条会话没有本机消息" : "选择历史会话或建立音频连接";
        UpdateSendProgress(state, live, available);
        if (selectedConversation is { } record)
        {
            string fingerprint = record.Peer.Fingerprint;
            string trust = verifiedAccounts.Contains(fingerprint) ? "指纹已核对" : "签名有效 · 指纹待核对";
            ConversationCaption.Text = $"{fingerprint[..12]}  ·  {trust}";
            ToolTip.SetTip(ConversationCaption, fingerprint);
        }
        else
        {
            ConversationCaption.Text = ViewingArchive ? "尚未选择归档会话" : "尚未选择会话";
            ToolTip.SetTip(ConversationCaption, null);
        }
    }

    private void UpdateSendProgress(LinkStatus snapshot, bool live, bool available)
    {
        SendProgressPanel.IsVisible = live && snapshot.SendProgress is not null;
        if (!live || snapshot.SendProgress is not { } progress)
            return;
        string label = progress.State switch
        {
            MessageSendState.Cancelling => "正在终止",
            MessageSendState.Cancelled => "已终止",
            MessageSendState.Delivered => "已送达",
            _ => "本次发送",
        };
        SendDetails details = snapshot.SendDetails ?? default;
        SendTransmission? current = details.Timing?.Transmission;
        double played = current?.PlayedBytes ?? 0;
        double sent = Math.Min(progress.TotalBytes, progress.ConfirmedBytes + played);
        double percent = progress.State == MessageSendState.Delivered ? 100 : progress.TotalBytes == 0
            ? 0 : Math.Min(99.9, 100d * sent / progress.TotalBytes);
        SendProgressBar.Value = percent;
        string content = details.FileName ?? "文本";
        SendProgressText.Text = $"{label} · {percent:0.0}% · {content}";
        ToolTip.SetTip(SendProgressText, details.FileName);
        SendBytes.Text = $"已发出约 {Math.Floor(sent):N0} / {progress.TotalBytes:N0} B · 对端已确认 {progress.ConfirmedBytes:N0} B";
        QueueLabel.Text = snapshot.Queued > 1 ? $"另有 {snapshot.Queued - 1} 条排队" : "";
        bool sending = progress.State is MessageSendState.Sending or MessageSendState.Cancelling;
        SendChunk.Text = DescribeChunk(progress, details, current, (int)Math.Floor(played), sending);
        long now = link?.ElapsedMilliseconds ?? 0;
        SendRemaining.Text = progress.State != MessageSendState.Sending ? ""
            : details.Timing?.EstimateMilliseconds(now) is { } remaining ? $"预计剩余 {FormatDuration(remaining)}"
            : current?.Playback.FinishedAt is >= 0 and var finished ? $"已等待确认 {FormatDuration(now - finished)}" : "";
        CancelSendButton.IsVisible = sending;
        CancelSendButton.IsEnabled = available && progress.CanCancel;
    }

    private static string DescribeChunk(MessageSendProgress progress, SendDetails details, SendTransmission? current, int played, bool sending)
    {
        if (!sending)
            return $"已确认 {details.ConfirmedChunks:N0} 块";
        if (details.Chunk is not { } chunk || current is null)
            return progress.State == MessageSendState.Cancelling ? "等待发送终止指令"
                : $"等待发送第 {details.ConfirmedChunks + 1:N0} 块 · 已确认 {details.ConfirmedChunks:N0} 块";

        bool awaiting = current.Playback.FinishedAt >= 0;
        if (chunk.Termination)
            return awaiting ? "等待对端确认终止" : "正在发送终止指令";
        string stage = awaiting ? "等待对端确认" : current.Retrying ? "正在重传" : "正在传输";
        string bytes = chunk.DataBytes == 0 ? "文件信息" : $"{played:N0} / {chunk.DataBytes:N0} B";
        return $"{stage} · 第 {chunk.Number:N0} 块 · {bytes} · 已确认 {details.ConfirmedChunks:N0} 块";
    }

    private static string FormatDuration(double milliseconds)
    {
        long seconds = Math.Max(1, (long)Math.Ceiling(milliseconds / 1000));
        return seconds switch
        {
            < 60 => $"{seconds} 秒",
            < 3600 => $"{seconds / 60} 分 {seconds % 60:00} 秒",
            < 86400 => $"{seconds / 3600} 小时 {seconds / 60 % 60:00} 分",
            _ => $"{seconds / 86400} 天 {seconds / 3600 % 24:00} 小时",
        };
    }

    private sealed record AccountChoice(string? Fingerprint, int Count, bool Verified)
    {
        public override string ToString() => Fingerprint is null ? "全部账号" : $"{Fingerprint[..12]}{(Verified ? " ✓" : "")} ({Count})";
    }
}
