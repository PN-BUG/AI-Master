using System.Text;
using System.Text.Json;
using AIMaster.Services;

namespace AIMaster.Dsh;

internal static class Program
{
    internal static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIMaster", "chat-rooms");

    private static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            if (args is ["mcp"])
                await Mcp.ServeAsync(stop.Token);
            else if (args is ["codex-list", _] or ["codex-send" or "codex-create", _, _] or
                ["codex-send" or "codex-create", _, _, "--write"] or ["codex-reply", _, _, _])
                Console.WriteLine(await DesktopAsync(args, stop.Token));
            else if (args is ["topics", var project])
                Console.WriteLine(Topics(project));
            else if (args is ["history" or "watch" or "stop" or "link" or "steer" or "ask", _, _] or ["ask", _, _, "--write"])
                Console.WriteLine(await DispatchAsync(args[0], args[1], args[2],
                    args[0] is "ask" or "steer" ? await Console.In.ReadToEndAsync(stop.Token) : null,
                    args.Length == 4, stop.Token, Console.Error.WriteLine));
            else
            {
                Console.Error.WriteLine("AIMaster.Dsh mcp | topics <project> | history|link|watch|stop <project> <topic> | ask|steer <project> <topic> [--write] < prompt.txt | codex-list <project> | codex-create <project> <topic> [--write] < message.txt | codex-send <project> <thread> [--write] < message.txt | codex-reply <project> <thread> <turn>");
                return 2;
            }
            return 0;
        }
        catch (TimeoutException) when (args.Length > 0 && args[0] is "codex-list" or "codex-send" or "codex-create" or "codex-reply")
        {
            Console.Error.WriteLine(args[0] switch
            {
                "codex-list" => "查询当前项目的 Codex 对话索引超时。尚未发送消息，请勿改用临时子任务代发。",
                "codex-reply" => "查询 Codex 回执超时。请保留 thread 和 turn，稍后再查，勿重复发送。",
                _ => "连接 Codex 目标对话超时。请先核对原对话，勿重复发送。"
            });
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Error(ex));
            return 1;
        }
    }

    private static async Task<string> DesktopAsync(string[] args, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(args[1]) || !Directory.Exists(args[1]))
            throw new IOException("需要有效的项目绝对路径。");
        var project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1]));
        // A desktop launcher can predate the user's CODEX_HOME migration.
        // Respect explicit process settings and only fill in a missing value.
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CODEX_HOME")) &&
            Environment.GetEnvironmentVariable("CODEX_HOME", EnvironmentVariableTarget.User) is { Length: > 0 } home &&
            Path.IsPathFullyQualified(home) && Directory.Exists(home))
            Environment.SetEnvironmentVariable("CODEX_HOME", home);
        await using var client = new CodexAppServerClient();
        var rooms = new CodexRoomConnector(client);
        if (args[0] == "codex-list")
            return JsonSerializer.Serialize((await rooms.DiscoverAsync(ct, project))
                .Select(s => new { thread = s.Id, title = s.Title[..Math.Min(100, s.Title.Length)] }),
                new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(12));
        if (args[0] == "codex-create")
            return await rooms.CreateHandoffAsync(project, args[2], await Console.In.ReadToEndAsync(ct), deadline.Token,
                write: args.Length == 4);
        if (!Guid.TryParseExact(args[2], "D", out var thread)) throw new IOException("Codex 对话编号无效。");
        if (args[0] == "codex-reply") return await rooms.ReadHandoffAsync(project, thread.ToString(), args[3], ct);
        return await rooms.SendHandoffAsync(project, thread.ToString(), await Console.In.ReadToEndAsync(ct), deadline.Token,
            write: args is ["codex-send", _, _, "--write"]);
    }

    internal static string Error(Exception ex) => ex switch
    {
        OperationCanceledException => "已取消。",
        System.Net.Http.HttpRequestException => "DSH 桌面连接断开。请先查进度，勿重复派发。",
        IOException or UnauthorizedAccessException => ex.Message,
        _ => $"无法完成 DSH 请求（{ex.GetType().Name}）。"
    };

    internal static string History(string project, string topic)
    {
        var room = DshProjectRoom.Open(Root, project, topic);
        return room.LastId == 0 ? "这个任务暂无记录。" : string.Join("\n", room.Messages.TakeLast(20)
            .Select(m => $"[{DateTimeOffset.FromUnixTimeMilliseconds(m.At).ToLocalTime():g}] {m.From}：{m.Text}"));
    }

    internal static string Topics(string project)
    {
        var path = DshProjectRoom.Open(Root, project, "main").Project;
        var folder = DshProjectRoom.Folder(Root);
        var topics = new List<string>();
        if (Directory.Exists(folder))
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
            {
                try
                {
                    var room = DshProjectRoom.Read(file);
                    if (LocalChatStore.SameProject(path, room.Project)) topics.Add(room.Topic);
                }
                catch (Exception ex) when (ex is IOException or JsonException) { }
            }
        return topics.Count == 0 ? "此项目暂无任务。" : string.Join("\n", topics.Order());
    }

    internal static async Task<string> DispatchAsync(string action, string project, string topic, string? message,
        bool write, CancellationToken ct, Action<string>? progress)
    {
        var room = DshProjectRoom.Open(Root, project, topic);
        using var desktop = DeepSeekHarnessWebRoomConnector.TryOpenDesktop();
        if (action == "history")
        {
            if (desktop != null && room.DesktopCursor != null)
            {
                try { await new DshDesktopTask(Root, desktop).RunAsync(room, "sync", null, false, ct); }
                catch (Exception ex) when (ex is IOException or System.Net.Http.HttpRequestException)
                { return "未同步桌面，以下是本机缓存。\n" + History(project, topic); }
            }
            return (desktop == null ? "DSH 离线，以下是本机缓存。\n" : "") + History(project, topic);
        }
        if (desktop == null) throw new IOException("未连接 DSH 桌面插件。请启动 DeepSeek Harness，未派发后台任务。");
        return await new DshDesktopTask(Root, desktop).RunAsync(room, action, message, write, ct, progress);
    }
}
