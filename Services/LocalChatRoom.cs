using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIMaster.Services;

internal sealed record RoomAgent(string Name, string? SourceThreadId = null, string? ThreadId = null,
    string? Model = null, string Provider = "codex", string? Id = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorkingDirectory = null,
    string? Owner = null, bool Enabled = true, string? RequestedModel = null, bool Detached = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RoomAgentConnection? Connection = null,
    bool WriteAccess = false, long LastMessageId = 0, string? ProjectDirectory = null, string? NativeSessionTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? AdditionalProjectDirectories = null,
    bool NativeConversationPinned = false)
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
        List<RoomMember> Members, List<RoomAgent> Agents, List<RoomCollaboration>? Collaborations = null,
        string? ProjectDirectory = null, List<string>? ProjectDirectories = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long ConversationStartId = 0,
        List<ConversationData>? Conversations = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long DshCursor = 0);

    private sealed record ConversationData(long Id, List<ConversationSession> Sessions);
    private sealed record ConversationSession(string MemberId, string? Project, string? Endpoint, string? SourceThreadId,
        string? ThreadId, long LastMessageId, string? Title, bool Pinned);
    internal sealed record ConversationInfo(long Id, string Label);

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
                if (data is not null && FileName(data.Id) == Path.GetFileName(path))
                    rooms.Add(data.Id, MigrateConversations(MigrateProjectDirectory(data)));
            }
            catch (JsonException ex)
            {
                throw new IOException($"无法读取本机房间记录 {Path.GetFileName(path)}。", ex);
            }
        }
        if (!rooms.ContainsKey("main"))
        {
            var main = new RoomData("main", "大厅", [], [], [], ProjectDirectory: string.Empty, Conversations: [new(0, [])]);
            Save(main);
            rooms.Add(main.Id, main);
        }
        return _rooms = rooms;
    }

    private static RoomData MigrateConversations(RoomData room)
    {
        if (room.Conversations is not null) return room;
        var conversations = new List<ConversationData> { new(0, []) };
        var active = room.ConversationStartId;
        var markers = room.Messages.Where(message => message.StartsConversation).Select(message => message.Id)
            .Append(active).Where(id => id > 0).Distinct().Order().ToArray();
        conversations.AddRange(markers.Select(id => new ConversationData(id, [])));
        return room with
        {
            Conversations = conversations,
            Messages = room.Messages.Select(message => message with
            {
                ConversationId = markers.LastOrDefault(id => id <= message.Id),
            }).ToList(),
        };
    }

    private static RoomData MigrateProjectDirectory(RoomData room)
    {
        if (room.ProjectDirectories is not null) return room;
        if (room.ProjectDirectory is { } current)
            return room with { ProjectDirectories = current.Length == 0 ? [] : [current] };
        var agents = room.Agents.Select(agent => agent.WorkingDirectory is { } path && Path.IsPathFullyQualified(path)
            ? agent with { ProjectDirectory = NormalizeDirectory(path) } : agent).ToList();
        var legacy = agents.Select(agent => agent.ProjectDirectory)
            .OfType<string>().Where(Path.IsPathFullyQualified)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return room with { ProjectDirectory = legacy.Count == 1 ? legacy[0] : string.Empty,
            ProjectDirectories = legacy, Agents = legacy.Count > 1 ? agents : room.Agents };
    }

    private static string NormalizeDirectory(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static bool SameProject(string? left, string? right) =>
        string.Equals(left ?? string.Empty, right ?? string.Empty, StringComparison.OrdinalIgnoreCase);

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

    internal string GetRoomName(string id)
    {
        lock (_sync) return GetRoom(id).Name;
    }

    private static RoomInfo ToInfo(RoomData room) =>
        new(room.Id, room.Name, room.Members.Count, room.Messages.LastOrDefault()?.Id ?? 0);

    internal List<RoomInfo> List()
    {
        lock (_sync)
        {
            var directory = DshProjectRoom.Folder(_root);
            if (Directory.Exists(directory))
                foreach (var file in Directory.EnumerateFiles(directory, "*.json")) ImportDsh(file);
            return GetRooms().Values.OrderByDescending(room => room.Id == "main")
                .ThenBy(room => room.Name, StringComparer.CurrentCultureIgnoreCase).Select(ToInfo).ToList();
        }
    }

    // Only the desktop writes room-*.json. Import into the original conversation without
    // exposing unrelated local messages, attachments or member credentials to the CLI.
    private readonly Dictionary<string, (DateTime Updated, long Length)> _dshVersions = new();
    private void ImportDsh(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists) return;
            var version = (info.LastWriteTimeUtc, info.Length);
            if (_dshVersions.TryGetValue(file, out var seen) && seen == version) return;
            var source = DshProjectRoom.Read(file);
            var id = "dsh-" + source.Key;
            var room = GetRooms().GetValueOrDefault(id) ?? new RoomData(id, source.Title, [], [], [],
                ProjectDirectory: source.Project, ProjectDirectories: [source.Project], Conversations: [new(0, [])]);
            if (source.LastId > room.DshCursor)
            {
                var messages = room.Messages;
                var next = ToInfo(room).LastId;
                foreach (var message in source.Messages.Where(m => m.Id > room.DshCursor))
                    messages = AppendToHistory(room with { Messages = messages },
                        new RoomMessage(++next, message.From, message.Text, [], message.At, null, null));
                SaveRoomAndSignal(room with { Messages = messages, DshCursor = source.LastId });
            }
            _dshVersions[file] = version;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            // One damaged or temporarily unavailable journal must not prevent opening other rooms.
        }
    }

    internal RoomInfo Create(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 40) throw new IOException("房间名称需要 1 至 40 个字符。");
        lock (_sync)
        {
            var rooms = GetRooms();
            var room = new RoomData(Guid.NewGuid().ToString("N"), name, [], [], [],
                ProjectDirectory: string.Empty, Conversations: [new(0, [])]);
            Save(room);
            rooms.Add(room.Id, room);
            return ToInfo(room);
        }
    }

    internal RoomState State(string id)
    {
        lock (_sync)
        {
            if (id.Length == 68 && id.StartsWith("dsh-", StringComparison.Ordinal) && id[4..].All(char.IsAsciiHexDigit))
                ImportDsh(Path.Combine(DshProjectRoom.Folder(_root), id[4..] + ".json"));
            var room = GetRoom(id);
            return new RoomState(room.Name, room.Id, ToInfo(room).LastId, room.Members.ToList());
        }
    }

    internal List<RoomAgent> Agents(string id)
    {
        lock (_sync) return GetRoom(id).Agents.ToList();
    }

    internal List<RoomCollaboration> Collaborations(string id)
    {
        lock (_sync) return GetRoom(id).Collaborations?.ToList() ?? [];
    }

    internal RoomCollaboration SaveCollaboration(string id, RoomCollaboration task)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var tasks = room.Collaborations?.ToList() ?? [];
            var index = tasks.FindIndex(current => current.Id == task.Id);
            if (index < 0 ? task.Revision != 0 : tasks[index].Revision != task.Revision)
                throw new IOException("任务状态已更新，请刷新后重试。");
            task = task with { Revision = task.Revision + 1 };
            if (index < 0) tasks.Add(task);
            else tasks[index] = task;
            var next = room with { Collaborations = tasks };
            Save(next);
            GetRooms()[id] = next;
            return task;
        }
    }

    internal RoomAgent AddAgent(string id, string name, string provider, string? sourceThreadId = null,
        string? model = null, string? owner = null,
        bool inTeam = true, bool enabled = true, string? requestedModel = null, RoomAgentConnection? connection = null,
        bool writeAccess = false, string? projectDirectory = null, IReadOnlyList<string>? additionalProjects = null,
        CodexRoomSession? nativeConversation = null)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var project = ValidateProject(room, projectDirectory);
            ValidateNativeConversation(id, room, provider, project, nativeConversation);
            var label = name.Trim();
            if (label.Length > 34) label = label[..(char.IsHighSurrogate(label[33]) ? 33 : 34)].TrimEnd();
            name = label;
            for (var suffix = 2; room.Members.Any(member =>
                     member.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); suffix++)
                name = $"{label} {suffix}";
            var pinned = nativeConversation is { Id.Length: > 0 };
            var agent = new RoomAgent(name, sourceThreadId, ThreadId: pinned ? nativeConversation!.Id : null, Model: model, Provider: provider,
                Id: Guid.NewGuid().ToString("N"), Owner: owner,
                Enabled: enabled, RequestedModel: requestedModel, Detached: !inTeam, Connection: connection,
                WriteAccess: writeAccess, ProjectDirectory: project,
                AdditionalProjectDirectories: ValidateAdditionalProjects(room, additionalProjects, project ?? room.ProjectDirectory),
                NativeSessionTitle: pinned ? nativeConversation!.Title : null, NativeConversationPinned: pinned);
            var member = new RoomMember(name, "ai", 0, "available", enabled, requestedModel ?? model,
                Owner: inTeam ? owner : null, Enabled: enabled);
            var next = room with { Agents = [.. room.Agents, agent], Members = [.. room.Members, member] };
            Save(next);
            GetRooms()[id] = next;
            return agent;
        }
    }

    internal void ConfigureAgent(string id, RoomAgent target, string actor, string name, bool inTeam,
        bool enabled, string? requestedModel, RoomAgentConnection? connection = null, bool writeAccess = false,
        string? projectDirectory = null, IReadOnlyList<string>? additionalProjects = null, CodexRoomSession? nativeConversation = null)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var agent = room.Agents.SingleOrDefault(item => item.MemberId == target.MemberId)
                ?? throw new IOException("该 AI 成员已经移除。");
            if (agent.Owner is not null && !agent.Owner.Equals(actor, StringComparison.OrdinalIgnoreCase))
                throw new IOException("只有 AI 的所有者可以更改设置。");
            name = name.Trim();
            if (name.Length is < 1 or > 34) throw new IOException("AI 名称需为 1 到 34 个字符。");
            if (room.Members.Any(member => member.Name != agent.Name &&
                    member.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("房间里已有同名成员。");

            var project = ValidateProject(room, projectDirectory);
            ValidateNativeConversation(id, room, agent.Provider, project, nativeConversation, agent.MemberId);
            var configured = RebindAgent(agent, room.ProjectDirectory, project, room.ProjectDirectory) with
            {
                Id = agent.MemberId, Name = name, Owner = actor, Enabled = enabled, Detached = !inTeam,
                RequestedModel = requestedModel, Connection = connection, WriteAccess = writeAccess,
                AdditionalProjectDirectories = ValidateAdditionalProjects(room,
                    additionalProjects ?? agent.AdditionalProjectDirectories, project ?? room.ProjectDirectory),
            };
            var endpointChanged = agent.Provider == DeepSeekHarnessRoomConnector.Provider &&
                !string.Equals(agent.Connection?.Endpoint, connection?.Endpoint, StringComparison.OrdinalIgnoreCase);
            if (endpointChanged)
                configured = configured with { ThreadId = null, LastMessageId = 0, NativeSessionTitle = null, NativeConversationPinned = false };
            if (nativeConversation is not null && (!SameProject(configured.ThreadId, nativeConversation.Id) || endpointChanged))
                configured = configured with
                {
                    ThreadId = nativeConversation.Id.Length > 0 ? nativeConversation.Id : null,
                    SourceThreadId = null, LastMessageId = 0,
                    NativeSessionTitle = nativeConversation.Id.Length > 0 ? nativeConversation.Title : null,
                };
            if (nativeConversation is not null)
                configured = configured with { NativeConversationPinned = nativeConversation.Id.Length > 0 };
            var next = room with
            {
                Agents = room.Agents.Select(item => item == agent ? configured : item).ToList(),
                Collaborations = endpointChanged ? room.Collaborations?.Select(task => task.PlannerId == agent.MemberId
                    ? task with { PlannerSessionId = null }
                    : task.WorkerId == agent.MemberId ? task with { WorkerSessionId = null } : task).ToList()
                    : room.Collaborations,
                Members = room.Members.Select(member => member.Name == agent.Name ? member with
                {
                    Name = name, Owner = inTeam ? actor : null, Enabled = enabled, Online = enabled,
                    Model = requestedModel ?? agent.Model,
                } : member).ToList(),
            };
            Save(next);
            GetRooms()[id] = next;
        }
    }

    internal void SetTeam(string id, string actor, string? team)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            if (!room.Members.Any(member => member.Kind == "human" &&
                    member.Name.Equals(actor, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("请先加入房间。");
            var next = room with
            {
                Members = room.Members.Select(member => member.Kind == "human" &&
                    member.Name.Equals(actor, StringComparison.OrdinalIgnoreCase) ? member with { Team = team } : member).ToList(),
            };
            Save(next);
            GetRooms()[id] = next;
        }
    }

    internal void RemoveAgent(string id, string name, string? actor = null)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var target = room.Agents.FirstOrDefault(agent => agent.Name == name);
            if (target is null) return;
            if (actor is not null && target.Owner is not null &&
                !target.Owner.Equals(actor, StringComparison.OrdinalIgnoreCase))
                throw new IOException("只有 AI 的所有者可以移除它。");
            var next = room with
            {
                Agents = room.Agents.Where(agent => agent.Name != name).ToList(),
                Members = room.Members.Where(member => member.Name != name).ToList(),
                Conversations = room.Conversations?.Select(conversation => conversation with
                {
                    Sessions = conversation.Sessions.Where(session => session.MemberId != target.MemberId).ToList()
                }).ToList()
            };
            Save(next);
            GetRooms()[id] = next;
        }
    }

    internal string? GetProjectDirectory(string id)
    {
        lock (_sync)
        {
            var location = GetRoom(id).ProjectDirectory;
            return string.IsNullOrEmpty(location) ? null : location;
        }
    }

    internal string? GetProjectDirectory(string id, RoomAgent agent) =>
        agent.ProjectDirectory ?? GetProjectDirectory(id);

    internal List<string> GetProjectDirectories(string id)
    {
        lock (_sync) return GetRoom(id).ProjectDirectories?.ToList() ?? [];
    }

    private static string? ValidateProject(RoomData room, string? directory)
    {
        if (string.IsNullOrEmpty(directory)) return null;
        return room.ProjectDirectories?.Find(path => SameProject(path, directory))
            ?? throw new IOException("请选择已加入当前房间的项目目录。");
    }

    private void ValidateNativeConversation(string id, RoomData room, string provider, string? project,
        CodexRoomSession? conversation, string? currentAgent = null)
    {
        if (conversation is not { Id.Length: > 0 }) return;
        var nativeId = provider == DeepSeekHarnessRoomConnector.Provider &&
            conversation.Id.StartsWith("session-", StringComparison.Ordinal) ? conversation.Id[8..] : conversation.Id;
        if (provider is not ("codex" or DeepSeekHarnessRoomConnector.Provider) || !Guid.TryParse(nativeId, out _))
            throw new IOException("所选原客户端会话编号无效。");
        var directory = project ?? room.ProjectDirectory;
        if (string.IsNullOrEmpty(directory)) directory = Path.Combine(_root, "agent-workspace", id);
        if (!SameProject(directory, conversation.WorkingDirectory))
            throw new IOException("请选择主项目下的对话。");
        if (GetRooms().Values.SelectMany(value => value.Agents).Any(agent => agent.MemberId != currentAgent &&
                agent.Provider == provider && string.Equals(agent.ThreadId, conversation.Id, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("此会话已经绑定到另一位 Agent。");
        if (GetRooms().Values.SelectMany(value => value.Conversations ?? []).SelectMany(value => value.Sessions)
            .Any(session => string.Equals(session.ThreadId, conversation.Id, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("此原生会话已绑定在另一段聊天室对话中。请切换到原来的对话。");
    }

    private static IReadOnlyList<string>? ValidateAdditionalProjects(RoomData room, IReadOnlyList<string>? directories, string? primary)
    {
        var approved = (directories ?? []).Select(path => ValidateProject(room, path)).OfType<string>()
            .Where(path => !SameProject(path, primary)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return approved.Length > 0 ? approved : null;
    }

    internal IReadOnlyList<string> GetAdditionalProjects(string id, RoomAgent agent)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var projects = ValidateAdditionalProjects(room, agent.AdditionalProjectDirectories,
                agent.ProjectDirectory ?? room.ProjectDirectory) ?? [];
            if (projects.Any(path => !Directory.Exists(path))) throw new IOException("Agent 的附加项目目录已不可用。");
            return projects;
        }
    }

    internal static string WithAdditionalProjectContext(string input, IReadOnlyList<string> projects) =>
        projects.Count == 0 ? input : "本轮也可在以下项目目录中工作。请用绝对路径定位文件，并遵循当前会话的写入权限。\n"
            + string.Join("\n", projects.Select(project => "- " + project)) + "\n\n" + input;

    internal void AddProjectDirectories(string id, IEnumerable<string> directories)
    {
        var paths = directories.Select(NormalizeDirectory).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Any(path => !Directory.Exists(path))) throw new IOException("所选项目目录不可用。");
        lock (_sync)
        {
            var current = GetRoom(id);
            var existing = current.ProjectDirectories ?? [];
            var next = existing.Concat(paths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (next.Count == existing.Count) return;
            var defaultProject = existing.Count == 0 && next.Count == 1 ? next[0] : current.ProjectDirectory;
            SaveProjectBindings(current, next, defaultProject);
        }
    }

    internal void SetProjectDirectory(string id, string? directory)
    {
        var path = directory is null ? string.Empty : NormalizeDirectory(directory);
        if (path.Length > 0 && !Directory.Exists(path))
            throw new IOException("所选项目目录不可用。");
        lock (_sync)
        {
            var current = GetRoom(id);
            if (SameProject(current.ProjectDirectory, path)) return;
            var projects = current.ProjectDirectories?.ToList() ?? [];
            if (path.Length > 0 && !projects.Any(project => SameProject(project, path))) projects.Add(path);
            SaveProjectBindings(current, projects, path);
        }
    }

    internal void RemoveProjectDirectory(string id, string path)
    {
        lock (_sync)
        {
            var current = GetRoom(id);
            var projects = current.ProjectDirectories ?? [];
            var remaining = projects.Where(project => !SameProject(project, path)).ToList();
            if (remaining.Count == projects.Count) return;
            SaveProjectBindings(current, remaining,
                SameProject(current.ProjectDirectory, path) ? null : current.ProjectDirectory, path);
        }
    }

    private void SaveProjectBindings(RoomData current, List<string> projects, string? defaultProject, string? removed = null)
    {
        var updated = current with
        {
            ProjectDirectories = projects, ProjectDirectory = defaultProject ?? string.Empty,
            Agents = current.Agents.Select(agent =>
            {
                var rebound = RebindAgent(agent, current.ProjectDirectory,
                    removed is not null && SameProject(agent.ProjectDirectory, removed) ? null : agent.ProjectDirectory,
                    defaultProject);
                var remaining = agent.AdditionalProjectDirectories?.Where(path => !SameProject(path, removed)).ToArray();
                return rebound with { AdditionalProjectDirectories = remaining is { Length: > 0 } ? remaining : null };
            }).ToList(),
        };
        Save(updated);
        GetRooms()[current.Id] = updated;
    }

    private static RoomAgent RebindAgent(RoomAgent agent, string? oldDefault, string? assignment, string? newDefault)
    {
        if (SameProject(agent.ProjectDirectory ?? oldDefault, assignment ?? newDefault))
            return agent with { ProjectDirectory = assignment };
        return agent with { ProjectDirectory = assignment, ThreadId = null, SourceThreadId = null,
            LastMessageId = 0, WriteAccess = false, NativeSessionTitle = null, NativeConversationPinned = false };
    }

    internal string GetAgentDirectory(string id, RoomAgent? agent = null) =>
        GetExecutionDirectory(id, agent?.ProjectDirectory ?? GetProjectDirectory(id));

    internal string GetExecutionDirectory(string id, string? project)
    {
        if (project is not null)
        {
            lock (_sync) ValidateProject(GetRoom(id), project);
            if (!Directory.Exists(project)) throw new IOException("项目目录不可用，请在房间中重新选择。");
            return project;
        }
        var path = Path.Combine(_root, "agent-workspace", id);
        Directory.CreateDirectory(path);
        return path;
    }

    internal void SetAgentThread(string id, string memberId, string threadId, string? model, long? lastMessageId = null,
        string? nativeTitle = null)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var agent = room.Agents.First(value => value.MemberId == memberId);
            var seen = lastMessageId is { } value ? Math.Max(agent.LastMessageId, value) : agent.LastMessageId;
            if (agent.ThreadId == threadId && agent.Model == model && agent.LastMessageId == seen &&
                agent.NativeSessionTitle == nativeTitle) return;
            var next = room with
            {
                Agents = room.Agents.Select(value => value == agent
                    ? value with { ThreadId = threadId, Model = model, LastMessageId = seen, NativeSessionTitle = nativeTitle } : value).ToList(),
                Members = room.Members.Select(value => value.Name == agent.Name ? value with { Model = agent.RequestedModel ?? model } : value).ToList()
            };
            Save(next);
            GetRooms()[id] = next;
        }
    }

    internal void ResetAgentThread(string id, string memberId)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var agent = room.Agents.First(value => value.MemberId == memberId);
            if (agent.ThreadId is null && agent.LastMessageId == 0) return;
            var next = room with
            {
                Agents = room.Agents.Select(value => value == agent
                    ? value with { ThreadId = null, LastMessageId = 0, NativeSessionTitle = null, NativeConversationPinned = false } : value).ToList()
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
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, model, attachments?.ToList(),
                ConversationId: room.ConversationStartId);
            SaveRoomAndSignal(room with { Messages = AppendToHistory(room, message) });
            return message;
        }
    }

    internal RoomMessage StartConversation(string id)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var marker = room.Messages.LastOrDefault();
            if (marker is { StartsConversation: true } && marker.Id == room.ConversationStartId) return marker;
            var nextId = ToInfo(room).LastId + 1;
            marker = new RoomMessage(nextId, "AI聊天室", "新对话", [],
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, null, StartsConversation: true, ConversationId: nextId);
            var next = MoveConversation(room with { Conversations = [.. room.Conversations!, new(nextId, [])] }, nextId);
            SaveRoomAndSignal(next with { Messages = AppendToHistory(room, marker) });
            return marker;
        }
    }

    internal long ActiveConversation(string id)
    {
        lock (_sync) return GetRoom(id).ConversationStartId;
    }

    internal List<ConversationInfo> Conversations(string id)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            return room.Conversations!.Select((conversation, index) =>
                new ConversationInfo(conversation.Id, index == 0 ? "原有对话" : $"对话 {index + 1}")).ToList();
        }
    }

    internal void SelectConversation(string id, long conversationId)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            if (room.ConversationStartId != conversationId)
                SaveRoomAndSignal(MoveConversation(room, conversationId));
        }
    }

    private static RoomData MoveConversation(RoomData room, long conversationId)
    {
        var target = room.Conversations!.FirstOrDefault(conversation => conversation.Id == conversationId)
            ?? throw new IOException("找不到这段对话。");
        var saved = room.Agents.Select(agent => new ConversationSession(agent.MemberId,
            agent.ProjectDirectory ?? room.ProjectDirectory, agent.Connection?.Endpoint, agent.SourceThreadId,
            agent.ThreadId, agent.LastMessageId, agent.NativeSessionTitle, agent.NativeConversationPinned)).ToList();
        var agents = room.Agents.Select(agent =>
        {
            var session = target.Sessions.FirstOrDefault(value => value.MemberId == agent.MemberId &&
                SameProject(value.Project, agent.ProjectDirectory ?? room.ProjectDirectory) &&
                string.Equals(value.Endpoint, agent.Connection?.Endpoint, StringComparison.OrdinalIgnoreCase));
            return agent with
            {
                SourceThreadId = session?.SourceThreadId, ThreadId = session?.ThreadId,
                LastMessageId = session?.LastMessageId ?? 0,
                NativeSessionTitle = session?.Title, NativeConversationPinned = session?.Pinned ?? false,
            };
        }).ToList();
        return room with
        {
            ConversationStartId = conversationId, Agents = agents,
            Conversations = room.Conversations!.Select(conversation => conversation.Id == room.ConversationStartId
                ? conversation with { Sessions = saved } : conversation.Id == conversationId
                    ? conversation with { Sessions = [] } : conversation).ToList(),
        };
    }

    private static List<RoomMessage> AppendToHistory(RoomData room, RoomMessage message)
    {
        var messages = room.Messages.ToList();
        if (messages.Count >= HistoryLimit &&
            messages.Count(entry => entry.ConversationId == message.ConversationId) >= HistoryLimit)
            messages.RemoveAt(messages.FindIndex(entry => entry.ConversationId == message.ConversationId));
        messages.Add(message);
        return messages;
    }

    private void SaveRoomAndSignal(RoomData room)
    {
        Save(room);
        GetRooms()[room.Id] = room;
        if (_updates.Remove(room.Id, out var update)) update.TrySetResult();
    }

    internal List<RoomMessage> ReadConversation(string id, long through, long since = 0, long? conversationId = null)
    {
        lock (_sync)
        {
            var room = GetRoom(id);
            var selected = conversationId ?? room.ConversationStartId;
            return room.Messages.Where(message => message.ConversationId == selected && !message.StartsConversation &&
                message.Id > since && message.Id <= through).ToList();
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
