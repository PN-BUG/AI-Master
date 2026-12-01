using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace AIMaster.Services;

internal sealed record CodexRoomSession(string Id, string Title, string WorkingDirectory);

/// <summary>Runs room agents on Codex App Server and maintains their conversation state.</summary>
internal sealed class CodexRoomConnector(CodexAppServerClient client)
{
    private static readonly Lazy<CodexRoomConnector> Production = new(() => new(AiManagerRuntime.Shared.Client));
    internal static CodexRoomConnector Shared => Production.Value;
    private readonly ConcurrentDictionary<(string Room, string Agent), SemaphoreSlim> _turns = new();

    internal async Task<List<CodexRoomSession>> DiscoverAsync(CancellationToken ct)
    {
        var response = await client.RequestAsync("thread/list", new JsonObject
        {
            ["limit"] = 100,
            ["sortKey"] = "updated_at",
            ["sourceKinds"] = new JsonArray("cli", "vscode", "exec", "appServer", "unknown"),
            ["modelProviders"] = new JsonArray()
        }, ct, TimeSpan.FromSeconds(25));
        var sessions = new List<CodexRoomSession>();
        if (!response.TryGetProperty("data", out var list) || list.ValueKind != JsonValueKind.Array) return sessions;
        foreach (var item in list.EnumerateArray())
        {
            var id = Read(item, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var cwd = Read(item, "cwd") ?? string.Empty;
            var title = Read(item, "name");
            if (string.IsNullOrWhiteSpace(title)) title = Read(item, "preview");
            if (string.IsNullOrWhiteSpace(title)) title = cwd.Length > 0 ? cwd : id;
            sessions.Add(new CodexRoomSession(id, title.ReplaceLineEndings(" "), cwd));
        }
        return sessions;
    }

    internal async Task ReplyAsync(LocalChatRoom room, RoomAgent target, RoomMessage prompt, CancellationToken ct)
    {
        var gate = _turns.GetOrAdd((room.Id, target.MemberId), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var agent = room.Store.Agents(room.Id).FirstOrDefault(value => value.MemberId == target.MemberId)
                ?? throw new IOException("此 Codex Agent 已移除。");
            var threadParams = new JsonObject
            {
                ["approvalPolicy"] = "never",
                ["sandbox"] = "read-only"
            };
            var existingThreadId = agent.ThreadId ?? agent.SourceThreadId;
            var method = "thread/start";
            if (!string.IsNullOrEmpty(existingThreadId))
            {
                method = agent.ThreadId is null ? "thread/fork" : "thread/resume";
                threadParams["threadId"] = existingThreadId;
                threadParams["excludeTurns"] = true;
            }
            if (agent.WorkingDirectory is { Length: > 0 } cwd) threadParams["cwd"] = cwd;
            else if (method == "thread/start") threadParams["cwd"] = room.Store.GetDefaultAgentDirectory();
            var response = await client.RequestAsync(method, threadParams, ct, TimeSpan.FromSeconds(45));
            var threadId = Read(response.GetProperty("thread"), "id")
                ?? throw new IOException("Codex 没有返回会话编号。");
            var model = Read(response, "model") ?? agent.Model;
            room.Store.SetAgentThread(room.Id, agent.MemberId, threadId, model);

            var input = new JsonArray();
            var text = prompt.Text.Length > 0 ? prompt.Text : "请查看这条消息附带的文件。";
            var recent = string.Join("\n", room.Store.Read(room.Id, 0).Messages
                .Where(message => message.Id < prompt.Id).TakeLast(8).Select(message => $"{message.From}: {message.Text}"));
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
            input.Insert(0, new JsonObject { ["type"] = "text", ["text"] = text });

            var reply = await RunTurnAsync(threadId, input, ct);
            room.Store.Append(room.Id, agent.Name, reply, [], null, model);
        }
        finally { gate.Release(); }
    }

    private async Task<string> RunTurnAsync(string threadId, JsonArray input, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var notifications = Channel.CreateUnbounded<(string Method, JsonElement Params)>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        void Observe(string method, JsonElement payload)
        {
            if (method is not ("item/completed" or "turn/completed") || Read(payload, "threadId") != threadId) return;
            notifications.Writer.TryWrite((method, payload.Clone()));
        }
        void Disconnected(Exception exception) => notifications.Writer.TryComplete(exception);
        client.NotificationReceived += Observe;
        client.ConnectionLost += Disconnected;
        string? turnId = null;
        try
        {
            var response = await client.RequestAsync("turn/start", new JsonObject
            {
                ["threadId"] = threadId,
                ["input"] = input,
                ["approvalPolicy"] = "never",
                ["sandboxPolicy"] = new JsonObject { ["type"] = "readOnly", ["networkAccess"] = false }
            }, deadline.Token);
            turnId = Read(response.GetProperty("turn"), "id") ?? throw new IOException("Codex 没有返回回复编号。");
            var answers = new List<(string Text, string? Phase)>();
            await foreach (var notification in notifications.Reader.ReadAllAsync(deadline.Token))
            {
                var payload = notification.Params;
                if (notification.Method == "item/completed")
                {
                    if (Read(payload, "turnId") == turnId && payload.TryGetProperty("item", out var item)
                        && Read(item, "type") == "agentMessage" && Read(item, "text") is { Length: > 0 } text)
                        answers.Add((text, Read(item, "phase")));
                    continue;
                }
                if (!payload.TryGetProperty("turn", out var turn) || Read(turn, "id") != turnId) continue;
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
            if (turnId is not null && client.IsConnected)
            {
                try
                {
                    await client.RequestAsync("turn/interrupt", new JsonObject
                    {
                        ["threadId"] = threadId, ["turnId"] = turnId
                    }, timeout: TimeSpan.FromSeconds(3));
                }
                catch (Exception ex) when (IsConnectorError(ex)) { }
            }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("等待 Codex 回复超时。");
        }
        finally
        {
            client.NotificationReceived -= Observe;
            client.ConnectionLost -= Disconnected;
        }
    }

    internal static bool IsConnectorError(Exception ex) =>
        ex is IOException or TimeoutException or InvalidOperationException or OperationCanceledException
            or System.ComponentModel.Win32Exception or System.Threading.Channels.ChannelClosedException
            or JsonException or KeyNotFoundException or UnauthorizedAccessException;

    private static string? Read(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
