using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIMaster.Services;

internal static partial class Program
{
    private static async Task VerifyDshProjectsAsync()
    {
        await WithConnectionFixtureAsync("dsh-handoff", async (client, directory) =>
        {
            var connector = new CodexRoomConnector(client);
            var found = await connector.DiscoverAsync(CancellationToken.None, "G:/fixture");
            using var lookup = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "lookup.json")));
            Check(lookup.RootElement.GetProperty("useStateDbOnly").GetBoolean() &&
                lookup.RootElement.GetProperty("cwd").GetString() == "G:/fixture" &&
                found.Single().Id == "fixture-thread",
                "DSH uses the Codex project index and rejects unrelated results");
            var id = found.Single().Id;
            var sent = await connector.SendHandoffAsync("G:/fixture", id, "通信测试", CancellationToken.None);
            var reply = await connector.ReadHandoffAsync("G:/fixture", id, "turn-1", CancellationToken.None);
            using var turn = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "chat-turn.json")));
            Check(sent.Contains("thread=fixture-thread turn=turn-1") && reply.Contains("房间内的实际回复") &&
                turn.RootElement.GetProperty("sandboxPolicy").GetProperty("type").GetString() == "readOnly" &&
                turn.RootElement.GetProperty("threadId").GetString() == id &&
                Directory.GetFiles(directory, "*.requests").SelectMany(File.ReadAllLines).SequenceEqual(
                    ["thread/list", "thread/read", "thread/resume", "turn/start", "thread/read"]),
                "DSH sends one read-only message to the selected conversation and verifies its receipt");
            await connector.SendHandoffAsync("G:/fixture", id, "保存素材", CancellationToken.None, write: true);
            using var writable = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "chat-turn.json")));
            var policy = writable.RootElement.GetProperty("sandboxPolicy");
            Check(policy.GetProperty("type").GetString() == "workspaceWrite" &&
                !policy.GetProperty("networkAccess").GetBoolean() &&
                policy.GetProperty("writableRoots").EnumerateArray().Select(r => r.GetString()).SequenceEqual(["G:/fixture"]) &&
                writable.RootElement.GetProperty("threadId").GetString() == id &&
                writable.RootElement.GetProperty("input")[0].GetProperty("text").GetString()!.Contains("保存素材") &&
                !writable.RootElement.GetProperty("input")[0].GetProperty("text").GetString()!.Contains("只读"),
                "DSH writable handoffs grant only the verified project for the selected turn");
            await connector.SendHandoffAsync("G:/fixture", id, "检查素材", CancellationToken.None);
            using var next = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "chat-turn.json")));
            Check(next.RootElement.GetProperty("sandboxPolicy").GetProperty("type").GetString() == "readOnly" &&
                next.RootElement.GetProperty("input")[0].GetProperty("text").GetString()!.Contains("只读"),
                "DSH does not carry write permission over to the next Codex handoff");
            try
            {
                await connector.SendHandoffAsync("G:/elsewhere/fixture", id, "保存素材", CancellationToken.None, write: true);
                throw new Exception("write to another project was accepted");
            }
            catch (IOException ex) when (ex.Message.Contains("不匹配")) { }
            Check(Directory.GetFiles(directory, "*.requests").SelectMany(File.ReadAllLines).Count(m => m == "turn/start") == 3,
                "DSH blocks a cross-project write before turn/start");
            const string createdId = "00112233-4455-6677-8899-aabbccddeeff";
            var receipt = await connector.CreateHandoffAsync("G:/fixture", "素材制作", "生成贴图", CancellationToken.None, write: true);
            using var started = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "created.json")));
            using var titled = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "title.json")));
            using var submitted = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "chat-turn.json")));
            Check(started.RootElement.GetProperty("ephemeral").ValueKind == JsonValueKind.False &&
                started.RootElement.GetProperty("cwd").GetString() == "G:/fixture" &&
                titled.RootElement.GetProperty("threadId").GetString() == createdId &&
                titled.RootElement.GetProperty("name").GetString() == "DSH · 素材制作" &&
                submitted.RootElement.GetProperty("threadId").GetString() == createdId &&
                submitted.RootElement.GetProperty("sandboxPolicy").GetProperty("type").GetString() == "workspaceWrite" &&
                receipt.Contains("codex://threads/" + createdId) && receipt.Contains("turn=turn-1"),
                "DSH starts a named persistent project thread with a usable link and turn receipt");
            File.WriteAllText(Path.Combine(directory, "force-ephemeral"), "");
            try
            {
                await connector.CreateHandoffAsync("G:/fixture", "临时结果", "不应执行", CancellationToken.None);
                throw new Exception("transient Codex thread accepted");
            }
            catch (IOException ex) when (ex.Message.Contains("持久对话")) { }
            Check(Directory.GetFiles(directory, "*.requests").SelectMany(File.ReadAllLines).Count(m => m == "turn/start") == 4,
                "DSH rejects an ephemeral thread without submitting the task");
        });
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "dsh-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var first = Directory.CreateDirectory(Path.Combine(root, "one", "同名")).FullName;
            var second = Directory.CreateDirectory(Path.Combine(root, "two", "同名")).FullName;
            var idToCheck = Guid.NewGuid().ToString();
            var target = JsonSerializer.SerializeToElement(new { id = idToCheck, cwd = first, turns = Array.Empty<object>() });
            CodexRoomConnector.CheckHandoff(target, idToCheck, first, true);
            foreach (var candidate in new[]
            {
                target,
                JsonSerializer.SerializeToElement(new { id = idToCheck, cwd = second, turns = new[] { new { status = "inProgress" } } }),
                JsonSerializer.SerializeToElement(new { id = idToCheck, cwd = second, turns = new[] { new { status = "interrupted" } } }),
                JsonSerializer.SerializeToElement(new { id = "other-thread", cwd = second, turns = Array.Empty<object>() })
            })
            {
                try
                {
                    CodexRoomConnector.CheckHandoff(candidate, idToCheck, second, true);
                    throw new Exception("unsafe DSH destination accepted");
                }
                catch (IOException) { }
            }
            Check(true, "DSH refuses a different project, a busy or unresolved turn and an unexpected thread");
            var launcher = Path.Combine(root, "dsh.cmd");
            File.WriteAllText(launcher, """
                @echo off
                echo %* >> calls.txt
                echo {"type":"session","sessionId":"session-test"}
                echo {"type":"final","reason":{"kind":"completed"},"sessionId":"session-test","text":"reply"}
                """.ReplaceLineEndings("\r\n"));
            DshProjectRoom Open(string project, string topic = "测试") => DshProjectRoom.Open(root, project, topic);
            Task<string> Ask(DshProjectRoom room, bool write = false) =>
                room.AskAsync(root, "question", write, null, null, CancellationToken.None, launcher);
            var desktop = new LocalChatStore(root);
            var a = Open(first);
            var b = Open(second);
            Task<FileStream> waiting;
            using (a.Lock(root))
            {
                waiting = a.LockAsync(root, CancellationToken.None);
                Check(!waiting.IsCompleted, "DSH intervention waits for a progress snapshot to finish");
            }
            using (var held = await waiting)
                Check(held.CanWrite, "DSH control reacquires the lock after progress is saved");
            var live = Open(first, "可见进度") with { DesktopCursor = 10, PendingRequests = ["our-prompt", "steer"] };
            var batch = JsonSerializer.Deserialize<JsonElement>("""
                {"cursor":17,"items":[
                    {"seq":11,"type":"user/message","requestId":"our-prompt","text":"派发","time":200},
                    {"seq":12,"type":"step/start","step":2},
                    {"seq":13,"type":"tool/call","tool":"pwsh"},
                    {"seq":14,"type":"user/message","requestId":"manual","text":"补充要求","time":210},
                    {"seq":15,"type":"assistant/message","text":"收到","time":220},
                    {"seq":16,"type":"user/message","requestId":"steer","text":"更正","time":230},
                    {"seq":17,"type":"turn/end","reason":"cancelled"}]}
                """);
            var notices = new System.Collections.Generic.List<string>();
            var steps = new System.Collections.Generic.List<string>();
            live = DshDesktopTask.Merge(live, batch, notices.Add, steps.Add);
            Check(steps.SequenceEqual(["第 2 步", "调用 pwsh"]) && live.PendingRequests?.Length == 0,
                "DSH preserves short-lived progress and recognizes both Codex inputs in one update");
            live = DshDesktopTask.Merge(live, batch, notices.Add);
            Check(notices.Contains("调用 pwsh") && live.DesktopCursor == 17 && live.Messages.Count == 3 &&
                live.Messages[0].From == "用户" && live.Messages[1].Text == "收到" && live.Status == "已中断或停止",
                "DSH captures manual steering, public progress and cancellation without duplicating messages");
            Check(a.Key != b.Key && a.Key != Open(first, "other").Key &&
                a.Key == Open(first.ToUpperInvariant() + "\\.").Key, "DSH keys use the normalized path and topic");
            using (a.Lock(root))
            {
                try { await Ask(a); throw new Exception("same DSH task ran in parallel"); }
                catch (IOException ex) when (ex.Message.Contains("正在执行")) { }
                Check(await Ask(b) == "reply", "different DSH projects do not block each other");
            }
            await Ask(a, write: true);
            var id = "dsh-" + a.Key;
            Check(desktop.List().Count == 3 && desktop.GetProjectDirectory(id) == first &&
                desktop.Read(id, 0).Messages.Count == 2, "the desktop imports separate DSH projects");
            desktop.Append(id, "local", "private", [], null);
            var signal = desktop.Read(id, 3).Changed;
            await Ask(a);
            desktop.State(id);
            var calls = File.ReadAllLines(Path.Combine(first, "calls.txt"));
            Check(calls[0].Contains("--permission-mode workspace-write") &&
                calls[1].Contains("--permission-mode read-only") && calls[1].Contains("--session-id session-test") &&
                !File.ReadAllText(Path.Combine(second, "calls.txt")).Contains("--session-id"),
                "the DSH session resumes without carrying write access to the next request");
            Check(signal.IsCompleted && Open(first).Messages.Count == 4 && Open(second).Messages.Count == 2 &&
                Open(first, "other").Messages.Count == 0, "the desktop receives changes without leaking its local messages");
            var restarted = new LocalChatStore(root);
            restarted.List();
            Check(restarted.Read(id, 0).Messages.Count == 5 && restarted.Read(id, 3).Messages.Last().Text == "reply",
                "reopening AIMaster does not duplicate the DSH conversation");
            try
            {
                DeepSeekHarnessRoomConnector.CreateStartInfo(launcher, root, null, sessionId: "invalid & id");
                throw new Exception("unsafe session id accepted");
            }
            catch (IOException) { }
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
