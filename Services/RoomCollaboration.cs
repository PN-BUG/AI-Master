using System.Text;
using System.Text.Json;

namespace AIMaster.Services;

internal enum CollaborationPhase { Planning, Working, Consulting, WaitingForUser, Done, Stopped }

internal sealed record CollaborationEntry(DateTimeOffset When, string Actor, string Action, string Text)
{
    public string Caption => $"{When.ToLocalTime():HH:mm:ss} · {Actor} · {Action}";
}

internal sealed record RoomCollaboration(Guid Id, DateTimeOffset Created, string Goal, string Owner,
    string PlannerId, string PlannerName, string WorkerId, string WorkerName, string? Workspace)
{
    public CollaborationPhase Phase { get; init; } = CollaborationPhase.Planning;
    public string? ProjectDirectory { get; init; }
    public string? PlannerSessionId { get; init; }
    public string? WorkerSessionId { get; init; }
    public CollaborationPhase ReturnTo { get; init; }
    public string? Question { get; init; }
    public IReadOnlyList<string> Options { get; init; } = [];
    public IReadOnlyList<CollaborationEntry> History { get; init; } = [];
    public string? Error { get; init; }
    public int Turns { get; init; }
    public int Revision { get; init; }
    public bool Finished => Phase is CollaborationPhase.Done or CollaborationPhase.Stopped;
    public bool IsPlannerTurn => Phase is CollaborationPhase.Planning or CollaborationPhase.Consulting;

    public RoomCollaboration Record(string actor, string action, string text) => this with
    {
        History = [.. History, new CollaborationEntry(DateTimeOffset.Now, actor, action, text)]
    };

    public RoomCollaboration ApplyAnswer(string answer)
    {
        if (Phase != CollaborationPhase.WaitingForUser || string.IsNullOrWhiteSpace(answer) || answer.Length > 4000)
            throw new IOException("请提供有效的回答。");
        return Record(Owner, "回答", answer) with
        {
            Phase = ReturnTo, Question = null, Options = []
        };
    }
}

internal static class CollaborationProtocol
{
    internal const int MaximumTurns = 24;

    internal static string Request(RoomCollaboration task)
    {
        var request = new StringBuilder("你是聊天协作任务的成员。请推进当前阶段，最后只返回一个 JSON 对象，不要添加 JSON 之外的正文。\n");
        request.AppendLine(task.Phase switch
        {
            CollaborationPhase.Planning => """
                你是规划者。给实现者可执行的计划和验收条件，用 {"action":"plan","text":"计划与验收条件"}。只有确实需要用户决定时才用 clarify。
                """,
            CollaborationPhase.Consulting => """
                你是规划者。回答实现者最新的问题，用 {"action":"answer","text":"答复或更新后的计划"}。如果需要用户决定，使用 clarify。
                """,
            CollaborationPhase.Working when task.Workspace is not null => """
                你是实现者。请在已授权的当前工作目录中落实计划。读取现有改动，避免重复执行已经完成的步骤。实际完成后用
                {"action":"done","text":"实际改动、验证结果和未解决事项"}。需要规划者指导时用
                {"action":"ask_planner","text":"具体问题、已经完成的改动和相关背景"}。实现者必须把需要用户的决定转给规划者。
                """,
            CollaborationPhase.Working => """
                你是实现者。本次任务仅交付文字或代码内容。可交付时用 {"action":"done","text":"完整交付内容和验证情况"}。
                遇到计划中的问题，用 {"action":"ask_planner","text":"具体问题及背景"}。实现者必须把需要用户的决定转给规划者。
                """,
            _ => throw new IOException("当前任务阶段无法启动 AI。")
        });
        if (task.IsPlannerTurn)
            request.AppendLine("""需要用户决定时用 {"action":"clarify","text":"一个明确的问题","options":["选项一（推荐）","选项二"]}。用户始终可以自己填写答案。""");
        request.AppendLine("\n任务目标").AppendLine(task.Goal).AppendLine("\n以下是既有任务记录，供参考：");
        foreach (var entry in task.History)
            request.AppendLine($"{entry.Actor} / {entry.Action}").AppendLine(Clip(entry.Text, 6500));
        return request.ToString();
    }

    internal static RoomCollaboration ApplyReply(RoomCollaboration task, string reply)
    {
        if (reply.Length > 160_000) throw new IOException("AI 的任务回复过长，请缩小任务范围。");
        reply = reply.Trim();
        if (reply.StartsWith("\u0060\u0060\u0060", StringComparison.Ordinal) && reply.EndsWith("\u0060\u0060\u0060", StringComparison.Ordinal))
        {
            var newline = reply.IndexOf('\n');
            if (newline >= 0 && newline < reply.Length - 3) reply = reply[(newline + 1)..^3].Trim();
        }

        using var parsed = JsonDocument.Parse(reply);
        var root = parsed.RootElement;
        var action = Read(root, "action");
        var text = Read(root, "text");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 48_000)
            throw new IOException("AI 没有提供有效的任务结果。");
        var actor = task.IsPlannerTurn ? task.PlannerName : task.WorkerName;
        var next = task with { Turns = task.Turns + 1, Error = null };
        return (task.Phase, action) switch
        {
            (CollaborationPhase.Planning, "plan") =>
                next.Record(actor, "交付计划", text) with { Phase = CollaborationPhase.Working },
            (CollaborationPhase.Working, "ask_planner") =>
                next.Record(actor, "向规划者提问", text) with { Phase = CollaborationPhase.Consulting },
            (CollaborationPhase.Consulting, "answer") =>
                next.Record(actor, "给实现者答复", text) with { Phase = CollaborationPhase.Working },
            (CollaborationPhase.Planning or CollaborationPhase.Consulting, "clarify") =>
                next.Record(actor, "向你提问", text) with
                {
                    Phase = CollaborationPhase.WaitingForUser, ReturnTo = task.Phase, Question = text,
                    Options = ReadOptions(root)
                },
            (CollaborationPhase.Working, "done") =>
                next.Record(actor, "完成", text) with { Phase = CollaborationPhase.Done },
            _ => throw new IOException("AI 回复的操作不适用于当前阶段。")
        };
    }

    private static string? Read(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;

    private static IReadOnlyList<string> ReadOptions(JsonElement root)
    {
        if (!root.TryGetProperty("options", out var list) || list.ValueKind != JsonValueKind.Array) return [];
        return list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!.Trim()).Where(value => value.Length is > 0 and <= 140)
            .Distinct(StringComparer.Ordinal).Take(5).ToList();
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}
