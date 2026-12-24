using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace AIMaster.Services;

internal sealed record CodexRoomSession(string Id, string Title, string WorkingDirectory);

/// <summary>Runs room agents on Codex App Server and maintains their conversation state.</summary>
internal sealed class CodexRoomConnector(CodexAppServerClient client, bool preferDesktop = false,
    TimeSpan? inactivityTimeout = null)
{
    private static readonly Lazy<CodexRoomConnector> Production = new(() => new(AiManagerRuntime.Shared.RoomClient, preferDesktop: true));
    internal static CodexRoomConnector Shared => Production.Value;
    internal bool UsingSharedDaemon => client.UsingSharedDaemon;
    internal Task ReconnectAsync(CancellationToken ct) => client.ReconnectAsync(ct);
    private readonly ConcurrentDictionary<(string Room, string Agent), SemaphoreSlim> _turns = new();
    private readonly TimeSpan _inactivityTimeout = inactivityTimeout ?? TimeSpan.FromMinutes(15);

    internal async Task<List<RoomModelOption>> ListModelsAsync(CancellationToken ct)
    {
        var options = new List<RoomModelOption>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var parameters = new JsonObject { ["limit"] = 100, ["includeHidden"] = false };
            if (cursor is not null) parameters["cursor"] = cursor;
            var response = await client.RequestAsync("model/list", parameters, ct, TimeSpan.FromSeconds(8));
            options.AddRange(RoomModelOption.ReadCatalog(response, "model", "displayName"));
            cursor = Read(response, "nextCursor");
        }
        while (!string.IsNullOrEmpty(cursor) && cursors.Add(cursor));
        return options;
    }

    internal async Task<List<CodexRoomSession>> DiscoverAsync(CancellationToken ct, string? project = null)
    {
        var filter = new JsonObject
        {
            ["limit"] = 100,
            ["sortKey"] = "updated_at",
            ["sourceKinds"] = new JsonArray("cli", "vscode", "exec", "appServer", "unknown"),
            ["modelProviders"] = new JsonArray()
        };
        if (project != null)
        {
            // The normal list can repair JSONL history for every result. A large
            // project can exhaust the DSH deadline before we get a single title.
            filter["cwd"] = project;
            filter["useStateDbOnly"] = true;
        }
        var response = await client.RequestAsync("thread/list", filter, ct, TimeSpan.FromSeconds(25));
        var sessions = new List<CodexRoomSession>();
        if (!response.TryGetProperty("data", out var list) || list.ValueKind != JsonValueKind.Array) return sessions;
        foreach (var item in list.EnumerateArray())
        {
            var id = Read(item, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var cwd = Read(item, "cwd") ?? string.Empty;
            if (project != null && !SameDirectory(project, cwd)) continue;
            var title = Read(item, "name");
            if (string.IsNullOrWhiteSpace(title)) title = Read(item, "preview");
            if (string.IsNullOrWhiteSpace(title)) title = cwd.Length > 0 ? cwd : id;
            sessions.Add(new CodexRoomSession(id, title.ReplaceLineEndings(" "), cwd));
        }
        return sessions;
    }

    private static bool SameDirectory(string project, string? cwd) =>
        !string.IsNullOrWhiteSpace(cwd) && Path.IsPathFullyQualified(cwd) &&
        LocalChatStore.SameProject(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)));

    // DSH handoffs must reach this exact desktop conversation. Never fork or resume elsewhere.
    internal static void CheckHandoff(JsonElement thread, string id, string project, bool sending)
    {
        if (Read(thread, "id") != id || !SameDirectory(project, Read(thread, "cwd")))
            throw new IOException("Codex 对话与 DSH 当前项目不匹配。");
        if (!sending) return;
        var turns = Property(thread, "turns");
        if (turns.ValueKind != JsonValueKind.Array ||
            Read(Property(thread, "status"), "type") == "active" ||
            turns.EnumerateArray().Any(turn => Read(turn, "status") == "inProgress") ||
            (turns.GetArrayLength() > 0 && Read(turns[turns.GetArrayLength() - 1], "status") == "interrupted" &&
             Property(turns[turns.GetArrayLength() - 1], "completedAt").ValueKind != JsonValueKind.Number))
            throw new IOException("目标对话正在运行或状态不明，未发送。");
    }

    private static JsonArray HandoffInput(string message, bool write)
    {
        if (string.IsNullOrWhiteSpace(message) || message.Length > 100000)
            throw new IOException("请提供 1 至 100000 个字符的消息。");
        var instruction = write
            ? "来自 DSH 的项目任务。本轮可在当前项目内完成用户授权的文件修改或素材制作。遵守项目约定，不转派。请返回实际交付路径、验证结果和未完成项。"
            : "来自 DSH 的项目消息。请只读回复，不修改文件、不构建、不转派。";
        return new JsonArray(new JsonObject { ["type"] = "text", ["text"] = instruction + "\n\n" + message });
    }

    internal async Task<string> CreateHandoffAsync(string project, string topic, string message, CancellationToken ct,
        bool write = false)
    {
        topic = topic.Trim();
        if (topic.Length is < 1 or > 64 || topic.Any(char.IsControl))
            throw new IOException("任务名应为 1 至 64 个可打印字符。");
        var input = HandoffInput(message, write);
        var title = "DSH · " + topic;
        var result = await client.RequestAsync("thread/start", new JsonObject
        {
            ["cwd"] = project, ["ephemeral"] = false, ["approvalPolicy"] = "never",
            ["sandbox"] = write ? "workspace-write" : "read-only"
        }, ct, TimeSpan.FromSeconds(45));
        var thread = Property(result, "thread");
        var id = Read(thread, "id");
        if (id == null || !Guid.TryParseExact(id, "D", out _) ||
            Property(thread, "ephemeral").ValueKind != JsonValueKind.False ||
            !SameDirectory(project, Read(thread, "cwd")))
            throw new IOException("Codex 未确认本项目的持久对话，未发送任务。");
        // Some versions only materialize a rollout after the first turn starts.
        async Task<bool> SetTitleAsync()
        {
            try
            {
                await client.RequestAsync("thread/name/set", new JsonObject { ["threadId"] = id, ["name"] = title },
                    ct, TimeSpan.FromSeconds(6));
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsConnectorError(ex)) { return false; }
        }
        var named = await SetTitleAsync();
        var receipt = await RunHandoffAsync(project, id, input, ct, write ? [project] : []);
        if (!named) named = await SetTitleAsync();
        return (named ? title : "对话标题未设置，请凭编号查找") + "\n" + receipt;
    }

    private async Task<string> RunHandoffAsync(string project, string threadId, JsonArray input, CancellationToken ct,
        string[] roots)
    {
        string? accepted = null;
        try
        {
            var answer = await RunTurnAsync(threadId, input, null, project, ct, roots, onAccepted: id => accepted = id);
            return $"已完成 thread={threadId} turn={accepted}\ncodex://threads/{threadId}\n{answer}";
        }
        catch (Exception ex) when (IsConnectorError(ex))
        {
            throw new IOException(accepted == null
                ? $"未取得回执，请核对 thread={threadId}，勿自动重发。"
                : $"已提交但未取得最终回复，请查回执 thread={threadId} turn={accepted}，勿自动重发。", ex);
        }
    }

    internal async Task<string> SendHandoffAsync(string project, string threadId, string message, CancellationToken ct,
        bool write = false)
    {
        var input = HandoffInput(message, write);
        CheckHandoff(await ReadDesktopHistoryAsync(threadId, ct, timeoutSeconds: 25), threadId, project, true);
        string[] roots = write ? [project] : [];
        using var desktop = await CodexDesktopRoomClient.TryOpenAsync(threadId, null, ct);
        if (desktop is null)
        {
            // Recent desktop versions have no follower pipe. Resume only the existing ID
            // and keep stdio alive until completion. Do not persist a sandbox override.
            var resumed = await client.RequestAsync("thread/resume", new JsonObject
            {
                ["threadId"] = threadId, ["excludeTurns"] = false
            }, ct, TimeSpan.FromSeconds(45));
            CheckHandoff(resumed.GetProperty("thread"), threadId, project, true);
            return await RunHandoffAsync(project, threadId, input, ct, roots);
        }
        try
        {
            var turn = await desktop.StartAsync(threadId, TurnParameters(threadId, input, null, project, roots), ct);
            return $"Codex 已接收，尚未确认完成。thread={threadId} turn={turn}\ncodex://threads/{threadId}";
        }
        catch (Exception ex) when (IsConnectorError(ex))
        {
            throw new IOException("未取得 Codex 回执，送达状态未知。请先核对原对话，勿自动重发。", ex);
        }
    }

    internal async Task<string> ReadHandoffAsync(string project, string threadId, string turnId, CancellationToken ct)
    {
        var thread = await ReadDesktopHistoryAsync(threadId, ct, timeoutSeconds: 25);
        CheckHandoff(thread, threadId, project, false);
        var turn = FindTurn(thread, turnId);
        return Read(turn, "status") switch
        {
            "completed" => "已完成\n" + ReadDesktopReply(turn),
            "inProgress" => "已接收，正在处理。",
            "interrupted" when Property(turn, "completedAt").ValueKind != JsonValueKind.Number =>
                "该回合尚无结束记录，可能仍在另一客户端处理中。请稍后查询，勿自动重发。",
            "failed" or "interrupted" => "该回合失败或中断，没有完成回复。",
            _ => "暂时未查到该回合，请核对回执，勿自动重发。"
        };
    }

    internal async Task ReplyAsync(LocalChatRoom room, RoomAgent target, RoomMessage prompt, CancellationToken ct,
        Action<string>? progress = null, Action? sessionReady = null)
    {
        var gate = _turns.GetOrAdd((room.Id, target.MemberId), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var agent = room.Store.Agents(room.Id).FirstOrDefault(value => value.MemberId == target.MemberId)
                ?? throw new IOException("此 Codex Agent 已移除。");
            var writable = agent.WriteAccess && room.Store.GetProjectDirectory(room.Id, agent) is not null;
            var cwd = room.Store.GetAgentDirectory(room.Id, agent);
            var extra = room.Store.GetAdditionalProjects(room.Id, agent);
            var roots = writable ? new[] { cwd }.Concat(extra).ToArray() : [];
            var input = BuildInput(room, prompt, extra);
            if (agent.ThreadId is { Length: > 0 } savedThread &&
                await TryDesktopTurnAsync(savedThread, input, agent.RequestedModel, cwd, roots, progress, ct) is { } desktopReply)
            {
                ct.ThrowIfCancellationRequested();
                room.Store.Append(room.Id, agent.Name, desktopReply, [], null, agent.RequestedModel ?? agent.Model);
                return;
            }

            var threadParams = new JsonObject
            {
                ["approvalPolicy"] = "never",
                ["sandbox"] = writable ? "workspace-write" : "read-only"
            };
            var existingThreadId = agent.ThreadId ?? agent.SourceThreadId;
            var method = "thread/start";
            if (!string.IsNullOrEmpty(existingThreadId))
            {
                method = agent.ThreadId is null ? "thread/fork" : "thread/resume";
                threadParams["threadId"] = existingThreadId;
                threadParams["excludeTurns"] = true;
            }
            threadParams["cwd"] = cwd;
            var response = await client.RequestAsync(method, threadParams, ct, TimeSpan.FromSeconds(45));
            var threadId = Read(response.GetProperty("thread"), "id")
                ?? throw new IOException("Codex 没有返回会话编号。");
            if (agent.NativeConversationPinned && !string.Equals(agent.ThreadId, threadId, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Codex 未返回指定对话，消息未发送。");
            var model = agent.RequestedModel ?? Read(response, "model") ?? agent.Model;
            var title = agent.NativeSessionTitle;
            if (preferDesktop && method == "thread/start")
            {
                title = $"AI聊天室 · {room.Store.GetRoomName(room.Id)} · {agent.Name}";
                try
                {
                    await client.RequestAsync("thread/name/set", new JsonObject { ["threadId"] = threadId, ["name"] = title },
                        ct, TimeSpan.FromSeconds(3));
                }
                catch (Exception ex) when (IsConnectorError(ex) && !ct.IsCancellationRequested) { title = null; }
            }
            room.Store.SetAgentThread(room.Id, agent.MemberId, threadId, model, nativeTitle: title);
            sessionReady?.Invoke();

            var reply = await RunAppServerTurnAsync(threadId, input, agent.RequestedModel, cwd, ct,
                roots, progress);
            ct.ThrowIfCancellationRequested();
            room.Store.Append(room.Id, agent.Name, reply, [], null, model);
        }
        finally { gate.Release(); }
    }

    private static JsonArray BuildInput(LocalChatRoom room, RoomMessage prompt, IReadOnlyList<string> extra)
    {
            var input = new JsonArray();
            var text = prompt.Text.Length > 0 ? prompt.Text : "请查看这条消息附带的文件。";
            var recent = string.Join("\n", room.Store.ReadConversation(room.Id, prompt.Id - 1, conversationId: prompt.ConversationId)
                .TakeLast(8).Select(message => $"{message.From}: {message.Text}"));
            if (recent.Length > 6000) recent = recent[^6000..];
            if (recent.Length > 0) text = $"房间最近的消息（供参考）：\n{recent}\n\n当前消息：\n{text}";
            foreach (var attachment in prompt.Attachments ?? [])
            {
                var path = room.Store.AttachmentPath(attachment.Location);
                if (!File.Exists(path)) throw new IOException($"找不到附件 {attachment.Name}。");
                if (attachment.IsImage)
                    input.Add(new JsonObject { ["type"] = "localImage", ["path"] = path });
                else
                    text += $"\n附件 {attachment.Name}：{path}";
            }
            input.Insert(0, new JsonObject { ["type"] = "text", ["text"] = LocalChatStore.WithAdditionalProjectContext(text, extra) });
            return input;
    }

    internal async Task<string> RunCollaborationAsync(LocalChatRoom room, RoomAgent agent, string input, string? projectDirectory,
        string? authorizedDirectory, CancellationToken ct, Action<string>? progress = null,
        string? sessionId = null, Action<string>? sessionReady = null)
    {
        var cwd = room.Store.GetExecutionDirectory(room.Id, projectDirectory);
        var allowEdits = authorizedDirectory is not null;
        if (allowEdits && !LocalChatStore.SameProject(authorizedDirectory, projectDirectory))
            throw new IOException("房间项目目录已变更，请在任务卡重新确认修改权限。");
        var extra = room.Store.GetAdditionalProjects(room.Id, agent).Where(path => !LocalChatStore.SameProject(path, projectDirectory)).ToArray();
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = LocalChatStore.WithAdditionalProjectContext(input, extra) });
        // Task authorization applies only to the project explicitly chosen in the task.
        string[] roots = allowEdits ? [cwd] : [];
        if (sessionId is not null && await TryDesktopTurnAsync(sessionId, content, agent.RequestedModel, cwd, roots, progress, ct)
                is { } desktopReply) return desktopReply;
        var parameters = new JsonObject
        {
            ["cwd"] = cwd,
            ["approvalPolicy"] = "never",
            ["sandbox"] = allowEdits ? "workspace-write" : "read-only",
        };
        if (sessionId is not null)
        {
            parameters["threadId"] = sessionId;
            parameters["excludeTurns"] = true;
        }
        var start = await client.RequestAsync(sessionId is null ? "thread/start" : "thread/resume",
            parameters, ct, TimeSpan.FromSeconds(45));
        var threadId = Read(start.GetProperty("thread"), "id") ?? throw new IOException("Codex 没有返回任务会话编号。");
        sessionReady?.Invoke(threadId);
        return await RunAppServerTurnAsync(threadId, content, agent.RequestedModel, cwd, ct, roots, progress);
    }

    private async Task<string> RunAppServerTurnAsync(string threadId, JsonArray input, string? model, string cwd,
        CancellationToken ct, string[] writableRoots, Action<string>? progress)
    {
        try { return await RunTurnAsync(threadId, input, model, cwd, ct, writableRoots, progress); }
        finally
        {
            if (preferDesktop && client.IsConnected)
            {
                try
                {
                    await client.RequestAsync("thread/unsubscribe", new JsonObject { ["threadId"] = threadId },
                        timeout: TimeSpan.FromSeconds(2));
                }
                catch (Exception ex) when (IsConnectorError(ex)) { }
            }
        }
    }

    private static JsonObject TurnParameters(string threadId, JsonArray input, string? model, string cwd, string[] roots)
    {
        var parameters = new JsonObject
        {
            ["threadId"] = threadId, ["input"] = input, ["cwd"] = cwd, ["approvalPolicy"] = "never",
            ["sandboxPolicy"] = roots.Length == 0
                ? new JsonObject { ["type"] = "readOnly", ["networkAccess"] = false }
                : new JsonObject
                {
                    ["type"] = "workspaceWrite",
                    ["writableRoots"] = new JsonArray(roots.Select(root => (JsonNode?)JsonValue.Create(root)).ToArray()),
                    ["networkAccess"] = false, ["excludeTmpdirEnvVar"] = true, ["excludeSlashTmp"] = true,
                }
        };
        if (!string.IsNullOrWhiteSpace(model)) parameters["model"] = model;
        return parameters;
    }

    private async Task<string?> TryDesktopTurnAsync(string threadId, JsonArray input, string? model, string cwd,
        string[] roots, Action<string>? progress, CancellationToken ct)
    {
        if (!preferDesktop) return null;
        using var desktop = await CodexDesktopRoomClient.TryOpenAsync(threadId, () =>
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"codex://threads/{threadId}")
                { UseShellExecute = true });
        }, ct);
        if (desktop is null) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_inactivityTimeout);
        var run = deadline.Token;
        var thread = await ReadDesktopHistoryAsync(threadId, run);
        if (!LocalChatStore.SameProject(Read(thread, "cwd"), cwd))
            throw new IOException("Codex 桌面会话的工作目录已变化，请检查该 Agent 的项目设置。");
        if (Property(thread, "turns") is { ValueKind: JsonValueKind.Array } previous &&
            previous.EnumerateArray().Any(turn => Read(turn, "status") == "inProgress"))
            throw new IOException("这个 Codex 桌面会话正在回复其他消息。");
        string? turnId = null;
        try
        {
            run.ThrowIfCancellationRequested();
            turnId = await desktop.StartAsync(threadId, TurnParameters(threadId, input, model, cwd, roots), CancellationToken.None);
            deadline.CancelAfter(_inactivityTimeout);
            progress?.Invoke("\n▸ 已发送到 Codex 桌面会话");
            string? lastSnapshot = null;
            while (true)
            {
                run.ThrowIfCancellationRequested();
                thread = await ReadDesktopHistoryAsync(threadId, run);
                var turn = FindTurn(thread, turnId);
                if (Read(turn, "status") is "completed") return ReadDesktopReply(turn);
                if (Read(turn, "status") is "failed" or "interrupted")
                    throw new IOException("Codex 桌面没有完成回复。");
                if (turn.ValueKind == JsonValueKind.Object)
                {
                    var snapshot = turn.GetRawText();
                    if (snapshot != lastSnapshot)
                    {
                        lastSnapshot = snapshot;
                        deadline.CancelAfter(_inactivityTimeout);
                    }
                }
                await Task.Delay(750, run);
            }
        }
        catch (OperationCanceledException ex)
        {
            if (turnId is null && !run.IsCancellationRequested)
                throw new IOException("Codex 桌面尚未确认发送。请在原会话核对。", ex);
            if (turnId is not null)
            {
                try
                {
                    using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    thread = await ReadDesktopHistoryAsync(threadId, cancel.Token);
                    var status = Read(FindTurn(thread, turnId), "status");
                    if (status == "inProgress") await desktop.InterruptAsync(threadId, turnId, cancel.Token);
                    else if (status is not ("completed" or "failed" or "interrupted"))
                        throw new IOException("无法确认 Codex 桌面中正在运行的回合。");
                }
                catch (Exception error) when (IsConnectorError(error)) { throw new RoomAgentInterruptException(error); }
            }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("Codex 桌面长时间没有新的进展，等待回复超时。");
        }
    }

    private async Task<JsonElement> ReadDesktopHistoryAsync(string threadId, CancellationToken ct, int timeoutSeconds = 6)
    {
        var result = await client.RequestAsync("thread/read", new JsonObject { ["threadId"] = threadId, ["includeTurns"] = true },
            ct, TimeSpan.FromSeconds(timeoutSeconds));
        return Property(result, "thread");
    }

    private static JsonElement FindTurn(JsonElement thread, string id) =>
        Property(thread, "turns") is { ValueKind: JsonValueKind.Array } turns
            ? turns.EnumerateArray().FirstOrDefault(turn => Read(turn, "id") == id) : default;

    private static string ReadDesktopReply(JsonElement turn)
    {
        if (Property(turn, "items") is { ValueKind: JsonValueKind.Array } items)
        {
            var answers = items.EnumerateArray().Where(item => Read(item, "type") == "agentMessage")
                .Select(item => (Text: Read(item, "text"), Phase: Read(item, "phase"))).Where(item => !string.IsNullOrWhiteSpace(item.Text))
                .ToList();
            var final = answers.Where(item => item.Phase != "commentary").ToList();
            if (final.Count == 0) final = answers;
            if (final.Count > 0) return string.Join("\n\n", final.Select(item => item.Text));
        }
        throw new IOException("Codex 桌面没有返回文字回复。");
    }

    private static JsonElement Property(JsonElement root, string name) => RoomExternalHttp.Property(root, name);

    private async Task<string> RunTurnAsync(string threadId, JsonArray input, string? model, string cwd, CancellationToken ct,
        string[] roots, Action<string>? progress = null, Action<string>? onAccepted = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var notifications = Channel.CreateUnbounded<(string Method, JsonElement Params)>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        void Observe(string method, JsonElement payload)
        {
            if (Read(payload, "threadId") != threadId) return;
            if (method is not ("item/started" or "item/completed" or "item/agentMessage/delta" or
                "item/reasoning/summaryTextDelta" or "item/reasoning/textDelta" or "item/plan/delta" or
                "item/commandExecution/outputDelta" or "item/fileChange/outputDelta" or "item/mcpToolCall/progress" or
                "thread/tokenUsage/updated" or "turn/completed")) return;
            notifications.Writer.TryWrite((method, payload.Clone()));
        }
        void Disconnected(Exception exception) => notifications.Writer.TryComplete(exception);
        client.NotificationReceived += Observe;
        client.ConnectionLost += Disconnected;
        string? turnId = null;
        var turnFinished = false;
        try
        {
            var turnParams = TurnParameters(threadId, input, model, cwd, roots);
            deadline.Token.ThrowIfCancellationRequested();
            // Retain the response ID if the user cancels while turn/start is in flight.
            var response = await client.RequestAsync("turn/start", turnParams, timeout: TimeSpan.FromSeconds(15));
            turnId = Read(response.GetProperty("turn"), "id") ?? throw new IOException("Codex 没有返回回复编号。");
            onAccepted?.Invoke(turnId);
            deadline.Token.ThrowIfCancellationRequested();
            deadline.CancelAfter(_inactivityTimeout);
            var answers = new List<(string Text, string? Phase)>();
            await foreach (var notification in notifications.Reader.ReadAllAsync(deadline.Token))
            {
                var payload = notification.Params;
                if (notification.Method != "turn/completed")
                {
                    if (Read(payload, "turnId") != turnId) continue;
                    deadline.CancelAfter(_inactivityTimeout);
                }
                if (notification.Method is "item/reasoning/summaryTextDelta" or "item/reasoning/textDelta" or "item/plan/delta")
                {
                    if (Read(payload, "delta") is { Length: > 0 } delta) progress?.Invoke(delta);
                    continue;
                }
                if (notification.Method == "item/started")
                {
                    if (progress is not null && payload.TryGetProperty("item", out var started) &&
                        DescribeProgressItem(started) is { Length: > 0 } line)
                        progress("\n▸ " + line);
                    continue;
                }
                if (notification.Method == "item/completed")
                {
                    if (payload.TryGetProperty("item", out var item)
                        && Read(item, "type") == "agentMessage" && Read(item, "text") is { Length: > 0 } text)
                    {
                        var phase = Read(item, "phase");
                        answers.Add((text, phase));
                        if (phase == "commentary") progress?.Invoke("\n▸ " + text);
                    }
                    continue;
                }
                if (notification.Method != "turn/completed") continue;
                if (!payload.TryGetProperty("turn", out var turn) || Read(turn, "id") != turnId) continue;
                turnFinished = true;
                deadline.Token.ThrowIfCancellationRequested();
                if (Read(turn, "status") != "completed")
                    throw new IOException(turn.TryGetProperty("error", out var error)
                        ? Read(error, "message") ?? "Codex 没有完成回复。" : "Codex 没有完成回复。");
                if (answers.Count == 0 && turn.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    foreach (var item in items.EnumerateArray())
                        if (Read(item, "type") == "agentMessage" && Read(item, "text") is { Length: > 0 } text)
                            answers.Add((text, Read(item, "phase")));
                var selected = answers.Where(answer => answer.Phase != "commentary").Select(answer => answer.Text).ToList();
                if (selected.Count == 0) selected.AddRange(answers.Select(answer => answer.Text));
                return selected.Count > 0 ? string.Join("\n\n", selected) : throw new IOException("Codex 没有返回文字回复。");
            }
            throw new IOException("Codex 连接已断开。");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (turnId is not null && !turnFinished)
            {
                try
                {
                    if (!client.IsConnected) throw new IOException("Codex App Server 连接已关闭。");
                    await client.RequestAsync("turn/interrupt", new JsonObject
                    {
                        ["threadId"] = threadId, ["turnId"] = turnId
                    }, timeout: TimeSpan.FromSeconds(3));
                }
                catch (Exception ex) when (IsConnectorError(ex))
                {
                    if (ct.IsCancellationRequested) throw new RoomAgentInterruptException(ex);
                }
            }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("Codex 长时间没有新的进展，等待回复超时。");
        }
        catch (TimeoutException ex) when (ct.IsCancellationRequested && turnId is null)
        {
            throw new RoomAgentInterruptException(ex);
        }
        finally
        {
            client.NotificationReceived -= Observe;
            client.ConnectionLost -= Disconnected;
        }
    }

    private static string? DescribeProgressItem(JsonElement item) => Read(item, "type") switch
    {
        "commandExecution" => Read(item, "command") is { Length: > 0 } command
            ? "运行命令：" + Clip(command, 140) : "运行命令",
        "mcpToolCall" => "调用工具：" + (Read(item, "tool") ?? "…"),
        "fileChange" => "修改文件",
        "plan" => "更新计划",
        _ => null,
    };

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max] + "…";

    internal static bool IsConnectorError(Exception ex) =>
        ex is IOException or TimeoutException or InvalidOperationException or OperationCanceledException
            or System.ComponentModel.Win32Exception or System.Threading.Channels.ChannelClosedException
            or JsonException or KeyNotFoundException or UnauthorizedAccessException;

    private static string? Read(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}

internal sealed class RoomAgentInterruptException(Exception inner)
    : IOException("Codex 未确认中断，请在原客户端查看任务状态。", inner);
