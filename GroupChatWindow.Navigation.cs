using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AIMaster;

public partial class GroupChatWindow
{
    private const double WideLayoutWidth = 1060;
    private static readonly GridLength RoomsWidth = new(218);
    private static readonly GridLength MembersWidth = new(255);
    private bool _roomsRequested = true;
    private bool? _membersRequested;
    private bool _wideLayout = true;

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
