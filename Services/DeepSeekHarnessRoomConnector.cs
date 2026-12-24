using System.ComponentModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AIMaster.Services;

internal static class DeepSeekHarnessRoomConnector
{
    internal const string Provider = "deepseek-harness";
    internal const string DisplayName = "DeepSeek Harness";
    private const string GoOverlay = """
        - id: agent-default-model
          config:
            provider: opencode-go
            model: deepseek-v4.1-flash
        - id: llm-pi-ai
          config:
            providers:
              opencode-go:
                apiKeyEnv: OPENCODE_GO_API_KEY

        """;
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly ConcurrentDictionary<(LocalChatStore Store, string Room, string Agent), SemaphoreSlim> Turns = new();

    internal static string? FindLauncher(string? configured = null)
    {
        configured ??= Environment.GetEnvironmentVariable("AIMASTER_DSH_LAUNCHER");
        if (configured is not null)
            return IsLauncherFile(configured) && File.Exists(configured) ? configured : null;
        var searchPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var entry in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            foreach (var name in new[] { "dsh.exe", "dsh.cmd" })
            {
                var path = Path.Combine(directory, name);
                if (File.Exists(path)) return path;
            }
        }

        foreach (var process in Process.GetProcessesByName(DeepSeekDesktopApp.ProcessName))
        {
            using (process)
            {
                try
                {
                    var directory = Path.GetDirectoryName(process.MainModule?.FileName);
                    if (directory is null) continue;
                    var path = Path.Combine(directory, "resources", "runtime", "cli", "bin", "dsh.cmd");
                    if (File.Exists(path)) return path;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
        }
        return null;
    }

    internal static bool IsLauncherFile(string path) => Path.IsPathFullyQualified(path) &&
        Path.GetFileName(path) is { } filename &&
        (filename.Equals("dsh.cmd", StringComparison.OrdinalIgnoreCase) ||
         filename.Equals("dsh.exe", StringComparison.OrdinalIgnoreCase));

    internal static async Task ReplyAsync(LocalChatRoom room, RoomAgent agent, RoomMessage prompt, string? deepSeekKey,
        string? openCodeGoKey, CancellationToken ct, Action<string>? progress = null, Action? sessionReady = null)
    {
        var gate = Turns.GetOrAdd((room.Store, room.Id, agent.MemberId), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var current = room.Store.Agents(room.Id).FirstOrDefault(member => member.MemberId == agent.MemberId)
                ?? throw new IOException("此 DeepSeek Harness Agent 已移除。");
            await ReplyCoreAsync(room, current, prompt, deepSeekKey, openCodeGoKey, ct, progress, sessionReady);
        }
        finally { gate.Release(); }
    }

    private static async Task ReplyCoreAsync(LocalChatRoom room, RoomAgent agent, RoomMessage prompt, string? deepSeekKey,
        string? openCodeGoKey, CancellationToken ct, Action<string>? progress, Action? sessionReady)
    {
        var directory = room.Store.GetAgentDirectory(room.Id, agent);
        var allowWrites = agent.WriteAccess && room.Store.GetProjectDirectory(room.Id, agent) is not null;
        var extra = room.Store.GetAdditionalProjects(room.Id, agent);
        var task = LocalChatStore.WithAdditionalProjectContext(BuildPrompt(room, agent, prompt), extra);
        var sessionId = string.IsNullOrWhiteSpace(agent.ThreadId) ? null : agent.ThreadId;
        void PublishSession(string id)
        {
            room.Store.SetAgentThread(room.Id, agent.MemberId, id, agent.RequestedModel ?? agent.Model);
            sessionReady?.Invoke();
        }
        using var client = agent.Connection is { Endpoint: not null } web
            ? new DeepSeekHarnessWebRoomConnector(web) : DeepSeekHarnessWebRoomConnector.TryOpenDesktop();
        if (client is not null)
        {
            var title = agent.NativeSessionTitle ??
                DeepSeekHarnessWebRoomConnector.SessionTitle(room.Store.GetRoomName(room.Id), agent.Name);
            string? webSession = sessionId;
            var reply = await client.GenerateAsync(directory, title, sessionId, task, allowWrites, id =>
            {
                webSession = id;
                room.Store.SetAgentThread(room.Id, agent.MemberId, id, agent.RequestedModel ?? agent.Model, nativeTitle: title);
                sessionReady?.Invoke();
            }, progress, ct, nameExisting: agent.NativeSessionTitle is null, additionalWritableRoots: extra);
            ct.ThrowIfCancellationRequested();
            room.Store.SetAgentThread(room.Id, agent.MemberId, webSession!, agent.RequestedModel ?? agent.Model, prompt.Id, title);
            room.Store.Append(room.Id, agent.Name, reply, [], null, agent.RequestedModel ?? DisplayName);
            return;
        }
        HarnessOutput output;
        try
        {
            output = await GenerateCoreAsync(directory, task, deepSeekKey, openCodeGoKey, ct,
                agent.Connection?.LauncherPath, sessionId, allowWrites, progress, PublishSession);
        }
        catch (HarnessSessionMismatchException) when (sessionId is not null && !agent.NativeConversationPinned)
        {
            // The native client moved to another working directory or preset. Start a fresh
            // native session from the room context instead of stranding the agent.
            room.Store.ResetAgentThread(room.Id, agent.MemberId);
            sessionId = null;
            output = await GenerateCoreAsync(directory, task, deepSeekKey, openCodeGoKey, ct,
                agent.Connection?.LauncherPath, null, allowWrites, progress, PublishSession);
        }
        catch (HarnessSessionMismatchException)
        {
            throw new IOException("Harness 无法继续指定对话，请检查项目与客户端连接。");
        }

        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(output.Reply))
            throw new IOException(DescribeFailure(output.ErrorCode, output.ExitCode, !string.IsNullOrWhiteSpace(openCodeGoKey)));
        var nativeSession = string.IsNullOrWhiteSpace(output.SessionId) ? sessionId : output.SessionId;
        if (!string.IsNullOrWhiteSpace(nativeSession))
            room.Store.SetAgentThread(room.Id, agent.MemberId, nativeSession, agent.RequestedModel ?? agent.Model,
                prompt.Id);
        room.Store.Append(room.Id, agent.Name, output.Reply!, [], null, agent.RequestedModel ?? DisplayName);
    }

    internal static async Task<string> GenerateAsync(LocalChatRoom room, string task, string? deepSeekKey,
        string? openCodeGoKey, CancellationToken cancellationToken, string? configuredLauncher = null,
        bool allowWrites = false, Action<string>? progress = null, string? projectDirectory = null,
        string? sessionId = null, Action<string>? sessionReady = null)
    {
        var directory = room.Store.GetExecutionDirectory(room.Id, projectDirectory);
        var output = await GenerateCoreAsync(directory, task, deepSeekKey, openCodeGoKey, cancellationToken,
            configuredLauncher, sessionId, allowWrites, progress, sessionReady);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(output.Reply))
            throw new IOException(DescribeFailure(output.ErrorCode, output.ExitCode, !string.IsNullOrWhiteSpace(openCodeGoKey)));
        return output.Reply;
    }

    internal static async Task<HarnessOutput> GenerateCoreAsync(string directory, string task, string? deepSeekKey,
        string? openCodeGoKey, CancellationToken cancellationToken, string? configuredLauncher, string? sessionId,
        bool allowWrites, Action<string>? progress, Action<string>? onSession = null)
    {
        var launcher = FindLauncher(configuredLauncher) ?? throw new IOException("未找到 DeepSeek Harness 的 dsh 命令。");
        var useGo = !string.IsNullOrWhiteSpace(openCodeGoKey);
        string? overlay = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            if (useGo)
            {
                overlay = Path.Combine(Path.GetTempPath(), $"aimaster-dsh-{Guid.NewGuid():N}.yml");
                await File.WriteAllTextAsync(overlay, GoOverlay, Utf8, deadline.Token);
            }
            var info = CreateStartInfo(launcher, directory, useGo ? openCodeGoKey : deepSeekKey, overlay,
                allowWrites ? "workspace-write" : "read-only", sessionId);
            var (output, exitCode) = await RunAsync(info, task, deadline.Token, progress, onSession);
            cancellationToken.ThrowIfCancellationRequested();
            output = output with { ExitCode = exitCode };
            if (exitCode != 0)
                output = output with { Reply = null };
            if (sessionId is not null && output.Message is { } message && IsSessionMismatch(message))
                throw new HarnessSessionMismatchException();
            return output;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("等待 DeepSeek Harness 回复超时。");
        }
        finally
        {
            if (overlay is not null)
            {
                try { File.Delete(overlay); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsSessionMismatch(string message) =>
        message.Contains("session", StringComparison.OrdinalIgnoreCase) &&
        (message.Contains("adopt", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("working directory", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("preset", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("不存在", StringComparison.Ordinal));

    private static async Task<(HarnessOutput Output, int ExitCode)> RunAsync(ProcessStartInfo info, string task,
        CancellationToken ct, Action<string>? progress, Action<string>? onSession)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("无法启动 DeepSeek Harness。");
        var output = ReadOutputAsync(process.StandardOutput, ct, progress, onSession);
        var diagnostics = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        try
        {
            try
            {
                using var input = process.StandardInput;
                await input.WriteAsync(task.AsMemory(), ct);
            }
            catch (IOException)
            {
                // The launcher can close stdin while a startup error is still being written to stdout.
            }

            await Task.WhenAll(process.WaitForExitAsync(ct), diagnostics, output);
            return (await output, process.ExitCode);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string launcher, string directory, string? key,
        string? overlay = null, string permissionMode = "read-only", string? sessionId = null)
    {
        if (sessionId is not null && (sessionId.Length is 0 or > 200 ||
            sessionId.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))))
            throw new IOException("Harness 会话编号无效。");
        var batch = launcher.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
        var profile = overlay is null ? "headless" : batch
            ? "--profile headless --patch \"%AIMASTER_DSH_PATCH%\""
            : $"--profile headless --patch \"{overlay}\"";
        var session = string.IsNullOrWhiteSpace(sessionId) ? string.Empty : $" --session-id {sessionId}";
        var args = $"{profile} --json --permission-mode {permissionMode} --approval-policy never{session} -";
        var info = new ProcessStartInfo
        {
            FileName = batch ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : launcher,
            Arguments = batch ? "/d /v:off /s /c \"\"%AIMASTER_DSH_LAUNCHER%\" " + args + "\"" : args,
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
        };
        if (batch)
        {
            info.Environment["AIMASTER_DSH_LAUNCHER"] = launcher;
            if (overlay is not null) info.Environment["AIMASTER_DSH_PATCH"] = overlay;
        }
        var keyName = overlay is null ? "DEEPSEEK_API_KEY" : "OPENCODE_GO_API_KEY";
        if (!string.IsNullOrWhiteSpace(key) && (overlay is not null ||
            !info.Environment.TryGetValue(keyName, out var existingKey) || string.IsNullOrWhiteSpace(existingKey)))
            info.Environment[keyName] = key.Trim();
        return info;
    }

    internal sealed record HarnessOutput(string? Reply = null, string? ErrorCode = null, string? SessionId = null,
        string? Message = null, int ExitCode = 0);

    internal static async Task<HarnessOutput> ReadOutputAsync(TextReader output, CancellationToken ct,
        Action<string>? progress = null, Action<string>? onSession = null)
    {
        var result = new HarnessOutput();
        while (await output.ReadLineAsync(ct) is { } line)
        {
            if (!line.TrimStart().StartsWith('{')) continue;
            try
            {
                using var record = JsonDocument.Parse(line);
                var root = record.RootElement;
                switch (ReadString(root, "type"))
                {
                    case "session":
                        if (ReadString(root, "sessionId") is { Length: > 0 } id && id != result.SessionId)
                        {
                            result = result with { SessionId = id };
                            onSession?.Invoke(id);
                        }
                        break;
                    case "status":
                        if (progress is not null && FormatStatus(root) is { Length: > 0 } status)
                            progress("\n▸ " + status);
                        break;
                    case "thinking":
                        if (progress is not null && ReadString(root, "text") is { Length: > 0 } thinking)
                            progress(thinking);
                        break;
                    case "text":
                        if (progress is not null && ReadString(root, "text") is { Length: > 0 } text)
                            progress("\n▸ " + text);
                        break;
                    case "tool_call":
                        progress?.Invoke("\n▸ " + FormatToolCall(root));
                        break;
                    case "error":
                        result = result with
                        {
                            ErrorCode = ReadString(root, "code") ?? "STARTUP_ERROR",
                            Message = ReadString(root, "message"),
                            Reply = null,
                        };
                        break;
                    case "final":
                        if (!root.TryGetProperty("reason", out var reason))
                            break;
                        if (ReadString(reason, "kind") == "completed")
                        {
                            result = result with
                            {
                                Reply = ReadString(root, "text")?.Trim(),
                                SessionId = ReadString(root, "sessionId") ?? result.SessionId,
                                ErrorCode = null,
                                Message = null,
                            };
                        }
                        else
                        {
                            result = result with
                            {
                                Reply = null,
                                ErrorCode = reason.ValueKind == JsonValueKind.Object &&
                                    reason.TryGetProperty("error", out var error) ? ReadString(error, "code") : null,
                                Message = reason.ValueKind == JsonValueKind.Object &&
                                    reason.TryGetProperty("error", out var errorObject)
                                        ? ReadString(errorObject, "message") : null,
                            };
                        }
                        break;
                }
            }
            catch (JsonException) { }
        }
        return result;
    }

    private static string? FormatStatus(JsonElement root) => ReadString(root, "phase") switch
    {
        "turn_start" => "开始处理",
        "step_start" => root.TryGetProperty("step", out var step) && step.TryGetInt32(out var number)
            ? $"推理第 {number} 步" : "推理中",
        _ => null,
    };

    private static string FormatToolCall(JsonElement root)
    {
        var tool = ReadString(root, "tool") ?? "工具";
        if (root.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object &&
            ReadString(input, "command") is { Length: > 0 } command)
            return $"调用 {tool}：{Clip(command, 140)}";
        return $"调用 {tool}";
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static string DescribeFailure(string? errorCode, int exitCode, bool useGo)
    {
        var provider = useGo ? "OpenCode Go" : "DeepSeek";
        return errorCode switch
        {
            "QUOTA" or "HTTP_402" => $"{provider} 额度不足。",
            "RATE_LIMIT" or "HTTP_429" => $"{provider} 已达到调用频率或套餐额度限制。",
            "MISSING_CREDENTIAL" or "INVALID_CREDENTIAL" or "AUTH" or "HTTP_401" or "HTTP_403" =>
                $"{provider} 凭证不可用，请检查 AIMaster 中保存的 API Key。",
            "TRANSPORT" or "NETWORK_ERROR" => $"无法连接 {provider}，请检查网络或代理设置。",
            "TIMEOUT" => $"连接 {provider} 超时。",
            "STARTUP_ERROR" => "DeepSeek Harness 的 headless 配置未能启动，请检查 dsh 配置。",
            _ => $"DeepSeek Harness 未返回回复（退出码 {exitCode}）。可在终端运行 dsh headless 查看诊断。",
        };
    }

    private static string BuildPrompt(LocalChatRoom room, RoomAgent agent, RoomMessage prompt)
    {
        var history = room.Store.ReadConversation(room.Id, prompt.Id - 1, agent.LastMessageId, prompt.ConversationId)
            .Where(message => !string.Equals(message.From, agent.Name, StringComparison.OrdinalIgnoreCase))
            .TakeLast(agent.LastMessageId == 0 ? 12 : 24)
            .Select(message => $"{message.From}：{message.Text}")
            .ToList();
        var context = string.Join("\n", history);
        if (context.Length > 8000) context = context[^8000..];
        var intro = agent.LastMessageId == 0
            ? "下面是房间此前的对话，供你了解背景。"
            : "下面是上次回复之后房间里的新消息。";
        var body = history.Count == 0
            ? $"你是 AIMaster 聊天室的 DeepSeek Harness 成员。请用文字回答当前消息。\n\n当前消息：\n{prompt.From}：{prompt.Text}"
            : $"你是 AIMaster 聊天室的 DeepSeek Harness 成员。请用文字回答当前消息。\n\n{intro}\n{context}\n\n当前消息：\n{prompt.From}：{prompt.Text}";
        var files = string.Join("、", (prompt.Attachments ?? []).Select(file => file.Name));
        return files.Length == 0 ? body : $"{body}\n\n当前消息的附件名称（只提供名称）：{files}";
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max] + "…";

    private sealed class HarnessSessionMismatchException : IOException
    {
        public HarnessSessionMismatchException() : base("DSH 无法继续此会话，请检查项目目录或换一个任务名。") { }
    }
}
