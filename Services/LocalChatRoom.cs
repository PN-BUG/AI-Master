using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIMaster.Services;

internal sealed record RoomAgent(string Name, string? SourceThreadId = null, string? ThreadId = null,
    string? Model = null, string Provider = "codex", string? Id = null, string? WorkingDirectory = null)
{
    [JsonIgnore]
    public string MemberId => Id ?? Name;
}

/// <summary>Persistent, in-process rooms. The desktop app's single-instance lock owns this store.</summary>
internal sealed class LocalChatStore
{
    private const int HistoryLimit = 500;
    private readonly object _sync = new();
    private readonly string _root;
    private readonly string _media;
    private readonly Dictionary<string, TaskCompletionSource> _updates = new(StringComparer.Ordinal);
    private Dictionary<string, RoomData>? _rooms;

    public LocalChatStore(string root)
    {
        _root = root;
        _media = Path.Combine(root, "attachments");
    }

    public LocalChatRoom Open(string roomId) => new(this, roomId);

    private sealed record RoomData(string Id, string Name, List<RoomMessage> Messages,
        List<RoomMember> Members, List<RoomAgent> Agents);

    private Dictionary<string, RoomData> GetRooms()
    {
        if (_rooms is not null) return _rooms;
        Directory.CreateDirectory(_root);
        var rooms = new Dictionary<string, RoomData>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(_root, "room-*.json"))
        {
            try
            {
                using var file = File.OpenRead(path);
                var data = JsonSerializer.Deserialize<RoomData>(file);
                if (data is not null && FileName(data.Id) == Path.GetFileName(path)) rooms.Add(data.Id, data);
            }
            catch (JsonException ex)
            {
                throw new IOException($"无法读取本机房间记录 {Path.GetFileName(path)}。", ex);
            }
        }
        if (!rooms.ContainsKey("main"))
        {
            var main = new RoomData("main", "大厅", [], [], []);
            Save(main);
            rooms.Add(main.Id, main);
        }
        return _rooms = rooms;
    }

    private static string FileName(string id) => $"room-{id}.json";

    private void Save(RoomData room)
    {
        var path = Path.Combine(_root, FileName(room.Id));
        var temporary = path + ".tmp";
        using (var file = File.Create(temporary)) JsonSerializer.Serialize(file, room);
        File.Move(temporary, path, overwrite: true);
    }

    private RoomData GetRoom(string id) => GetRooms().TryGetValue(id, out var room)
        ? room : throw new IOException("找不到这个本机房间。");

    private static RoomInfo ToInfo(RoomData room) =>
        new(room.Id, room.Name, room.Members.Count, room.Messages.LastOrDefault()?.Id ?? 0);

    internal List<RoomInfo> List()
    {
        lock (_sync) return GetRooms().Values.OrderByDescending(room => room.Id == "main")
            .ThenBy(room => room.Name, StringComparer.CurrentCultureIgnoreCase).Select(ToInfo).ToList();
    }

    internal RoomInfo Create(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 40) throw new IOException("房间名称需要 1 至 40 个字符。");
        lock (_sync)
        {
            var rooms = GetRooms();
            var room = new RoomData(Guid.NewGuid().ToString("N"), name, [], [], []);
            Save(room);
            rooms.Add(room.Id, room);
            return ToInfo(room);
        }
    }

    internal RoomState State(string id)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            return new RoomState(room.Name, room.Id, ToInfo(room).LastId, room.Members.ToList());
        }
    }

    internal List<RoomAgent> Agents(string id)
    {
        lock (_sync) return GetRoom(id).Agents.ToList();
    }

    internal HashSet<string> GetCodexBranchIds()
    {
        lock (_sync) return GetRooms().Values.SelectMany(room => room.Agents)
            .Where(agent => agent.Provider == "codex" && agent.ThreadId is not null)
            .Select(agent => agent.ThreadId!).ToHashSet(StringComparer.Ordinal);
    }

    internal RoomAgent AddAgent(string id, string name, string provider, string? sourceThreadId = null,
        string? workingDirectory = null, string? model = null)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var label = name.Trim();
            if (label.Length > 34) label = label[..(char.IsHighSurrogate(label[33]) ? 33 : 34)].TrimEnd();
            name = label;
            for (var suffix = 2; room.Members.Any(member =>
                     member.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); suffix++)
                name = $"{label} {suffix}";
            var agent = new RoomAgent(name, sourceThreadId, Model: model, Provider: provider,
                Id: Guid.NewGuid().ToString("N"), WorkingDirectory: workingDirectory);
            var member = new RoomMember(name, "ai", 0, "available", true, model);
            var next = room with { Agents = [.. room.Agents, agent], Members = [.. room.Members, member] };
            Save(next);
            GetRooms()[id] = next;
            return agent;
        }
    }

    internal void RemoveAgent(string id, string name)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            if (room.Agents.All(agent => agent.Name != name)) return;
            var next = room with
            {
                Agents = room.Agents.Where(agent => agent.Name != name).ToList(),
                Members = room.Members.Where(member => member.Name != name).ToList()
            };
            Save(next);
            GetRooms()[id] = next;
        }
    }

    internal string GetDefaultAgentDirectory()
    {
        var path = Path.Combine(_root, "agent-workspace");
        Directory.CreateDirectory(path);
        return path;
    }

    internal void SetAgentThread(string id, string memberId, string threadId, string? model)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var agent = room.Agents.First(value => value.MemberId == memberId);
            if (agent.ThreadId == threadId && agent.Model == model) return;
            var next = room with
            {
                Agents = room.Agents.Select(value => value == agent ? value with { ThreadId = threadId, Model = model } : value).ToList(),
                Members = room.Members.Select(value => value.Name == agent.Name ? value with { Model = model } : value).ToList()
            };
            Save(next);
            GetRooms()[id] = next;
        }
    }

    internal bool UpdateMember(string id, string name, string? status = null, string? model = null, bool join = false)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var members = room.Members.ToList();
            var index = members.FindIndex(member => member.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                if (!join) return false;
                members.Add(new RoomMember(name, "human", 0, "available", true, model));
            }
            else
            {
                var old = members[index];
                if (join && old.Kind != "human") return false;
                var next = old with { Status = status ?? old.Status, Model = model ?? old.Model };
                if (next == old) return true;
                members[index] = next;
            }
            var updated = room with { Members = members };
            Save(updated);
            GetRooms()[id] = updated;
            return true;
        }
    }

    internal RoomMessage Append(string id, string from, string text, IEnumerable<string> mentions,
        IReadOnlyList<RoomAttachment>? attachments, string? model = null)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var message = new RoomMessage(ToInfo(room).LastId + 1, from, text, mentions.ToList(),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, model, attachments?.ToList());
            var messages = room.Messages.Append(message).TakeLast(HistoryLimit).ToList();
            var next = room with { Messages = messages };
            Save(next);
            GetRooms()[id] = next;
            if (_updates.Remove(id, out var update)) update.TrySetResult();
            return message;
        }
    }

    internal (List<RoomMessage> Messages, Task Changed) Read(string id, long since)
    {
        lock (_sync)
        {
            var messages = GetRoom(id).Messages.Where(message => message.Id > since).ToList();
            if (!_updates.TryGetValue(id, out var signal))
                _updates[id] = signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return (messages, signal.Task);
        }
    }

    internal string AttachmentPath(string location)
    {
        var id = Path.GetFileNameWithoutExtension(location);
        var extension = Path.GetExtension(location);
        if (!Guid.TryParseExact(id, "N", out _) || location != id + extension)
            throw new IOException("无效的附件地址。");
        return Path.Combine(_media, location);
    }

    internal async Task<RoomAttachment?> UploadAsync(string path, CancellationToken ct)
    {
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var length = source.Length;
        if (length > RoomChatClient.MaxAttachmentBytes) return null;
        var extension = Path.GetExtension(path);
        if (extension.Length > 16) extension = string.Empty;
        var location = Guid.NewGuid().ToString("N") + extension;
        var destination = AttachmentPath(location);
        Directory.CreateDirectory(_media);
        try
        {
            await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, useAsync: true);
            await source.CopyToAsync(target, ct);
            return new RoomAttachment(Path.GetFileName(path), length, location, RoomAttachment.IsSupportedImage(path));
        }
        catch
        {
            DiscardAttachment(location);
            throw;
        }
    }

    internal void DiscardAttachment(string location)
    {
        try { File.Delete(AttachmentPath(location)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed class LocalChatRoom(LocalChatStore store, string id) : IRoomChatClient
{
    public bool SupportsFiles => true;
    internal string Id => id;
    internal LocalChatStore Store => store;

    public Task<List<RoomInfo>> ListRoomsAsync(CancellationToken ct) => Task.FromResult(store.List());
    public Task<RoomInfo?> CreateRoomAsync(string name, CancellationToken ct) => Task.FromResult<RoomInfo?>(store.Create(name));
    public Task<RoomState?> GetStateAsync(CancellationToken ct) => Task.FromResult<RoomState?>(store.State(id));
    public Task<bool> JoinAsync(string name, CancellationToken ct, string? model = null) =>
        Task.FromResult(store.UpdateMember(id, name, model: model, join: true));
    public Task<bool> SetModelAsync(string name, string model, CancellationToken ct) =>
        Task.FromResult(store.UpdateMember(id, name, model: model));
    public Task<bool> SetPresenceAsync(string name, string status, CancellationToken ct) =>
        Task.FromResult(store.UpdateMember(id, name, status: status));
    public Task<RoomAttachment?> UploadAsync(string path, CancellationToken ct) => store.UploadAsync(path, ct);
    public string MediaUrl(string pathOrUrl) => store.AttachmentPath(pathOrUrl);

    public Task<RoomMessage?> SayAsync(string from, string text, IEnumerable<string> mentions, CancellationToken ct,
        IReadOnlyList<RoomAttachment>? attachments = null)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<RoomMessage?>(store.Append(id, from, text, mentions, attachments));
    }

    public async IAsyncEnumerable<RoomEvent> StreamAsync(long since, [EnumeratorCancellation] CancellationToken ct)
    {
        var initial = true;
        while (!ct.IsCancellationRequested)
        {
            var (messages, changed) = store.Read(id, since);
            if (initial)
            {
                yield return new RoomEvent("room/backlog", null, messages);
                initial = false;
            }
            else
            {
                foreach (var message in messages) yield return new RoomEvent("room/message", message, null);
            }
            if (messages.Count != 0) since = messages[^1].Id;
            await changed.WaitAsync(ct);
        }
    }

    public void Dispose() { }
}
