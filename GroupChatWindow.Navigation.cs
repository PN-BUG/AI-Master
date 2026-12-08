using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AIMaster.Services;

namespace AIMaster;

public partial class GroupChatWindow
{
    private const double WideLayoutWidth = 1060;
    private static readonly GridLength RoomsWidth = new(196);
    private static readonly GridLength MembersWidth = new(240);
    private bool _roomsRequested = true;
    private bool? _membersRequested;
    private bool _wideLayout = true;
    private bool _updatingConversations;

    private void ChatLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (AgentEditorCard is null) return;
        _wideLayout = e.NewSize.Width >= WideLayoutWidth;
        AgentEditorCard.MaxHeight = Math.Max(300, e.NewSize.Height - 50);
        UpdateRails();
    }

    private void UpdateRails()
    {
        var showMembers = _membersRequested ?? _wideLayout;
        var showRooms = _roomsRequested && (_wideLayout || !showMembers);
        RoomRailColumn.Width = showRooms ? RoomsWidth : new GridLength(0);
        MemberRailColumn.Width = showMembers ? MembersWidth : new GridLength(0);
        RoomRail.Visibility = showRooms ? Visibility.Visible : Visibility.Collapsed;
        MemberRail.Visibility = showMembers ? Visibility.Visible : Visibility.Collapsed;
        RoomRailButton.Tag = showRooms ? "Selected" : null;
        MemberRailButton.Tag = showMembers ? "Selected" : null;
    }

    private void ToggleRooms_Click(object sender, RoutedEventArgs e)
    {
        if (RoomRail.Visibility == Visibility.Visible)
        {
            _roomsRequested = false;
            UpdateRails();
            return;
        }
        RevealRooms();
    }

    private void RevealRooms()
    {
        _roomsRequested = true;
        if (!_wideLayout) _membersRequested = null;
        UpdateRails();
        if (RoomBox.SelectedItem is { } selected) RoomBox.ScrollIntoView(selected);
        RoomBox.Focus();
    }

    private void ToggleMembers_Click(object sender, RoutedEventArgs e)
    {
        _membersRequested = MemberRail.Visibility != Visibility.Visible ? true : _wideLayout ? false : null;
        UpdateRails();
        if (_membersRequested == true) MemberList.Focus();
    }

    private void OpenNewRoom_Click(object sender, RoutedEventArgs e) => OpenNewRoom();

    private void OpenNewRoom()
    {
        if (!NewRoomButton.IsEnabled) return;
        RevealRooms();
        NewRoomForm.Visibility = Visibility.Visible;
        SetInlineNotice(NewRoomNotice, null);
        NewRoomBox.Focus();
        NewRoomBox.SelectAll();
    }

    private void CancelNewRoom_Click(object sender, RoutedEventArgs e) => CloseNewRoom(restoreFocus: true);

    private void CloseNewRoom(bool restoreFocus = false)
    {
        if (_creatingRoom && restoreFocus) return;
        NewRoomForm.Visibility = Visibility.Collapsed;
        NewRoomBox.Clear();
        SetInlineNotice(NewRoomNotice, null);
        if (restoreFocus) NewRoomButton.Focus();
    }

    private void NewRoomBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (NewRoomNotice is not null) SetInlineNotice(NewRoomNotice, null);
        UpdateRoomCreationActions();
    }

    private void UpdateRoomCreationActions()
    {
        if (CreateRoomButton is null) return;
        NewRoomButton.IsEnabled = RoomBox.IsEnabled;
        NewRoomForm.IsEnabled = !_creatingRoom;
        CreateRoomButton.IsEnabled = RoomBox.IsEnabled && !string.IsNullOrWhiteSpace(NewRoomBox.Text);
    }

    private void SetRoomView(bool collaboration)
    {
        ConversationTab.Tag = collaboration ? null : "Selected";
        CollaborationButton.Tag = collaboration ? "Selected" : null;
        ConversationTimeline.Visibility = collaboration ? Visibility.Collapsed : Visibility.Visible;
        ComposerSurface.Visibility = ConversationTimeline.Visibility;
        SearchButton.Visibility = ConversationTimeline.Visibility;
        if (collaboration)
        {
            CloseSearch(restoreFocus: false);
            CloseConnectionSettings(restoreFocus: false);
            MentionPopup.IsOpen = false;
        }
        else if (ShouldFollowLatest && MessageList.Items.Count > 0)
        {
            ScrollToLatest();
        }
    }

    private void ShowConversation_Click(object sender, RoutedEventArgs e)
    {
        CloseCollaborationPanel();
        InputBox.Focus();
    }

    private void UpdateNewConversationAction()
    {
        var room = _joined ? _client as LocalChatRoom : null;
        NewConversationButton.Visibility = ConversationBox.Visibility = room is null ? Visibility.Collapsed : Visibility.Visible;
        var busy = room is not null && RoomProjectIsBusy(room);
        ConversationBox.IsEnabled = NewConversationButton.IsEnabled =
            _ready && !_sending && !_connecting && !_creatingRoom && room is not null && !busy;
        NewConversationButton.ToolTip = busy ? "等当前回复或协作结束后再切换对话。"
            : "开始独立的对话，之后仍可切回原有对话。";
        var options = room?.Store.Conversations(room.Id) ?? [];
        QuoteConversationButton.Visibility = options.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        QuoteConversationButton.IsEnabled = ConversationBox.IsEnabled;
        if (room is null) return;
        _updatingConversations = true;
        try
        {
            if (!ConversationBox.Items.OfType<LocalChatStore.ConversationInfo>().SequenceEqual(options))
                ConversationBox.ItemsSource = options;
            ConversationBox.SelectedValue = _conversationId;
        }
        finally { _updatingConversations = false; }
    }

    private void NewConversation_Click(object sender, RoutedEventArgs e)
    {
        if (!NewConversationButton.IsEnabled || _client is not LocalChatRoom room || RoomProjectIsBusy(room)) return;
        try
        {
            var marker = room.Store.StartConversation(room.Id);
            AppendMessage(marker, countUnread: false);
            ShowConversation(marker.ConversationId);
            ShowNotice(room.Store.Agents(room.Id).Any(agent => agent.Enabled && agent.Provider == WorkBuddyRoomConnector.Provider)
                ? "已开始新对话。WorkBuddy 仍可能使用其客户端中的历史。"
                : "已开始新对话，后续回复从这里开始读取聊天上下文。");
            InputBox.Focus();
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            ShowNotice($"无法开始新对话：{ex.Message}");
        }
    }

    private void Conversation_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingConversations || !ConversationBox.IsEnabled || _client is not LocalChatRoom room ||
            ConversationBox.SelectedValue is not long selected || selected == _conversationId || RoomProjectIsBusy(room)) return;
        try
        {
            room.Store.SelectConversation(room.Id, selected);
            ShowConversation(selected);
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            UpdateNewConversationAction();
            ShowNotice($"无法切换对话：{ex.Message}");
        }
    }

    private void ShowConversation(long id)
    {
        if (_profile is { } profile) SwitchDraft(profile, id);
        CloseCollaborationPanel();
        CloseConnectionSettings(restoreFocus: false);
        CloseSearch(restoreFocus: false);
        _messageView.Refresh();
        _unread = 0;
        ScrollToLatest();
        UpdateActions();
        ShowNotice();
        InputBox.Focus();
    }

    private void QuoteConversation_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom room || !QuoteConversationButton.IsEnabled) return;
        var menu = new ContextMenu { PlacementTarget = QuoteConversationButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var option in room.Store.Conversations(room.Id).Where(option => option.Id != _conversationId))
        {
            var item = new MenuItem { Header = option.Label };
            item.Click += (_, _) => AddConversationQuote(room, option);
            menu.Items.Add(item);
        }
        QuoteConversationButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void AddConversationQuote(LocalChatRoom room, LocalChatStore.ConversationInfo option)
    {
        if (!ReferenceEquals(room, _client) || !QuoteConversationButton.IsEnabled) return;
        var lines = room.Store.ReadConversation(room.Id, long.MaxValue, conversationId: option.Id)
            .Where(message => !string.IsNullOrWhiteSpace(message.Text)).TakeLast(12)
            .Select(message => $"{message.From}：{MessageTextFormat.WithoutQuote(message.Text)}");
        var excerpt = string.Join("\n", lines).ReplaceLineEndings("\n");
        if (excerpt.Length == 0)
        {
            ShowNotice("这段对话还没有可引用的文字。");
            return;
        }
        const int limit = 2400;
        if (excerpt.Length > limit)
        {
            var start = excerpt.Length - limit;
            if (char.IsLowSurrogate(excerpt[start])) start++;
            excerpt = "…\n" + excerpt[start..];
        }
        _draft.Quote = new MessageQuote(option.Label, " · 近期消息", excerpt);
        UpdateActions();
        InputBox.Focus();
    }

    private void CloseConnectionSettings(bool restoreFocus = true)
    {
        if (SettingsPanel.Visibility != Visibility.Visible) return;
        SettingsPanel.Visibility = Visibility.Collapsed;
        SettingsButton.Tag = null;
        SetInlineNotice(SettingsNotice, null);
        if (restoreFocus) SettingsButton.Focus();
    }

    private void SetAgentEditorOpen(bool open)
    {
        AgentPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        foreach (var region in new FrameworkElement[] { RoomRail, MemberRail, ChatContent })
        {
            region.IsHitTestVisible = !open;
            if (open) KeyboardNavigation.SetTabNavigation(region, KeyboardNavigationMode.None);
            else region.ClearValue(KeyboardNavigation.TabNavigationProperty);
        }
        SetInlineNotice(AgentEditorNotice, null);
        if (open)
        {
            MentionPopup.IsOpen = false;
            AgentNameBox.Focus();
        }
    }

    private static void SetInlineNotice(TextBlock target, string? text)
    {
        target.Text = text ?? string.Empty;
        target.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }
}
