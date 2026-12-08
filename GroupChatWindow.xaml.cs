using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AIMaster.Services;

namespace AIMaster;

/// <summary>连接 room_server.py 的桌面聊天室。</summary>
public partial class GroupChatWindow : Window
{
    private static GroupChatWindow? _instance;
    private const string TokenPurpose = "AIMaster.ChatRoom.v1";
    private const string LocalAddress = "local://aimaster";
    private const int QuoteExcerptLimit = 360;
    private static readonly string ChatConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIMaster", "room-chat.json");
    private static readonly LocalChatStore LocalRooms = new(Path.Combine(Path.GetDirectoryName(ChatConfigPath)!, "chat-rooms"));
    private static readonly Regex MentionToken = new(@"(?<![\p{L}\p{N}_@])@([^@\r\n]{0,40})$", RegexOptions.Compiled);

    private readonly ObservableCollection<RoomRow> _rows = new();
    private readonly ObservableCollection<MemberRow> _members = new();
    private readonly HashSet<long> _seen = new();
    private readonly ICollectionView _messageView;
    private readonly Dictionary<(ChatProfile Profile, long Conversation), Draft> _drafts = new();
    private long _conversationId;
    private readonly DispatcherTimer _membersTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly string _configPath;
    private readonly Func<string, string, string, IRoomChatClient> _createClient;
    private readonly LocalChatStore _localRooms;
    private readonly CancellationTokenSource _windowLifetime = new();
    private CancellationTokenSource? _connection;
    private IRoomChatClient? _client;
    private IRoomChatClient? _refreshingClient;
    private ChatProfile? _profile;
    private Draft _draft = new();
    private long _lastId;
    private string _me = "我";
    private string _presence = "available";
    private string _roomId = "main";
    private string _localRoomId = "main";
    private string _localName = "我";
    private ChatProfile? _savedRemote;
    private bool _preferRemote;
    private bool _switchingRooms;
    private bool _joined;
    private bool _sending;
    private bool _ready;
    private bool _connecting;
    private bool _creatingRoom;
    private bool _savingModel;
    private bool _syncingMembers;
    private byte[]? _memberIdentity;
    private bool _sharedTeamSettings;
    private string? _activeTeam;
    private bool _savingTeam;
    private bool _receivedBacklog;
    private bool _followLatest = true;
    private ScrollViewer? _messageScroller;
    private int _unread;
    private string _searchTerm = string.Empty;
    private string? _syncedPresence;
    private DateTime _nextHeartbeat;
    private bool _closed;

    public GroupChatWindow() : this(ChatConfigPath, (url, token, room) => new RoomChatClient(url, token, room), LocalRooms)
    {
    }

    internal GroupChatWindow(string configPath, Func<string, string, string, IRoomChatClient> createClient,
        LocalChatStore? localRooms = null)
    {
        InitializeComponent();
        ApplyTheme((WpfApplication.Current as App)?.ReadSavedTheme());
        InitializeAgentProgress();
        _messageView = CollectionViewSource.GetDefaultView(_rows);
        _messageView.Filter = item => MatchesSearch((RoomRow)item);
        MessageList.ItemsSource = _messageView;
        var memberView = CollectionViewSource.GetDefaultView(_members);
        memberView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(MemberRow.Group)));
        MemberList.ItemsSource = memberView;
        _configPath = configPath;
        _localRooms = localRooms ?? new LocalChatStore(Path.Combine(Path.GetDirectoryName(configPath)!, "chat-rooms"));
        _createClient = createClient;
        DataObject.AddPastingHandler(InputBox, InputBox_Pasting);
        LoadConfig();
        UpdateChatTitle(this, EventArgs.Empty);
        LocalizationService.LanguageChanged += UpdateChatTitle;
        UpdateActions();
        _membersTimer.Tick += async (_, _) => await RefreshMembersAsync();
    }

    private void UpdateChatTitle(object? sender, EventArgs e) =>
        ChatHeading.Text = Title = LocalizationService.L("AI聊天室", "AI Chat Room");

    internal void ApplyTheme(string? theme) => ThemeService.ApplyChat(Resources, theme);

    internal static void ApplySavedTheme(string theme) => _instance?.ApplyTheme(theme);

    public static void ShowOrActivate()
    {
        if (_instance is null)
        {
            _instance = new GroupChatWindow();
            _instance.Closed += (_, _) => _instance = null;
            _instance.Show();
            return;
        }

        if (!_instance.IsVisible) _instance.Show();
        if (_instance.WindowState == WindowState.Minimized) _instance.WindowState = WindowState.Normal;
        _instance.Activate();
    }

    // -- config ----------------------------------------------------------
    private void LoadConfig()
    {
        try
        {
            if (!File.Exists(_configPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_configPath));
            var root = doc.RootElement;
            if (root.TryGetProperty("url", out var url)) UrlBox.Text = url.GetString() ?? UrlBox.Text;
            if (root.TryGetProperty("protectedToken", out var protectedToken))
                TokenBox.Password = LocalSecretProtection.Unprotect(protectedToken.GetString(), TokenPurpose);
            else if (root.TryGetProperty("token", out var token))
                TokenBox.Password = token.GetString() ?? string.Empty;
            if (root.TryGetProperty("protectedMemberIdentity", out var identity) &&
                LocalSecretProtection.Unprotect(identity.GetString(), TokenPurpose + ".Member") is { Length: > 0 } encoded)
            {
                try { _memberIdentity = Convert.FromBase64String(encoded); }
                catch (FormatException) { }
            }
            if (root.TryGetProperty("name", out var name)) NameBox.Text = name.GetString() ?? string.Empty;
            var remoteRoom = root.TryGetProperty("room", out var room) && room.GetString() is { Length: > 0 } roomId
                ? roomId : "main";
            if (root.TryGetProperty("localRoom", out var localRoom) && localRoom.GetString() is { Length: > 0 } localId)
                _localRoomId = localId;
            if (root.TryGetProperty("localName", out var localName) && localName.GetString() is { Length: > 0 } localUser)
                _localName = localUser;
            if (TokenBox.Password.Length > 0)
                _savedRemote = new ChatProfile(UrlBox.Text, TokenBox.Password, NameBox.Text, remoteRoom);
            _preferRemote = _savedRemote is not null && (!root.TryGetProperty("mode", out var mode) || mode.GetString() == "shared");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // A broken config must not block opening the window.
        }
    }

    private void SaveConfig()
    {
        if (_profile is not { } profile) return;
        if (profile.IsLocal)
        {
            _localRoomId = profile.RoomId;
            _localName = profile.Name;
        }
        else _savedRemote = profile;
        try
        {
            var directory = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var payload = JsonSerializer.Serialize(new
            {
                mode = profile.IsLocal ? "local" : "shared",
                url = _savedRemote?.Url ?? "http://127.0.0.1:8800",
                protectedToken = LocalSecretProtection.Protect(_savedRemote?.Token, TokenPurpose),
                protectedMemberIdentity = _memberIdentity is null ? null :
                    LocalSecretProtection.Protect(Convert.ToBase64String(_memberIdentity), TokenPurpose + ".Member"),
                name = _savedRemote?.Name,
                room = _savedRemote?.RoomId,
                localRoom = _localRoomId,
                localName = _localName,
            });
            var temporary = _configPath + ".tmp";
            File.WriteAllText(temporary, payload);
            File.Move(temporary, _configPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // Persisting convenience settings is best effort.
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsPanel.Visibility == Visibility.Visible) { CloseConnectionSettings(); return; }
        CloseCollaborationPanel();
        CloseSearch(restoreFocus: false);
        SettingsPanel.Visibility = Visibility.Visible;
        SettingsButton.Tag = "Selected";
        SetInlineNotice(SettingsNotice, null);
        UrlBox.Focus();
    }

    // -- connection ------------------------------------------------------
    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_preferRemote)
        {
            await ConnectFromSettingsAsync();
            if (_joined || _closed) return;
        }
        await OpenLocalAsync();
        if (_preferRemote && _joined) ShowNotice("之前的共享服务连不上，已打开本机房间。可在设置中重连。");
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var wasLocal = _profile?.IsLocal == true;
        await ConnectFromSettingsAsync();
        if (wasLocal && !_joined && !_closed && _profile?.IsLocal != true)
        {
            var error = RoomStatus.Text;
            await OpenLocalAsync();
            if (_joined) ShowNotice(error + "。已返回本机房间。");
        }
    }

    private void LocalRoom_Click(object sender, RoutedEventArgs e) => _ = OpenLocalAsync();

    private Task OpenLocalAsync() => ConnectAsync(new ChatProfile(LocalAddress, string.Empty, _localName, _localRoomId));

    private Task ConnectFromSettingsAsync()
    {
        var address = UrlBox.Text.Trim();
        var token = TokenBox.Password.Trim();
        var name = NameBox.Text.Trim();
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0
            || uri.Query.Length > 0 || uri.UserInfo.Length > 0
            || !TryReadInviteRoom(uri.Fragment, out var inviteRoom) || token.Length == 0)
        {
            SettingsPanel.Visibility = Visibility.Visible;
            ShowNotice("请输入有效的 HTTP(S) 服务地址和口令。");
            return Task.CompletedTask;
        }

        var url = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        var roomId = inviteRoom ?? (_savedRemote is { } saved && saved.Url.TrimEnd('/') == url ? saved.RoomId : "main");
        return ConnectAsync(new ChatProfile(url, token, name.Length > 0 ? name : "我", roomId), fromInvite: inviteRoom is not null);
    }

    private static bool TryReadInviteRoom(string fragment, out string? room)
    {
        room = null;
        if (fragment.Length == 0) return true;
        if (!fragment.StartsWith("#room=", StringComparison.Ordinal)) return false;
        var id = Uri.UnescapeDataString(fragment[6..]);
        if (id.Length is < 1 or > 128 || id.Any(char.IsControl)) return false;
        room = id;
        return true;
    }

    private async Task ConnectAsync(ChatProfile requested, bool fromInvite = false)
    {
        if (_sending || _connecting || _closed) return;
        StopConnection();
        _connecting = true;
        _followLatest = true;
        _receivedBacklog = false;
        _unread = 0;
        ShowNotice();
        SetStatus("正在连接…", "Warning");
        UpdateActions();
        CloseCollaborationPanel();
        MemberCount.Text = "连接中…";
        RoomTitle.Text = "正在加入房间";

        _rows.Clear();
        _seen.Clear();
        _members.Clear();
        ClearAgentProgress();
        _lastId = 0;
        SetAgentEditorOpen(false);
        TeamSettingsPanel.Visibility = Visibility.Collapsed;
        RoomProjectPanel.Visibility = Visibility.Collapsed;
        var ct = (_connection = new CancellationTokenSource()).Token;
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!requested.IsLocal) setup.CancelAfter(TimeSpan.FromSeconds(8));

        try
        {
            var client = _client = OpenClient(requested);
            var rooms = await client.ListRoomsAsync(setup.Token);
            ct.ThrowIfCancellationRequested();
            if (rooms.Count > 0 && rooms.All(room => room.Id != requested.RoomId))
            {
                if (fromInvite) throw new IOException("邀请链接指向的房间不存在或不可访问");
                client.Dispose();
                requested = requested with { RoomId = rooms[0].Id };
                client = _client = OpenClient(requested);
            }
            SwitchDraft(requested, client is LocalChatRoom local ? local.Store.ActiveConversation(local.Id) : 0);
            if (!await client.JoinAsync(_me, setup.Token)) throw new HttpRequestException("加入房间失败，请检查服务地址和口令");
            await SyncPresenceAsync(client, setup.Token);
            var state = await client.GetStateAsync(setup.Token);
            ct.ThrowIfCancellationRequested();
            if (state is null) throw new HttpRequestException("读取房间状态失败");

            RoomTitle.Text = string.IsNullOrWhiteSpace(state.Room) ? requested.RoomId : state.Room;
            _joined = true;
            SetStatus(requested.IsLocal ? "本机房间" : "已加入共享房间", "Signal");
            ApplyMembers(state);
            UpdateCollaborationBadge();
            ApplyRooms(rooms.Count == 0 ? [new RoomInfo(requested.RoomId, RoomTitle.Text, 0, 0)] : rooms);
            CloseConnectionSettings(restoreFocus: false);
            SaveConfig();
            _membersTimer.Start();
            _ = StreamLoopAsync(client, ct);
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            if (ct.IsCancellationRequested) return;
            StopConnection();
            RoomTitle.Text = "未加入房间";
            MemberCount.Text = "未连接";
            SettingsPanel.Visibility = Visibility.Visible;
            var detail = setup.IsCancellationRequested ? "共享服务响应超时" : ex.Message;
            SetStatus("连接失败：" + detail, "Danger");
            SetInlineNotice(SettingsNotice, detail);
        }
        finally
        {
            _connecting = false;
            UpdateActions();
        }
    }

    private async void CopyInvite_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is not { IsLocal: false } profile || !_joined || _connection is not { } connection) return;
        await CopyChatTextAsync($"{profile.Url}#room={Uri.EscapeDataString(profile.RoomId)}",
            "已复制房间邀请。请将口令另行发给受邀者。", connection.Token);
    }

    private IRoomChatClient OpenClient(ChatProfile profile)
    {
        if (profile.IsLocal) return _localRooms.Open(profile.RoomId);
        var client = _createClient(profile.Url, profile.Token, profile.RoomId);
        if (client is RoomChatClient shared)
        {
            _memberIdentity ??= RandomNumberGenerator.GetBytes(32);
            var origin = new Uri(profile.Url).GetLeftPart(UriPartial.Authority);
            var key = HMACSHA256.HashData(_memberIdentity, System.Text.Encoding.UTF8.GetBytes(origin));
            shared.IdentifyMember(Convert.ToHexString(key));
        }
        return client;
    }

    private void SwitchDraft(ChatProfile profile, long conversation)
    {
        if (_profile == profile && _conversationId == conversation) return;
        _draft.Text = InputBox.Text;
        var key = (profile, conversation);
        if (!_drafts.TryGetValue(key, out var draft))
            _drafts[key] = draft = _profile is null ? _draft : new Draft();
        _draft = draft;
        _profile = profile;
        _conversationId = conversation;
        _roomId = profile.RoomId;
        _me = profile.Name;
        InputBox.Text = _draft.Text;
        InputBox.CaretIndex = InputBox.Text.Length;
        UpdateActions();
    }

    private void ApplyRooms(List<RoomInfo> rooms)
    {
        _switchingRooms = true;
        try
        {
            var items = rooms.Select(room => new RoomNavigationItem(room.Id, room.Name,
                _profile is { } profile && room.Id != _roomId &&
                _drafts.Any(entry => entry.Key.Profile == (profile with { RoomId = room.Id }) &&
                    (!string.IsNullOrWhiteSpace(entry.Value.Text) || entry.Value.Attachments.Count > 0 || entry.Value.Quote is not null))
                    ? Visibility.Visible : Visibility.Collapsed)).ToList();
            RoomBox.ItemsSource = items;
            RoomBox.SelectedItem = items.FirstOrDefault(room => room.Id == _roomId);
            if (RoomBox.SelectedItem is { } selected) RoomBox.ScrollIntoView(selected);
        }
        finally
        {
            _switchingRooms = false;
        }
    }

    private void Room_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_switchingRooms) return;
        if (RoomBox.SelectedItem is not RoomNavigationItem room || room.Id == _roomId) return;
        if (_profile is { } profile) _ = ConnectAsync(profile with { RoomId = room.Id });
    }

    private async void RefreshRooms_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not { } client || _connection is not { } connection) return;
        var ct = connection.Token;
        try
        {
            var rooms = await client.ListRoomsAsync(ct);
            if (ct.IsCancellationRequested) return;
            if (rooms.Count == 0) ShowNotice("无法刷新房间列表，请重试。");
            else ApplyRooms(rooms);
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            if (!ct.IsCancellationRequested) ShowNotice("无法刷新房间列表，请重试。");
        }
    }

    private void CreateRoom_Click(object sender, RoutedEventArgs e) => _ = CreateRoomAsync();

    private void NewRoom_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = CreateRoomAsync();
    }

    private async Task CreateRoomAsync()
    {
        var name = NewRoomBox.Text.Trim();
        if (name.Length == 0)
        {
            SetInlineNotice(NewRoomNotice, "请输入新房间名称。");
            NewRoomBox.Focus();
            return;
        }
        if (!_joined || _creatingRoom || _sending || _connecting || _profile is not { } profile
            || _client is not { } client || _connection is not { } connection) return;

        var ct = connection.Token;
        _creatingRoom = true;
        SetInlineNotice(NewRoomNotice, null);
        UpdateActions();
        try
        {
            var created = await client.CreateRoomAsync(name, ct);
            if (ct.IsCancellationRequested) return;
            if (created is null)
            {
                SetInlineNotice(NewRoomNotice, "新建房间失败，请重试。");
                return;
            }
            CloseNewRoom();
            await ConnectAsync(profile with { RoomId = created.Id });
            if (_joined) InputBox.Focus();
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            if (!ct.IsCancellationRequested) SetInlineNotice(NewRoomNotice, "新建房间失败，请重试。");
        }
        finally
        {
            _creatingRoom = false;
            UpdateActions();
        }
    }

    private async Task RefreshMembersAsync()
    {
        if (_client is not { } client || _connection is not { } connection || _refreshingClient == client) return;
        var ct = connection.Token;
        _refreshingClient = client;
        try
        {
            if (_syncedPresence != _presence || DateTime.UtcNow >= _nextHeartbeat)
                await SyncPresenceAsync(client, ct);
            var state = await client.GetStateAsync(ct);
            if (state is not null && !ct.IsCancellationRequested) ApplyMembers(state);
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            // The stream loop owns reconnect status reporting.
        }
        finally
        {
            if (_refreshingClient == client) _refreshingClient = null;
        }
    }

    private async Task SyncPresenceAsync(IRoomChatClient client, CancellationToken ct)
    {
        var presence = _presence;
        if (await client.SetPresenceAsync(_me, presence, ct) && !ct.IsCancellationRequested)
        {
            _syncedPresence = presence;
            _nextHeartbeat = DateTime.UtcNow.AddSeconds(45);
        }
    }

    private void ApplyMembers(RoomState state)
    {
        var selected = MemberList.SelectedItem as MemberRow;
        var owners = state.Members.Where(m => m.Kind == "human")
            .ToLookup(m => m.Name, StringComparer.OrdinalIgnoreCase);
        _activeTeam = owners[_me].FirstOrDefault()?.Team;
        _sharedTeamSettings = state.CanManageTeam;
        var teams = state.Members.Where(m => m.Owner is not null).Select(m => m.Owner!)
            .Concat(owners.SelectMany(group => group).Where(m => !string.IsNullOrWhiteSpace(m.Team)).Select(m => m.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var providers = _client is LocalChatRoom room
            ? room.Store.Agents(room.Id).ToDictionary(agent => agent.Name, agent => agent.Provider, StringComparer.OrdinalIgnoreCase)
            : null;
        var rows = state.Members.Select(member =>
            {
                var owner = member.Owner ?? (member.Kind == "human" && teams.Contains(member.Name) ? member.Name : null);
                var ownTeam = string.Equals(owner, _me, StringComparison.OrdinalIgnoreCase);
                var title = owner is null ? null : owners[owner].FirstOrDefault()?.Team;
                var group = ownTeam ? (string.IsNullOrWhiteSpace(title) ? "我的团队" : $"我的团队 · {title}")
                    : owner is null ? "其他成员" : string.IsNullOrWhiteSpace(title) ? $"{owner} 的团队" : $"{title} · {owner}";
                return ToMemberRow(member, group, ownTeam ? 0 : owner is null ? 2 : 1,
                    providers?.GetValueOrDefault(member.Name));
            })
            .OrderBy(row => row.GroupOrder)
            .ThenBy(row => row.Group, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.IsAi)
            .ThenByDescending(row => row.IsOnline)
            .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (!_members.Select(row => (row.Name, row.Model, row.StatusText, row.IsAi, row.Group, row.CanConfigure, row.InTeam, row.RepliesEnabled, row.AvatarKind))
            .SequenceEqual(rows.Select(row => (row.Name, row.Model, row.StatusText, row.IsAi, row.Group, row.CanConfigure, row.InTeam, row.RepliesEnabled, row.AvatarKind))))
        {
            _syncingMembers = true;
            try
            {
                _members.Clear();
                foreach (var row in rows) _members.Add(row);
                MemberList.SelectedItem = rows.FirstOrDefault(row => row.Name == selected?.Name);
            }
            finally
            {
                _syncingMembers = false;
            }
            var current = MemberList.SelectedItem as MemberRow;
            if (current?.Name != selected?.Name || (ModelBox.Text == selected?.Model
                    && RemoteAgentEnabled.IsChecked == selected?.RepliesEnabled
                    && RemoteAgentInTeam.IsChecked == selected?.InTeam))
                UpdateModelEditor();
        }

        MemberCount.Text = $"{rows.Count(r => r.IsOnline)}/{rows.Count} 在线";
        UpdateActions();
    }

    private MemberRow ToMemberRow(RoomMember member, string group, int groupOrder, string? provider)
    {
        var (avatarKind, avatarLabel) = GetMemberAvatar(member, provider);
        var status = member.Status switch
        {
            "busy" => "忙碌",
            "away" => "离开",
            _ => "在线",
        };
        return new MemberRow
        {
            Name = member.Name,
            AvatarKind = avatarKind,
            AvatarLabel = avatarLabel,
            IsOnline = member.Online,
            IsAi = member.Kind != "human",
            Model = member.Model ?? string.Empty,
            ModelLabel = string.IsNullOrWhiteSpace(member.Model) ? "未设置模型" : member.Model!,
            ModelVisibility = member.Kind == "human" || member.Model == member.Name
                ? Visibility.Collapsed : Visibility.Visible,
            KindLabel = member.Kind == "human" ? "人" : "AI",
            StatusText = !member.Enabled ? "已暂停" : member.Online ? status : "离线",
            Presence = member.Online && member.Enabled ? member.Status ?? "available" : null,
            Group = group,
            GroupOrder = groupOrder,
            CanConfigure = member.CanConfigure,
            InTeam = member.Owner is not null,
            RepliesEnabled = member.Enabled,
            MentionVisibility = string.Equals(member.Name, _me, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Collapsed : Visibility.Visible,
        };
    }

    private static (string Kind, string Label) GetMemberAvatar(RoomMember member, string? provider)
    {
        var name = member.Name.Trim();
        if (member.Kind != "human")
        {
            // Shared rooms may only report the member name and model.
            if (provider is null)
            {
                var alias = name.ToLowerInvariant();
                var model = member.Model?.Trim().ToLowerInvariant() ?? string.Empty;
                provider = alias == "dsh" || alias.StartsWith("deepseek harness", StringComparison.Ordinal)
                    ? "deepseek-harness"
                    : alias.StartsWith("deepseek", StringComparison.Ordinal) || model.StartsWith("deepseek", StringComparison.Ordinal)
                        ? "deepseek"
                        : alias is "gpt" or "codex" || model.StartsWith("gpt-", StringComparison.Ordinal)
                            ? "codex"
                            : null;
            }

            switch (provider)
            {
                case "codex": return ("codex", name.Equals("gpt", StringComparison.OrdinalIgnoreCase) ? "GPT" : "CX");
                case "deepseek-harness": return ("deepseek-harness", "DSH");
                case "deepseek": return ("deepseek", "DS");
            }
        }

        return (string.Empty, name.Length == 0 ? "?" :
            System.Globalization.StringInfo.GetNextTextElement(name).ToUpperInvariant());
    }

    private void MemberList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingMembers) UpdateModelEditor();
    }

    private void UpdateModelEditor()
    {
        var selected = MemberList.SelectedItem as MemberRow;
        var editable = selected is { IsAi: true };
        SetModelChoices(ModelBox, _members.Where(member => member.IsAi)
            .Select(member => RoomModelOption.Named(member.Model)), selected?.Model ?? string.Empty, "未设置模型");
        RemoteAgentEnabled.IsChecked = selected?.RepliesEnabled == true;
        RemoteAgentInTeam.IsChecked = selected?.InTeam == true;
        ModelHint.Text = selected is null
            ? "选中一个 AI 设置模型"
            : editable ? $"为「{selected.Name}」指定模型" : $"已选中「{selected.Name}」";
        UpdateActions();
    }

    private void MemberList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(MemberList, source) is not ListBoxItem { Content: MemberRow member }
            || string.Equals(member.Name, _me, StringComparison.OrdinalIgnoreCase)) return;
        InsertMention(member.Name);
    }

    private void MentionMessageSender_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMessage(sender) is { } row && !row.IsMine
            && _members.Any(member => string.Equals(member.Name, row.Name, StringComparison.OrdinalIgnoreCase)))
            InsertMention(row.Name);
    }

    private void ComposeMention_Click(object sender, RoutedEventArgs e) => InsertMention(null);

    private void MentionMember_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MemberRow member }) InsertMention(member.Name);
    }

    private void InsertMention(string? name)
    {
        if (CollaborationPanel.Visibility == Visibility.Visible) CloseCollaborationPanel();
        var start = InputBox.SelectionStart;
        var text = InputBox.Text;
        var separator = start > 0 && !char.IsWhiteSpace(text[start - 1]) ? " " : string.Empty;
        var mention = name is null ? separator + "@" : $"{separator}@{name} ";
        ReplaceMention(start, InputBox.SelectionLength, mention);
        if (name is null) UpdateMentionPopup();
    }

    private void ReplaceMention(int start, int length, string replacement)
    {
        var text = InputBox.Text;
        if (text.Length - length + replacement.Length > InputBox.MaxLength) return;
        InputBox.Text = text.Remove(start, length).Insert(start, replacement);
        InputBox.CaretIndex = start + replacement.Length;
        InputBox.Focus();
        MentionPopup.IsOpen = false;
    }

    private async void SaveModel_Click(object sender, RoutedEventArgs e)
    {
        if (MemberList.SelectedItem is not MemberRow selected || !selected.IsAi) return;
        if (!_ready || _savingModel || _client is not { } client || _connection is not { } connection) return;

        var ct = connection.Token;
        var model = ModelBox.Text.Trim();
        if (model.Length > 80) { ShowNotice("模型 ID 不能超过 80 个字符。"); return; }
        _savingModel = true;
        UpdateActions();
        try
        {
            var ok = client is RoomChatClient shared && _sharedTeamSettings
                ? await shared.ConfigureAgentAsync(selected.Name, model, RemoteAgentEnabled.IsChecked == true,
                    RemoteAgentInTeam.IsChecked == true, ct)
                : await client.SetModelAsync(selected.Name, model, ct);
            if (ct.IsCancellationRequested) return;
            ShowNotice(ok ? $"已保存 {selected.Name} 的 AI 设置。" : "AI 设置保存失败，请重试。");
            if (ok) await RefreshMembersAsync();
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            if (!ct.IsCancellationRequested) ShowNotice("模型保存失败，请重试。");
        }
        finally
        {
            _savingModel = false;
            UpdateActions();
        }
    }

    private void TeamSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!TeamSettingsButton.IsEnabled) return;
        if (TeamSettingsPanel.Visibility == Visibility.Visible)
        {
            TeamSettingsPanel.Visibility = Visibility.Collapsed;
            return;
        }
        TeamNameBox.Text = _activeTeam ?? string.Empty;
        TeamSettingsPanel.Visibility = Visibility.Visible;
        TeamNameBox.Focus();
    }

    private async void SaveTeam_Click(object sender, RoutedEventArgs e)
    {
        if (!TeamSettingsButton.IsEnabled || _connection is not { } connection) return;
        var ct = connection.Token;
        var name = TeamNameBox.Text.Trim();
        _savingTeam = true;
        UpdateActions();
        try
        {
            if (_client is LocalChatRoom room)
            {
                room.Store.SetTeam(room.Id, _me, name.Length == 0 ? null : name);
                ApplyMembers(room.Store.State(room.Id));
            }
            else if (_client is RoomChatClient shared)
            {
                if (!await shared.SetTeamAsync(_me, name, ct)) throw new IOException("共享服务拒绝保存团队名称。");
                var state = await shared.GetStateAsync(ct);
                if (state is not null && !ct.IsCancellationRequested) ApplyMembers(state);
            }
            if (ct.IsCancellationRequested) return;
            TeamSettingsPanel.Visibility = Visibility.Collapsed;
            ShowNotice("已保存团队名称。");
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            if (!ct.IsCancellationRequested) ShowNotice(ex.Message);
        }
        finally
        {
            _savingTeam = false;
            if (!_closed) UpdateActions();
        }
    }

    private async void CopyAgentTicket_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not RoomChatClient shared || _connection is not { } connection || !TeamSettingsButton.IsEnabled)
            return;
        var ct = connection.Token;
        _savingTeam = true;
        UpdateActions();
        try
        {
            var ticket = await shared.CreateAgentTicketAsync(_me, ct);
            if (ct.IsCancellationRequested) return;
            if (string.IsNullOrWhiteSpace(ticket)) throw new IOException("共享服务未生成 AI 接入码。");
            await CopyChatTextAsync(ticket, "已复制 AI 接入码，限当前房间使用一次，15 分钟内有效。", ct);
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            if (!ct.IsCancellationRequested) ShowNotice("无法生成或复制 AI 接入码，请重试。");
        }
        finally
        {
            _savingTeam = false;
            if (!_closed) UpdateActions();
        }
    }

    private void Presence_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PresenceBox.SelectedItem is ComboBoxItem item && item.Tag is string tag) _presence = tag;
        if (_ready) _ = RefreshMembersAsync();
    }

    private async Task StreamLoopAsync(IRoomChatClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var evt in client.StreamAsync(_lastId, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (evt.Backlog is { } backlog)
                    {
                        _ready = true;
                        SetStatus(client.SupportsFiles ? "本机房间" : "已连接共享房间", "Signal");
                        var follow = ShouldFollowLatest;
                        var initial = !_receivedBacklog;
                        _receivedBacklog = true;
                        foreach (var message in backlog)
                            AppendMessage(message, countUnread: !initial && !follow);
                        if (follow) ScrollToLatest();
                        UpdateActions();
                        _ = RefreshMembersAsync();
                    }
                    else if (evt.Message is { } message)
                    {
                        var follow = ShouldFollowLatest;
                        AppendMessage(message, countUnread: !follow);
                        if (follow) ScrollToLatest();
                        UpdateTimeline();
                    }
                }

                throw new IOException("事件流已关闭");
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                _ready = false;
                SetStatus("连接中断，正在重连", "Danger");
                RoomStatus.ToolTip = ex.Message;
                UpdateActions();
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void SetStatus(string text, string brushKey)
    {
        RoomStatus.Text = text;
        RoomStatus.ToolTip = text;
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brushKey);
    }

    // -- messages --------------------------------------------------------
    private void AppendMessage(RoomMessage message, bool countUnread)
    {
        if (!_seen.Add(message.Id)) return;
        _lastId = Math.Max(_lastId, message.Id);

        var mine = string.Equals(message.From, _me, StringComparison.OrdinalIgnoreCase);
        var mentioned = !mine && ((message.Mentions ?? []).Any(m => string.Equals(m, _me, StringComparison.OrdinalIgnoreCase))
                        || Regex.IsMatch(MessageTextFormat.WithoutQuote(message.Text),
                            $@"(?<![\p{{L}}\p{{N}}_@])@{Regex.Escape(_me)}(?![\p{{L}}\p{{N}}_-])",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

        ImageSource? image = null;
        string? imageUrl = null;
        var imageLocation = message.Image ?? message.Attachments?.FirstOrDefault(attachment => attachment.IsImage)?.Location;
        if (!string.IsNullOrWhiteSpace(imageLocation) && _client is { } client)
        {
            try
            {
                imageUrl = client.MediaUrl(imageLocation);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.DecodePixelWidth = 640;
                if (client is LocalChatRoom)
                {
                    using var file = File.OpenRead(imageUrl);
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = file;
                    bitmap.EndInit();
                    bitmap.Freeze();
                }
                else
                {
                    bitmap.UriSource = new Uri(imageUrl);
                    bitmap.EndInit();
                }
                image = bitmap;
            }
            catch (Exception ex) when (ex is FormatException or IOException or NotSupportedException or ArgumentException)
            {
                image = null;
            }
        }

        var hasText = !string.IsNullOrWhiteSpace(message.Text);
        var localTime = DateTimeOffset.FromUnixTimeMilliseconds(message.At).ToLocalTime();
        var row = new RoomRow
        {
            Id = message.Id,
            ConversationId = message.ConversationId,
            StartsConversation = message.StartsConversation,
            Name = message.From,
            Time = localTime.Date == DateTime.Today ? localTime.ToString("HH:mm") : localTime.ToString("MM-dd HH:mm"),
            FullTime = localTime.ToString("yyyy-MM-dd HH:mm:ss"),
            Text = message.Text,
            ImageUrl = imageUrl,
            Attachments = message.Attachments ?? [],
            TextVisibility = hasText ? Visibility.Visible : Visibility.Collapsed,
            ImageSource = image,
            ImageVisibility = image is null ? Visibility.Collapsed : Visibility.Visible,
            Alignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            IsMine = mine,
            Highlight = mentioned,
            MentionVisibility = mentioned ? Visibility.Visible : Visibility.Collapsed,
            ModelBadge = string.IsNullOrWhiteSpace(message.Model) ? string.Empty : message.Model!,
            ModelBadgeVisibility = string.IsNullOrWhiteSpace(message.Model) ? Visibility.Collapsed : Visibility.Visible,
        };
        // Concurrent senders may publish in a different order from the stored history.
        var index = _rows.Count;
        while (index > 0 && _rows[index - 1].Id > message.Id) index--;
        _rows.Insert(index, row);

        if (_rows.Count > 500)
        {
            var oldest = _rows.Where(entry => entry.ConversationId == row.ConversationId).SkipLast(500).FirstOrDefault();
            if (oldest is not null)
            {
                _seen.Remove(oldest.Id);
                _rows.Remove(oldest);
            }
        }
        if (countUnread && message.ConversationId == _conversationId && !mine && !message.StartsConversation) _unread++;
    }

    private bool ShouldFollowLatest => _followLatest && _searchTerm.Length == 0;

    private bool MatchesSearch(RoomRow row) =>
        row.ConversationId == _conversationId && (_searchTerm.Length == 0
        || row.Text.Contains(_searchTerm, StringComparison.CurrentCultureIgnoreCase)
        || row.Name.Contains(_searchTerm, StringComparison.CurrentCultureIgnoreCase)
        || row.ModelBadge.Contains(_searchTerm, StringComparison.CurrentCultureIgnoreCase)
        || row.Attachments.Any(attachment => attachment.Name.Contains(_searchTerm, StringComparison.CurrentCultureIgnoreCase)));

    private void Search_Click(object sender, RoutedEventArgs e) => OpenSearch();

    private void OpenSearch()
    {
        CloseCollaborationPanel();
        CloseConnectionSettings(restoreFocus: false);
        SearchPanel.Visibility = Visibility.Visible;
        SearchButton.Tag = "Selected";
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void CloseSearch_Click(object sender, RoutedEventArgs e) => CloseSearch();

    private void CloseSearch(bool restoreFocus = true)
    {
        SearchPanel.Visibility = Visibility.Collapsed;
        SearchButton.Tag = null;
        SearchBox.Clear();
        if (restoreFocus) InputBox.Focus();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_messageView is null) return;
        _searchTerm = SearchBox.Text.Trim();
        _messageView.Refresh();
        if (ShouldFollowLatest) ScrollToLatest();
        UpdateTimeline();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (AgentPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape && !AgentProviderBox.IsDropDownOpen &&
                !AgentRuntimeModel.IsDropDownOpen && !AgentSessionBox.IsDropDownOpen)
            {
                e.Handled = true;
                CloseAgentEditor_Click(sender, e);
            }
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.F: OpenSearch(); break;
                case Key.K: RevealRooms(); break;
                case Key.N: OpenNewRoom(); break;
                default: return;
            }
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape || MentionPopup.IsOpen || PresenceBox.IsDropDownOpen || ModelBox.IsDropDownOpen ||
            CollaborationList.IsDropDownOpen || CollaborationPlanner.IsDropDownOpen || CollaborationWorker.IsDropDownOpen) return;
        if (NewRoomForm.IsKeyboardFocusWithin) CloseNewRoom(restoreFocus: true);
        else if (SearchPanel.Visibility == Visibility.Visible) CloseSearch();
        else if (SettingsPanel.Visibility == Visibility.Visible) CloseConnectionSettings();
        else if (CollaborationPanel.Visibility == Visibility.Visible) ShowConversation_Click(sender, e);
        else return;
        e.Handled = true;
    }

    private void MessageList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroller) return;
        _messageScroller = scroller;
        if (_searchTerm.Length > 0 || e.VerticalChange == 0) return;
        _followLatest = scroller.ScrollableHeight - scroller.VerticalOffset <= 24;
        if (_followLatest) _unread = 0;
        UpdateTimeline();
    }

    private void ScrollToLatest()
    {
        _followLatest = true;
        _unread = 0;
        if (_messageScroller is { } scroller) scroller.ScrollToEnd();
        else if (_rows.Count > 0) MessageList.ScrollIntoView(_rows[^1]);
    }

    private void Latest_Click(object sender, RoutedEventArgs e)
    {
        if (SearchPanel.Visibility == Visibility.Visible) CloseSearch();
        ScrollToLatest();
        UpdateTimeline();
    }

    private void UpdateTimeline()
    {
        var searching = _searchTerm.Length > 0;
        SearchCount.Text = searching ? $"{MessageList.Items.Count} 条结果" : string.Empty;
        EmptyMessages.Text = searching ? "没有匹配的消息"
            : _connecting || (_client is not null && !_receivedBacklog) ? "正在读取消息…"
            : _ready ? "这里还没有消息" : "连接后即可查看消息";
        EmptyMessages.Visibility = MessageList.Items.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        LatestButton.Visibility = _unread > 0 || (!searching && !_followLatest)
            ? Visibility.Visible : Visibility.Collapsed;
        LatestButton.Content = _unread > 0 ? $"{_unread} 条新消息 ↓" : "回到最新 ↓";
    }

    private static FrameworkElement? GetContextTarget(object sender) =>
        sender is MenuItem item && ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu
            { PlacementTarget: FrameworkElement target } ? target : null;

    private static RoomRow? GetContextMessage(object sender) => GetContextTarget(sender)?.DataContext as RoomRow;

    private void QuoteMessage_Click(object sender, RoutedEventArgs e)
    {
        if (_sending || !_ready || GetContextTarget(sender) is not { DataContext: RoomRow row } target) return;
        var text = target is RichTextBox box && !box.Selection.IsEmpty && !string.IsNullOrWhiteSpace(box.Selection.Text)
            ? box.Selection.Text
            : MessageTextFormat.WithoutQuote(row.Text);
        if (string.IsNullOrWhiteSpace(text))
            text = row.Attachments.Count > 0 ? string.Join("、", row.Attachments.Select(attachment => attachment.Name)) : "[图片]";
        text = text.ReplaceLineEndings("\n").Trim('\n', '\r');
        if (text.Length > QuoteExcerptLimit)
        {
            var end = char.IsHighSurrogate(text[QuoteExcerptLimit - 1]) ? QuoteExcerptLimit - 1 : QuoteExcerptLimit;
            text = text[..end].TrimEnd() + "…";
        }

        _draft.Quote = new MessageQuote(row.Name.ReplaceLineEndings(" "), $" · #{row.Id}", text);
        UpdateActions();
        InputBox.Focus();
    }

    private void RemoveQuote_Click(object sender, RoutedEventArgs e)
    {
        _draft.Quote = null;
        UpdateActions();
        InputBox.Focus();
    }

    private void CopyMessageSelection_CanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = sender is RichTextBox box && !box.Selection.IsEmpty;
        e.Handled = true;
    }

    private async void CopyMessageSelection_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is RichTextBox box && !box.Selection.IsEmpty)
            await CopyChatTextAsync(box.Selection.Text, "已复制选中文本。", _windowLifetime.Token);
    }

    private async void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMessage(sender) is not { } row) return;
        var text = row.Text.Length > 0 ? row.Text : row.ImageUrl;
        if (!string.IsNullOrEmpty(text))
            await CopyChatTextAsync(text, "已复制到剪贴板。", _windowLifetime.Token);
    }

    private async Task CopyChatTextAsync(string text, string success, CancellationToken ct)
    {
        var owner = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        try
        {
            // Let the context menu finish closing before attempting to take clipboard ownership.
            await Dispatcher.Yield(DispatcherPriority.Background);
            var copied = await WindowsClipboardText.CopyWithRetryAsync(text,
                value => WindowsClipboardText.TryWrite(owner, value), ct);
            if (!ct.IsCancellationRequested)
                ShowNotice(copied ? success : "剪贴板仍被占用，请稍后重试。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    // -- mention completion ----------------------------------------------
    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateMentionPopup();
        UpdateActions();
    }

    private string? CurrentMentionToken(out int start)
    {
        start = -1;
        var caret = InputBox.CaretIndex;
        var text = InputBox.Text;
        if (caret <= 0 || caret > text.Length) return null;

        var head = text[..caret];
        var match = MentionToken.Match(head);
        if (!match.Success) return null;

        start = match.Index;
        return match.Groups[1].Value;
    }

    private void UpdateMentionPopup()
    {
        var token = CurrentMentionToken(out _);
        if (token is null || !InputBox.IsKeyboardFocused)
        {
            MentionPopup.IsOpen = false;
            return;
        }

        var candidates = _members
            .Where(m => !string.Equals(m.Name, _me, StringComparison.OrdinalIgnoreCase))
            .Where(m => token.Length == 0 || m.Name.StartsWith(token, StringComparison.CurrentCultureIgnoreCase))
            .Take(8)
            .ToList();

        if (candidates.Count == 0)
        {
            MentionPopup.IsOpen = false;
            return;
        }

        MentionList.ItemsSource = candidates;
        MentionList.SelectedIndex = 0;
        MentionPopup.IsOpen = true;
    }

    private void AcceptMention()
    {
        if (MentionList.SelectedItem is not MemberRow member) return;
        if (CurrentMentionToken(out var start) is null) return;

        ReplaceMention(start, InputBox.CaretIndex - start, $"@{member.Name} ");
    }

    private void MentionList_Click(object sender, MouseButtonEventArgs e) => AcceptMention();

    private void MentionList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Tab)
        {
            e.Handled = true;
            AcceptMention();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            MentionPopup.IsOpen = false;
            InputBox.Focus();
        }
    }

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && PasteClipboardAttachments())
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            MentionPopup.IsOpen = false;
            return;
        }

        if (MentionPopup.IsOpen)
        {
            if (e.Key == Key.Down)
            {
                e.Handled = true;
                MentionList.SelectedIndex = Math.Min(MentionList.SelectedIndex + 1, MentionList.Items.Count - 1);
                return;
            }
            if (e.Key == Key.Up)
            {
                e.Handled = true;
                MentionList.SelectedIndex = Math.Max(MentionList.SelectedIndex - 1, 0);
                return;
            }
            if (e.Key is Key.Enter or Key.Tab)
            {
                e.Handled = true;
                AcceptMention();
                return;
            }
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                MentionPopup.IsOpen = false;
                return;
            }
        }

        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = SendAsync();
    }

    // -- sending ---------------------------------------------------------
    private void Send_Click(object sender, RoutedEventArgs e) => _ = SendAsync();

    private async Task SendAsync()
    {
        var draft = InputBox.Text;
        var text = draft.Trim();
        if (_sending || _creatingRoom || (text.Length == 0 && _draft.Attachments.Count == 0)) return;

        if (!_ready || _client is not { } client || _connection is not { } connection)
        {
            ShowNotice("连接后即可发送，草稿已保留。");
            return;
        }

        var pending = _draft;
        var quote = pending.Quote;
        var outgoing = quote is null ? text : quote.Format(text);
        if (outgoing.Length > InputBox.MaxLength)
        {
            ShowNotice("引用与正文合计不能超过 8000 字符，请缩短正文或取消引用。");
            return;
        }

        var ct = connection.Token;
        _sending = true;
        ShowNotice();
        UpdateActions();
        try
        {
            var attachments = new List<RoomAttachment>();
            foreach (var entry in pending.Attachments.ToArray())
            {
                if (entry.Uploaded is null)
                {
                    ShowNotice($"正在准备 {entry.Name}…");
                    var uploaded = await client.UploadAsync(entry.Path, ct);
                    if (ct.IsCancellationRequested)
                    {
                        if (client.SupportsFiles && uploaded is not null) _localRooms.DiscardAttachment(uploaded.Location);
                        return;
                    }
                    if (uploaded is null)
                    {
                        ShowNotice($"无法添加 {entry.Name}。检查文件是否可读且不超过 12 MB。");
                        return;
                    }
                    entry.Uploaded = uploaded with { Name = entry.Name };
                }
                attachments.Add(entry.Uploaded);
            }
            ShowNotice("正在发送…");
            var sent = await client.SayAsync(_me, outgoing, GetMentions(text), ct, attachments);
            if (ct.IsCancellationRequested) return;
            if (sent is null)
            {
                ShowNotice("发送失败，草稿已保留。");
                return;
            }
            ClearDraftAttachments(pending, client.SupportsFiles, sent: true);
            if (ReferenceEquals(pending.Quote, quote)) pending.Quote = null;
            if (InputBox.Text == draft) InputBox.Clear();
            if (_searchTerm.Length == 0) ScrollToLatest();
            ShowNotice();
            if (client is LocalChatRoom local) DispatchAgentReplies(local, sent);
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            if (!ct.IsCancellationRequested) ShowNotice("无法确认发送结果，草稿已保留。");
        }
        finally
        {
            _sending = false;
            UpdateActions();
        }
    }

    private List<string> GetMentions(string text)
    {
        if (!text.Contains('@')) return [];
        var aliases = _members.OrderByDescending(member => member.Name.Length).Select(member => Regex.Escape(member.Name));
        var names = string.Join("|", aliases.Append(@"[\p{L}\p{N}_-]+"));
        return Regex.Matches(text, $@"(?<![\p{{L}}\p{{N}}_@])@({names})(?![\p{{L}}\p{{N}}_-])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Select(match => match.Groups[1].Value)
            .Select(name => _members.FirstOrDefault(member =>
                string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase))?.Name ?? name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void ShowNotice(string? text = null)
    {
        var target = AgentPanel.Visibility == Visibility.Visible ? AgentEditorNotice
            : SettingsPanel.Visibility == Visibility.Visible ? SettingsNotice
            : CollaborationPanel.Visibility == Visibility.Visible ? CollaborationNotice : ComposerNotice;
        if (ReferenceEquals(target, CollaborationNotice)) target.Text = text ?? string.Empty;
        else SetInlineNotice(target, text);
    }

    private void UpdateActions()
    {
        if (SendButton is null) return;
        var idle = !_sending && !_connecting && !_creatingRoom;
        var hasAttachment = _draft.Attachments.Count != 0;
        SendButton.IsEnabled = _ready && idle && (hasAttachment || !string.IsNullOrWhiteSpace(InputBox.Text));
        SendButton.Content = _sending ? "发送中…" : "发送";
        ConnectButton.IsEnabled = idle;
        LocalRoomButton.IsEnabled = idle;
        CopyInviteButton.IsEnabled = _joined && idle && _profile is { IsLocal: false };
        CopyInviteButton.Visibility = _profile is { IsLocal: false } ? Visibility.Visible : Visibility.Collapsed;
        RoomBox.IsEnabled = _joined && idle;
        RefreshRoomsButton.IsEnabled = RoomBox.IsEnabled;
        RefreshRoomsButton.Visibility = CopyInviteButton.Visibility;
        UpdateRoomCreationActions();
        AttachmentButton.IsEnabled = _joined && idle;
        ComposeMentionButton.IsEnabled = _joined && idle && _members.Any(member =>
            !string.Equals(member.Name, _me, StringComparison.OrdinalIgnoreCase));
        AttachmentPanel.IsEnabled = _joined && idle;
        AttachmentPanel.Visibility = hasAttachment ? Visibility.Visible : Visibility.Collapsed;
        AttachmentPanel.ItemsSource = _draft.Attachments;
        QuotePanel.Visibility = _draft.Quote is null ? Visibility.Collapsed : Visibility.Visible;
        QuoteAuthor.Text = _draft.Quote is { } quote ? $"引用 {quote.Author}" : string.Empty;
        QuoteExcerpt.Text = _draft.Quote?.Excerpt.ReplaceLineEndings(" ") ?? string.Empty;
        RemoveQuoteButton.IsEnabled = idle;
        AddAiButton.IsEnabled = _joined && idle;
        if (CollaborationButton is not null) CollaborationButton.IsEnabled = _joined && _client is LocalChatRoom;
        TeamSettingsButton.IsEnabled = _joined && idle && !_savingTeam &&
            (_client is LocalChatRoom || _client is RoomChatClient && _sharedTeamSettings);
        CopyAgentTicketButton.Visibility = _sharedTeamSettings ? Visibility.Visible : Visibility.Collapsed;
        CopyAgentTicketButton.IsEnabled = TeamSettingsButton.IsEnabled;
        AddAiButton.Content = _client is LocalChatRoom ? "+ Agent" : _sharedTeamSettings ? "邀请 AI" : "查看接入方式";
        var selected = MemberList.SelectedItem as MemberRow;
        var remoteEditable = selected is { IsAi: true } && (!_sharedTeamSettings || selected.CanConfigure);
        ModelPanel.Visibility = _client is RoomChatClient && remoteEditable ? Visibility.Visible : Visibility.Collapsed;
        ModelBox.IsEnabled = _ready && _client is RoomChatClient && remoteEditable;
        RemoteAgentOptions.Visibility = _sharedTeamSettings && remoteEditable ? Visibility.Visible : Visibility.Collapsed;
        RemoteAgentOptions.IsEnabled = ModelBox.IsEnabled && !_savingModel;
        SaveModelButton.Content = _sharedTeamSettings ? "保存 AI 设置" : "保存模型";
        SaveModelButton.IsEnabled = ModelBox.IsEnabled && !_savingModel;
        UpdateAgentActions();
        UpdateTimeline();
    }

    private static bool IsRequestError(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or JsonException or IOException or ObjectDisposedException
            or UnauthorizedAccessException;

    // -- lifetime --------------------------------------------------------
    private void StopConnection()
    {
        _membersTimer.Stop();
        _joined = false;
        _ready = false;
        _syncedPresence = null;
        _sharedTeamSettings = false;
        _activeTeam = null;
        _connection?.Cancel();
        _connection?.Dispose();
        _connection = null;
        _client?.Dispose();
        _client = null;
        MentionPopup.IsOpen = false;
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        _agentProgressTimer.Stop();
        ClearAgentProgress();
        LocalizationService.LanguageChanged -= UpdateChatTitle;
        StopConnection();
        _windowLifetime.Cancel();
        _windowLifetime.Dispose();
        foreach (var item in _drafts)
            ClearDraftAttachments(item.Value, item.Key.Profile.IsLocal, sent: false);
        if (_profile is null) ClearDraftAttachments(_draft, local: false, sent: false);
    }

    private sealed record ChatProfile(string Url, string Token, string Name, string RoomId)
    {
        public bool IsLocal => Url == LocalAddress;
    }

    private sealed class Draft
    {
        public string Text { get; set; } = string.Empty;
        public MessageQuote? Quote { get; set; }
        public ObservableCollection<DraftAttachment> Attachments { get; } = new();
    }

    private sealed record MessageQuote(string Author, string Reference, string Excerpt)
    {
        public string Format(string reply) =>
            $"{MessageTextFormat.QuoteMarker}{Author}{Reference}\n> {Excerpt.Replace("\n", "\n> ")}\n\n{reply}";
    }

    internal sealed record RoomNavigationItem(string Id, string Name, Visibility DraftVisibility);

    internal sealed class MemberRow
    {
        public string Name { get; init; } = string.Empty;
        public bool IsOnline { get; init; }
        public bool IsAi { get; init; }
        public string Model { get; init; } = string.Empty;
        public string ModelLabel { get; init; } = string.Empty;
        public Visibility ModelVisibility { get; init; } = Visibility.Collapsed;
        public string KindLabel { get; init; } = string.Empty;
        public string AvatarKind { get; init; } = string.Empty;
        public string AvatarLabel { get; init; } = string.Empty;
        public string Group { get; init; } = string.Empty;
        public int GroupOrder { get; init; }
        public bool CanConfigure { get; init; }
        public bool InTeam { get; init; }
        public bool RepliesEnabled { get; init; }
        public Visibility MentionVisibility { get; init; }
        public string StatusText { get; init; } = string.Empty;
        public string? Presence { get; init; }
    }

    internal sealed class RoomRow
    {
        public long Id { get; init; }
        public long ConversationId { get; init; }
        public bool StartsConversation { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Time { get; init; } = string.Empty;
        public string FullTime { get; init; } = string.Empty;
        public string Text { get; init; } = string.Empty;
        public string? ImageUrl { get; init; }
        public IReadOnlyList<RoomAttachment> Attachments { get; init; } = [];
        public Visibility TextVisibility { get; init; } = Visibility.Visible;
        public ImageSource? ImageSource { get; init; }
        public Visibility ImageVisibility { get; init; } = Visibility.Collapsed;
        public HorizontalAlignment Alignment { get; init; }
        public bool Highlight { get; init; }
        public bool IsMine { get; init; }
        public Visibility MentionSenderVisibility => IsMine ? Visibility.Collapsed : Visibility.Visible;
        public string ModelBadge { get; init; } = string.Empty;
        public Visibility ModelBadgeVisibility { get; init; } = Visibility.Collapsed;
        public Visibility MentionVisibility { get; init; } = Visibility.Collapsed;
    }
}
