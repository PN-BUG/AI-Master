using System.Collections.Concurrent;
using System.Text.Json;

namespace AIMaster.Dsh;

internal static class Mcp
{
    private static readonly object Project = new { type = "string", description = "当前项目的绝对根目录，禁止使用上级工作区代替。" };
    private static readonly object Topic = new { type = "string", description = "任务名，追问沿用同名，新任务换名。" };
    private static readonly object ProjectTopic = new { type = "object", additionalProperties = false,
        required = new[] { "project", "topic" }, properties = new { project = Project, topic = Topic } };
    private static readonly object[] Tools =
    [
        new {
            name = "dsh_ask",
            description = "派发 DSH 桌面可见任务并短暂等待。执行中应同步进展并循环 dsh_watch 至结束，不要重复派发。仅在获准实现时开启 write。",
            inputSchema = new {
                type = "object", additionalProperties = false, required = new[] { "project", "topic", "message" },
                properties = new { project = Project, topic = Topic, message = new { type = "string" },
                    write = new { type = "boolean", @default = false } }
            }
        },
        new { name = "dsh_watch", description = "读取新消息、进度和人工干预，最长观察 12 秒。执行中应继续调用，等待授权时通知用户。", inputSchema = ProjectTopic },
        new { name = "dsh_link", description = "将本机旧任务挂回 DSH 桌面项目，不重发任务。", inputSchema = ProjectTopic },
        new { name = "dsh_stop", description = "用户要求停止时中断当前 DSH 回合。保留已发生的修改及用户排队消息。", inputSchema = ProjectTopic },
        new {
            name = "dsh_steer", description = "向运行中的 DSH 任务补充或纠正指令，不改变权限。",
            inputSchema = new { type = "object", additionalProperties = false, required = new[] { "project", "topic", "message" },
                properties = new { project = Project, topic = Topic, message = new { type = "string" } } }
        },
        new {
            name = "dsh_history", description = "查看该项目同名任务最近 20 条 Codex 与 DSH 的消息，不启动模型。",
            inputSchema = new { type = "object", additionalProperties = false, required = new[] { "project", "topic" },
                properties = new { project = Project, topic = Topic } }
        },
        new {
            name = "dsh_topics", description = "只列出该项目已有的 DSH 任务名。",
            inputSchema = new { type = "object", additionalProperties = false, required = new[] { "project" },
                properties = new { project = Project } }
        }
    ];

    private static string Required(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new IOException($"缺少参数 {key}。");

    private static async Task<object> CallAsync(JsonElement parameters, CancellationToken ct, Action<string>? progress)
    {
        try
        {
            var args = parameters.GetProperty("arguments");
            var project = Required(args, "project");
            var text = Required(parameters, "name") switch
            {
                "dsh_ask" or "dsh_link" or "dsh_watch" or "dsh_steer" or "dsh_stop" or "dsh_history" =>
                    await Program.DispatchAsync(Required(parameters, "name")[4..], project, Required(args, "topic"),
                        args.TryGetProperty("message", out _) ? Required(args, "message") : null,
                        args.TryGetProperty("write", out var write) && write.GetBoolean(), ct, progress),
                "dsh_topics" => Program.Topics(project),
                _ => throw new IOException("未知工具。")
            };
            return new { content = new[] { new { type = "text", text } } };
        }
        catch (Exception ex)
        {
            return new { isError = true, content = new[] { new { type = "text", text = Program.Error(ex) } } };
        }
    }

    internal static async Task ServeAsync(CancellationToken stop)
    {
        var active = new ConcurrentDictionary<string, CancellationTokenSource>();
        var tasks = new List<Task>();
        void Send(object response) => Console.WriteLine(JsonSerializer.Serialize(response));

        async Task RespondAsync(JsonElement request, JsonElement id, string method)
        {
            var key = id.GetRawText();
            using var turn = CancellationTokenSource.CreateLinkedTokenSource(stop);
            if (!active.TryAdd(key, turn)) return;
            try
            {
                request.TryGetProperty("params", out var parameters);
                Action<string>? notify = null;
                if (method == "tools/call" && parameters.TryGetProperty("_meta", out var meta) &&
                    meta.TryGetProperty("progressToken", out var progressToken) &&
                    progressToken.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    var step = 0;
                    notify = message => Send(new { jsonrpc = "2.0", method = "notifications/progress",
                        @params = new { progressToken, progress = ++step, message } });
                }
                object? result = method switch
                {
                    "initialize" => new {
                        protocolVersion = Required(parameters, "protocolVersion"),
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = "aimaster-dsh", version = "2.0.0" },
                        instructions = "用 dsh_ask 派发桌面任务。执行中持续调用 dsh_watch，在 Codex 对话里同步关键进展、问题和结果。用户补充或要求停止时及时调用 dsh_steer 或 dsh_stop。不要使用 computer-use 代发。"
                    },
                    "ping" => new { },
                    "tools/list" => new { tools = Tools },
                    "tools/call" => await CallAsync(parameters, turn.Token, notify),
                    _ => null
                };
                if (result is null)
                    Send(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } });
                else Send(new { jsonrpc = "2.0", id, result });
            }
            catch (Exception)
            {
                Send(new { jsonrpc = "2.0", id, error = new { code = -32602, message = "Invalid params" } });
            }
            finally { active.TryRemove(key, out _); }
        }

        while (await Console.In.ReadLineAsync(stop) is { } line)
        {
            try
            {
                var request = JsonSerializer.Deserialize<JsonElement>(line);
                if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("method", out var method) ||
                    method.ValueKind != JsonValueKind.String) continue;
                if (request.TryGetProperty("id", out var id))
                {
                    tasks.RemoveAll(t => t.IsCompleted);
                    tasks.Add(RespondAsync(request, id, method.GetString()!));
                }
                else if (method.GetString() == "notifications/cancelled" && request.TryGetProperty("params", out var p) &&
                    p.ValueKind == JsonValueKind.Object && p.TryGetProperty("requestId", out var rid) &&
                    active.TryGetValue(rid.GetRawText(), out var token))
                {
                    try { token.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
            catch (JsonException)
            {
                Send(new { jsonrpc = "2.0", id = (object?)null, error = new { code = -32700, message = "Parse error" } });
            }
        }
        await Task.WhenAll(tasks);
    }
}
