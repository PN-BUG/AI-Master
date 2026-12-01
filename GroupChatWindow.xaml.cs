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
    private static readonly string ChatConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIMaster", "room-chat.json");
    private static readonly LocalChatStore LocalRooms = new(Path.Combine(Path.GetDirectoryName(ChatConfigPath)!, "chat-rooms"));
    private static readonly Regex MentionToken = new(@"(?<![\p{L}\p{N}_@])@([\p{L}\p{N}_-]*)$", RegexOptions.Compiled);

    private readonly ObservableCollection<RoomRow> _rows = new();
    private readonly ObservableCollection<MemberRow> _members = new();
    private readonly HashSet<long> _seen = new();
    private readonly ICollectionView _messageView;
    private readonly Dictionary<ChatProfile, Draft> _drafts = new();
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
        _messageView = CollectionViewSource.GetDefaultView(_rows);
        _messageView.Filter = item => MatchesSearch((RoomRow)item);
        MessageList.ItemsSource = _messageView;
        MemberList.ItemsSource = _members;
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
        SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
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
            || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0
            || token.Length == 0)
        {
            SettingsPanel.Visibility = Visibility.Visible;
            ShowNotice("请输入有效的 HTTP(S) 服务地址和口令。");
            return Task.CompletedTask;
        }

        var url = uri.AbsoluteUri.TrimEnd('/');
        var roomId = _savedRemote is { } saved && saved.Url.TrimEnd('/') == url ? saved.RoomId : "main";
        return ConnectAsync(new ChatProfile(url, token, name.Length > 0 ? name : "我", roomId));
    }

    private async Task ConnectAsync(ChatProfile requested)
    {
        if (_sending || _connecting || _closed) return;
        StopConnection();
        _connecting = true;
        _followLatest = true;
        _receivedBacklog = false;
        _unread = 0;
        ShowNotice();
        SetStatus("正在连接…", 0xF2, 0xB9, 0x5F);
        UpdateActions();
        MemberCount.Text = "连接中…";
        RoomTitle.Text = "正在加入房间";

        _rows.Clear();
        _seen.Clear();
        _members.Clear();
        _lastId = 0;
        AgentPanel.Visibility = Visibility.Collapsed;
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
                client.Dispose();
                requested = requested with { RoomId = rooms[0].Id };
                client = _client = OpenClient(requested);
            }
            SwitchDraft(requested);
            if (!await client.JoinAsync(_me, setup.Token)) throw new HttpRequestException("加入房间失败，请检查服务地址和口令");
            await SyncPresenceAsync(client, setup.Token);
            var state = await client.GetStateAsync(setup.Token);
            ct.ThrowIfCancellationRequested();
            if (state is null) throw new HttpRequestException("读取房间状态失败");

            RoomTitle.Text = string.IsNullOrWhiteSpace(state.Room) ? requested.RoomId : state.Room;
            _joined = true;
            SetStatus(requested.IsLocal ? "本机房间" : "已加入共享房间", 0x47, 0xD7, 0xAC);
            ApplyMembers(state);
            ApplyRooms(rooms.Count == 0 ? [new RoomInfo(requested.RoomId, RoomTitle.Text, 0, 0)] : rooms);
            SettingsPanel.Visibility = Visibility.Collapsed;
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
            SetStatus("连接失败：" + detail, 0xF0, 0x6B, 0x78);
        }
        finally
        {
            _connecting = false;
            UpdateActions();
        }
    }

    private IRoomChatClient OpenClient(ChatProfile profile) => profile.IsLocal
        ? _localRooms.Open(profile.RoomId)
        : _createClient(profile.Url, profile.Token, profile.RoomId);

    private void SwitchDraft(ChatProfile profile)
    {
        if (_profile == profile) return;
        _draft.Text = InputBox.Text;
        if (!_drafts.TryGetValue(profile, out var draft))
            _drafts[profile] = draft = _profile is null ? _draft : new Draft();
        _draft = draft;
        _profile = profile;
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
            RoomBox.ItemsSource = rooms;
            RoomBox.SelectedItem = rooms.FirstOrDefault(r => r.Id == _roomId);
        }
        finally
        {
            _switchingRooms = false;
        }
    }

    private void Room_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_switchingRooms) return;
        if (RoomBox.SelectedItem is not RoomInfo room || room.Id == _roomId) return;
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
            ShowNotice("请输入新房间名称。");
            NewRoomBox.Focus();
            return;
        }
        if (!_joined || _creatingRoom || _sending || _connecting || _profile is not { } profile
            || _client is not { } client || _connection is not { } connection) return;

        var ct = connection.Token;
        _creatingRoom = true;
        ShowNotice();
        UpdateActions();
        try
        {
            var created = await client.CreateRoomAsync(name, ct);
            if (ct.IsCancellationRequested) return;
            if (created is null)
            {
                ShowNotice("新建房间失败，请重试。");
                return;
            }
            NewRoomBox.Clear();
            await ConnectAsync(profile with { RoomId = created.Id });
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            if (!ct.IsCancellationRequested) ShowNotice("新建房间失败，请重试。");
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
        var rows = state.Members
            .OrderByDescending(m => m.Online)
            .ThenByDescending(m => m.Kind == "human")
            .ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(ToMemberRow)
            .ToList();

        if (!_members.Select(row => (row.Name, row.Model, row.StatusText, row.IsAi))
            .SequenceEqual(rows.Select(row => (row.Name, row.Model, row.StatusText, row.IsAi))))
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
            if (current?.Name != selected?.Name || ModelBox.Text == selected?.Model)
                UpdateModelEditor();
        }

        MemberCount.Text = $"{rows.Count(r => r.IsOnline)} 人在线 / 共 {rows.Count}";
    }

    private MemberRow ToMemberRow(RoomMember member)
    {
        var status = member.Status switch
        {
            "busy" => "忙碌",
            "away" => "离开",
            _ => "在线",
        };
        var dot = !member.Online
            ? Color.FromRgb(0x71, 0x83, 0x9A)
            : member.Status switch
            {
                "busy" => Color.FromRgb(0xF0, 0x6B, 0x78),
                "away" => Color.FromRgb(0xF2, 0xB9, 0x5F),
                _ => Color.FromRgb(0x47, 0xD7, 0xAC),
            };

        return new MemberRow
        {
            Name = member.Name,
            IsOnline = member.Online,
            IsAi = member.Kind != "human",
            Model = member.Model ?? string.Empty,
            ModelLabel = string.IsNullOrWhiteSpace(member.Model) ? "未设置模型" : member.Model!,
            ModelVisibility = member.Kind == "human" ? Visibility.Collapsed : Visibility.Visible,
            KindLabel = member.Kind == "human" ? "人" : "AI",
            StatusText = member.Online ? status : "离线",
            Dot = new SolidColorBrush(dot),
        };
    }

    private void MemberList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingMembers) UpdateModelEditor();
    }

    private void UpdateModelEditor()
    {
        var selected = MemberList.SelectedItem as MemberRow;
        var editable = selected is { IsAi: true };
        ModelBox.Text = selected?.Model ?? string.Empty;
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
        var start = InputBox.SelectionStart;
        var text = InputBox.Text;
        var separator = start > 0 && !char.IsWhiteSpace(text[start - 1]) ? " " : string.Empty;
        var mention = $"{separator}@{member.Name} ";
        if (text.Length - InputBox.SelectionLength + mention.Length > InputBox.MaxLength) return;
        InputBox.Text = text.Remove(start, InputBox.SelectionLength).Insert(start, mention);
        InputBox.CaretIndex = start + mention.Length;
        InputBox.Focus();
        MentionPopup.IsOpen = false;
    }

    private async void SaveModel_Click(object sender, RoutedEventArgs e)
    {
        if (MemberList.SelectedItem is not MemberRow selected || !selected.IsAi) return;
        if (!_ready || _savingModel || _client is not { } client || _connection is not { } connection) return;

        var ct = connection.Token;
        var model = ModelBox.Text.Trim();
        _savingModel = true;
        UpdateActions();
        try
        {
            var ok = await client.SetModelAsync(selected.Name, model, ct);
            if (ct.IsCancellationRequested) return;
            ShowNotice(ok ? $"已为 {selected.Name} 保存模型" : "模型保存失败，请重试。");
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
                        SetStatus(client.SupportsFiles ? "本机房间" : "已连接共享房间", 0x47, 0xD7, 0xAC);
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
                SetStatus("连接中断，正在重连", 0xF0, 0x6B, 0x78);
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

    private void SetStatus(string text, byte r, byte g, byte b)
    {
        RoomStatus.Text = text;
        RoomStatus.ToolTip = text;
        StatusDot.Fill = new SolidColorBrush(Color.FromRgb(r, g, b));
    }

    // -- messages --------------------------------------------------------
    private void AppendMessage(RoomMessage message, bool countUnread)
    {
        if (!_seen.Add(message.Id)) return;
        _lastId = Math.Max(_lastId, message.Id);

        var mine = string.Equals(message.From, _me, StringComparison.OrdinalIgnoreCase);
        var mentioned = !mine && ((message.Mentions ?? []).Any(m => string.Equals(m, _me, StringComparison.OrdinalIgnoreCase))
                        || Regex.IsMatch(message.Text, $@"(?<![\p{{L}}\p{{N}}_@])@{Regex.Escape(_me)}(?![\p{{L}}\p{{N}}_-])",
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
            NameBrush = mine
                ? new SolidColorBrush(Color.FromRgb(0x47, 0xD7, 0xAC))
                : new SolidColorBrush(Color.FromRgb(0x7E, 0xA2, 0xFF)),
            Highlight = mentioned,
            MentionVisibility = mentioned ? Visibility.Visible : Visibility.Collapsed,
            ModelBadge = string.IsNullOrWhiteSpace(message.Model) ? string.Empty : message.Model!,
            ModelBadgeVisibility = string.IsNullOrWhiteSpace(message.Model) ? Visibility.Collapsed : Visibility.Visible,
        };
        // Concurrent senders may publish in a different order from the stored history.
        var index = _rows.Count;
        while (index > 0 && _rows[index - 1].Id > message.Id) index--;
        _rows.Insert(index, row);

        while (_rows.Count > 500)
        {
            _seen.Remove(_rows[0].Id);
            _rows.RemoveAt(0);
        }
        if (countUnread && !mine) _unread++;
    }

    private bool ShouldFollowLatest => _followLatest && _searchTerm.Length == 0;

    private bool MatchesSearch(RoomRow row) =>
        _searchTerm.Length == 0
        || row.Text.Contains(_searchTerm, StringComparison.CurrentCultureIgnoreCase)
        || row.Name.Contains(_searchTerm, StringComparison.CurrentCultureIgnoreCase)
        || row.ModelBadge.Contains(_searchTerm, StringComparison.CurrentCultureIgnoreCase)
        || row.Attachments.Any(attachment => attachment.Name.Contains(_searchTerm, StringComparison.CurrentCultureIgnoreCase));

    private void Search_Click(object sender, RoutedEventArgs e) => OpenSearch();

    private void OpenSearch()
    {
        SearchPanel.Visibility = Visibility.Visible;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void CloseSearch_Click(object sender, RoutedEventArgs e) => CloseSearch();

    private void CloseSearch()
    {
        SearchPanel.Visibility = Visibility.Collapsed;
        SearchBox.Clear();
        InputBox.Focus();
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
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            OpenSearch();
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            CloseSearch();
        }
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

    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item
            || ItemsControl.ItemsControlFromItemContainer(item) is not ContextMenu
                { PlacementTarget: FrameworkElement { DataContext: RoomRow row } })
            return;
        var text = row.Text.Length > 0 ? row.Text : row.ImageUrl;
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            Clipboard.SetText(text);
            ShowNotice("已复制到剪贴板");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowNotice("无法访问剪贴板，请重试。");
        }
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

        var caret = InputBox.CaretIndex;
        var text = InputBox.Text;
        var replacement = "@" + member.Name + " ";
        InputBox.Text = text[..start] + replacement + text[caret..];
        InputBox.CaretIndex = start + replacement.Length;
        MentionPopup.IsOpen = false;
        InputBox.Focus();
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

        var ct = connection.Token;
        var pending = _draft;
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
            var sent = await client.SayAsync(_me, text, GetMentions(text), ct, attachments);
            if (ct.IsCancellationRequested) return;
            if (sent is null)
            {
                ShowNotice("发送失败，草稿已保留。");
                return;
            }
            ClearDraftAttachments(pending, client.SupportsFiles, sent: true);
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
        ComposerNotice.Text = text ?? string.Empty;
        ComposerNotice.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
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
        RoomBox.IsEnabled = _joined && idle;
        RefreshRoomsButton.IsEnabled = RoomBox.IsEnabled;
        CreateRoomButton.IsEnabled = RoomBox.IsEnabled;
        AttachmentButton.IsEnabled = _joined && idle;
        AttachmentPanel.IsEnabled = _joined && idle;
        AttachmentPanel.Visibility = hasAttachment ? Visibility.Visible : Visibility.Collapsed;
        AttachmentPanel.ItemsSource = _draft.Attachments;
        AddAiButton.IsEnabled = _joined && idle;
        AddAiButton.Content = _client is LocalChatRoom ? "添加 Agent" : "查看接入方式";
        ModelPanel.Visibility = _client is LocalChatRoom ? Visibility.Collapsed : Visibility.Visible;
        ModelBox.IsEnabled = _ready && _client is not LocalChatRoom && MemberList.SelectedItem is MemberRow { IsAi: true };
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
        LocalizationService.LanguageChanged -= UpdateChatTitle;
        StopConnection();
        _windowLifetime.Cancel();
        _windowLifetime.Dispose();
        foreach (var item in _drafts)
            ClearDraftAttachments(item.Value, item.Key.IsLocal, sent: false);
        if (_profile is null) ClearDraftAttachments(_draft, local: false, sent: false);
    }

    private sealed record ChatProfile(string Url, string Token, string Name, string RoomId)
    {
        public bool IsLocal => Url == LocalAddress;
    }

    private sealed class Draft
    {
        public string Text { get; set; } = string.Empty;
        public ObservableCollection<DraftAttachment> Attachments { get; } = new();
    }

    internal sealed class MemberRow
    {
        public string Name { get; init; } = string.Empty;
        public bool IsOnline { get; init; }
        public bool IsAi { get; init; }
        public string Model { get; init; } = string.Empty;
        public string ModelLabel { get; init; } = string.Empty;
        public Visibility ModelVisibility { get; init; } = Visibility.Collapsed;
        public string KindLabel { get; init; } = string.Empty;
        public string StatusText { get; init; } = string.Empty;
        public Brush Dot { get; init; } = Brushes.Gray;
    }

    internal sealed class RoomRow
    {
        public long Id { get; init; }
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
        public Brush NameBrush { get; init; } = Brushes.White;
        public bool Highlight { get; init; }
        public bool IsMine { get; init; }
        public string ModelBadge { get; init; } = string.Empty;
        public Visibility ModelBadgeVisibility { get; init; } = Visibility.Collapsed;
        public Visibility MentionVisibility { get; init; } = Visibility.Collapsed;
    }
}
