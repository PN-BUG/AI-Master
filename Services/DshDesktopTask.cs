using System.Text.Json;

namespace AIMaster.Services;

// DSH owns the turn. A watcher can disconnect or restart without ending the user's work.
internal sealed class DshDesktopTask(string root, DeepSeekHarnessWebRoomConnector client)
{
    private static string? Text(JsonElement value, string key) => RoomExternalHttp.Text(value, key);
    private static JsonElement Field(JsonElement value, string key) => RoomExternalHttp.Property(value, key);
    private static bool Pending(JsonElement state) => Field(state, "pendingInput") is
        { ValueKind: JsonValueKind.Array } pending && pending.GetArrayLength() != 0;
    private static bool Busy(JsonElement state) => Field(state, "running").GetBoolean() || Pending(state) ||
        (Field(state, "queue") is { ValueKind: JsonValueKind.Array } queue && queue.GetArrayLength() != 0);

    internal async Task<string> RunAsync(DshProjectRoom key, string action, string? message, bool write,
        CancellationToken ct, Action<string>? progress = null)
    {
        if (action is ("ask" or "steer") && (string.IsNullOrWhiteSpace(message) || message.Length > 100000))
            throw new IOException("请提供 1 至 100000 个字符的消息。");
        var start = DateTime.UtcNow;
        long since = key.LastId;
        var first = true;
        // Some clients don't request MCP progress notifications. Include recent steps
        // in the tool response even if the whole turn finishes before the first poll.
        var steps = new Queue<string>();
        void ReportStep(string step)
        {
            if (steps.Count == 8) steps.Dequeue();
            steps.Enqueue(step);
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            DshProjectRoom room;
            bool busy, pending;
            using (await key.LockAsync(root, ct))
            {
                room = DshProjectRoom.Open(root, key.Project, key.Topic);
                if (first) since = room.LastId;
                if (room.DesktopCursor == null)
                {
                    if (action is not ("ask" or "link") || action == "link" && room.Session == null)
                        throw new IOException("没有已连接的桌面会话。旧任务请先用 dsh_link 接入。");
                    room = await ConnectAsync(room, ct);
                    progress?.Invoke($"DSH · {room.DesktopTitle}");
                }
                var sessionId = room.Session!;
                if (first) await VerifyProjectAsync(room.Project, sessionId, ct);
                var state = await client.RequestAsync("session/state", new { sessionId }, ct);
                busy = Busy(state);
                pending = Pending(state);
                var cursor = Field(state, "cursor").GetInt64();
                if (cursor < room.DesktopCursor) throw new IOException("DSH 会话历史已变化，请核对原对话。");
                if (cursor > room.DesktopCursor)
                {
                    var update = await client.RequestAsync("aimaster/activity",
                        new { sessionId, afterSeq = room.DesktopCursor }, ct);
                    room = Merge(room, update, progress, ReportStep);
                    room.Save(root);
                    if (room.DesktopCursor > cursor)
                    {
                        state = await client.RequestAsync("session/state", new { sessionId }, ct);
                        busy = Busy(state);
                        pending = Pending(state);
                    }
                }

                if (first && action is ("ask" or "steer" or "stop"))
                {
                    if (action == "ask" && busy)
                        throw new IOException("DSH 正在执行。请用 dsh_watch 查看、dsh_steer 补充要求或 dsh_stop 停止。");
                    if (action != "ask" && !Field(state, "running").GetBoolean() && !pending)
                        throw new IOException("当前没有运行中的任务，未发送干预指令。");
                    if (action == "stop")
                    {
                        var stopped = await client.RequestAsync("session/cancel", new { sessionId }, ct);
                        if (Field(stopped, "accepted").ValueKind != JsonValueKind.True)
                            throw new IOException("DSH 没有确认停止请求。");
                        room.Append("Codex", "已请求停止当前回合。");
                        room = room with { Status = "已请求停止，等待确认" };
                    }
                    else
                    {
                        if (action == "ask") await SetPermissionAsync(sessionId, write, ct);
                        var prefix = action == "steer" ? "【Codex · 补充要求】" :
                            $"【Codex · {(write ? "项目可写" : "只读")}】请直接处理本轮任务，勿转派。请用简短文字同步关键进度和最终结果。\n";
                        var requestId = Guid.NewGuid().ToString();
                        var result = await client.RequestAsync("session/prompt", new
                        {
                            sessionId, requestId, mode = action == "steer" ? "steer" : "queue",
                            content = new[] { new { type = "text", text = prefix + message } }
                        }, ct);
                        if (Field(result, "accepted").ValueKind != JsonValueKind.True)
                            throw new IOException("DSH 没有确认接收消息，请先核对原会话。");
                        room.Append("Codex", prefix + message);
                        room = room with
                        {
                            PendingRequests = [.. (room.PendingRequests ?? []).Append(requestId).TakeLast(64)],
                            Status = action == "steer" ? "已提交补充要求" : "已接收"
                        };
                    }
                    room.Save(root);
                    progress?.Invoke(room.Status!);
                    busy = true;
                    pending = false;
                }
            }

            // Never hold the project lock while waiting: another tool call can steer or stop.
            var elapsed = DateTime.UtcNow - start;
            var duration = action switch { "ask" => 8, "watch" => 12, "stop" => 4, _ => 0 };
            if (duration == 0 || !busy || pending || elapsed.TotalSeconds >= duration ||
                action == "watch" && room.LastId > since && elapsed.TotalSeconds >= 2)
            {
                var status = pending ? "等待你在 DSH 中回答问题或处理授权" :
                    busy ? "执行中 · " + room.Status : "空闲 · " + room.Status;
                var output = room.Messages.Where(m => m.Id > since && m.From != "Codex").ToList();
                if (output.Count == 0 && !busy && action == "watch")
                    output = room.Messages.TakeLast(3).ToList();
                var lines = output.Select(m => $"{m.From}：{m.Text}");
                var summary = steps.Count == 0 ? "" : string.Join(" → ", steps) + "\n";
                return $"{room.DesktopTitle} · {status}\n{room.Session}\n" + summary + string.Join("\n", lines) +
                    (busy && !pending ? "\n请报告进度并继续 dsh_watch，不要重复派发。" : "");
            }
            first = false;
            await Task.Delay(900, ct);
        }
    }

    private async Task<DshProjectRoom> ConnectAsync(DshProjectRoom room, CancellationToken ct)
    {
        var registered = await client.RequestAsync("workspace/create", new { path = room.Project }, ct);
        var workspaceId = Text(Field(registered, "workspace"), "workspaceId") ?? throw new IOException("缺少 DSH 项目编号。");
        var sessionId = room.Session;
        var title = $"Codex · {room.Topic} · {room.Key[..6]}";
        if (sessionId == null)
        {
            var created = await client.RequestAsync("session/create", new { workspaceId }, ct);
            sessionId = Text(created, "sessionId") ?? throw new IOException("缺少 DSH 会话编号。");
            room = room with { Session = sessionId };
            room.Save(root);
            await client.RequestAsync("session/rename", new { sessionId, title }, ct);
        }
        else
        {
            var view = await VerifyProjectAsync(room.Project, sessionId, ct);
            title = Text(view, "title") ?? title;
            var attachment = await client.RequestAsync("aimaster/attach", new { sessionId, workspaceId }, ct);
            if (Field(attachment, "attached").ValueKind != JsonValueKind.True)
                throw new IOException("未能把原会话挂到项目下，未重复派发。");
        }
        var state = await client.RequestAsync("session/state", new { sessionId }, ct);
        var linked = room with { DesktopCursor = Field(state, "cursor").GetInt64(), DesktopTitle = title, Status = "已连接桌面" };
        linked.Save(root);
        return linked;
    }

    private async Task<JsonElement> VerifyProjectAsync(string project, string sessionId, CancellationToken ct)
    {
        var result = await client.RequestAsync("session/projections", new { sessionId }, ct);
        var view = Field(result, "values");
        var path = Text(view, "workingDirectory");
        if (path == null || !Path.IsPathFullyQualified(path) ||
            !LocalChatStore.SameProject(project, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))))
            throw new IOException("DSH 桌面会话目录不匹配，已停止操作。");
        return view;
    }

    private async Task SetPermissionAsync(string sessionId, bool write, CancellationToken ct)
    {
        var preset = write ? "workspace-write" : "read-only";
        var result = await client.InvokeAsync("commands/execute", new
        {
            agentId = sessionId, line = $"/permission {preset}", submittedAttachments = Array.Empty<object>()
        }, ct);
        var projection = await client.RequestAsync("session/projections", new { sessionId }, ct);
        if (Text(Field(result, "result"), "kind") != "success" ||
            Text(Field(Field(projection, "values"), "permissions"), "currentValue") != preset)
            throw new IOException("DSH 未确认当前项目权限，未派发。");
    }

    internal static DshProjectRoom Merge(DshProjectRoom room, JsonElement update, Action<string>? progress,
        Action<string>? reportStep = null)
    {
        var cursor = Field(update, "cursor").GetInt64();
        if (cursor <= room.DesktopCursor) return room;
        var status = room.Status;
        var requests = new List<string>(room.PendingRequests ?? []);
        foreach (var item in Field(update, "items").EnumerateArray())
        {
            if (Field(item, "seq").GetInt64() <= room.DesktopCursor) continue;
            var text = Text(item, "text");
            switch (Text(item, "type"))
            {
                case "turn/start": status = "开始处理"; break;
                case "step/start": status = $"第 {Field(item, "step")} 步"; reportStep?.Invoke(status); break;
                case "tool/call": status = $"调用 {Text(item, "tool")}"; reportStep?.Invoke(status); break;
                case "user/message":
                    if (Text(item, "requestId") is { } id && requests.Remove(id)) continue;
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    room.Append("用户", text, Field(item, "time").GetInt64());
                    status = "收到 DSH 桌面补充消息";
                    break;
                case "assistant/message":
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    room.Append("DSH", text, Field(item, "time").GetInt64());
                    status = "DSH：" + text[..Math.Min(text.Length, 180)];
                    break;
                case "turn/end":
                    status = Text(item, "reason") switch
                    {
                        "completed" => "已完成",
                        "error" => "执行失败，请检查 DSH",
                        _ => "已中断或停止"
                    };
                    room.Append("AIMaster", status);
                    break;
                default: continue;
            }
            progress?.Invoke(status);
        }
        return room with { DesktopCursor = cursor, Status = status, PendingRequests = requests.ToArray() };
    }
}
