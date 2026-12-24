using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Diagnostics;

namespace AIMaster.Services;

internal sealed class DeepSeekHarnessWebRoomConnector : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _origin;
    private readonly Uri? _launch;
    private readonly string? _desktopToken;
    private bool _useRequestEnvelope = true;

    internal DeepSeekHarnessWebRoomConnector(RoomAgentConnection connection, HttpMessageHandler? handler = null)
        : this(LaunchUri(connection), null, handler)
    {
    }

    private DeepSeekHarnessWebRoomConnector(Uri address, string? desktopToken, HttpMessageHandler? handler = null)
    {
        _launch = desktopToken is null ? address : null;
        _origin = new Uri(address.GetLeftPart(UriPartial.Authority));
        _desktopToken = desktopToken;
        _http = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = false, CookieContainer = new CookieContainer()
        });
    }

    private static string DesktopDescriptor => Environment.GetEnvironmentVariable("AIMASTER_HARNESS_LINK_DESCRIPTOR") is
        { Length: > 0 } path && Path.IsPathFullyQualified(path) ? path : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIMaster", "harness-desktop-link.json");

    internal static bool HasDesktopDescriptor => File.Exists(DesktopDescriptor);

    internal static DeepSeekHarnessWebRoomConnector? TryOpenDesktop()
    {
        try
        {
            if (!File.Exists(DesktopDescriptor)) return null;
            using var info = JsonDocument.Parse(File.ReadAllText(DesktopDescriptor));
            var root = info.RootElement;
            var token = Text(root, "token");
            if (Property(root, "version").GetInt32() != 1 ||
                Property(root, "port").GetInt32() is < 1 or > 65535 ||
                token is not { Length: 43 } || token.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-')))
                return null;
            using var host = Process.GetProcessById(Property(root, "pid").GetInt32());
            if (host.HasExited || !string.Equals(host.ProcessName, DeepSeekDesktopApp.ProcessName, StringComparison.OrdinalIgnoreCase))
                return null;
            return new DeepSeekHarnessWebRoomConnector(new Uri($"http://127.0.0.1:{Property(root, "port").GetInt32()}"), token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                   InvalidOperationException or JsonException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal static RoomAgentConnection ParseLaunchUrl(string input, string? launcher)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || !uri.IsLoopback ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath is not "/" || uri.Fragment.Length != 0 ||
            !uri.Query.StartsWith("?token=", StringComparison.Ordinal) ||
            uri.Query.Length <= 7 || uri.Query[7..].Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-')))
            throw new IOException("请粘贴 dsh web 输出的本机启动链接，链接须包含 token。");
        return new RoomAgentConnection(uri.GetLeftPart(UriPartial.Authority),
            RoomAgentConnection.Protect(uri.Query[7..]), launcher);
    }

    internal static Uri LaunchUri(RoomAgentConnection connection)
    {
        var token = connection.Credential() ?? throw new IOException("请重新填写 DeepSeek Harness Web 的启动链接。");
        var uri = new UriBuilder(connection.Endpoint ?? throw new IOException("DeepSeek Harness Web 地址缺失。"));
        if (!uri.Uri.IsLoopback || uri.Scheme is not ("http" or "https") || uri.UserName.Length != 0 || uri.Password.Length != 0)
            throw new IOException("DeepSeek Harness Web 须运行在本机。");
        uri.Path = "/";
        uri.Query = "token=" + Uri.EscapeDataString(token);
        return uri.Uri;
    }

    internal static string SessionTitle(string room, string agent) => $"AIMaster · {room} · {agent}";

    internal async Task<List<CodexRoomSession>> DiscoverAsync(CancellationToken ct)
    {
        await LoginAsync(ct);
        var result = await InvokeAsync("session/list", new { _request = new { } }, ct);
        var sessions = new List<CodexRoomSession>();
        if (Property(result, "items") is not { ValueKind: JsonValueKind.Array } list) return sessions;
        foreach (var item in list.EnumerateArray())
        {
            if (Text(item, "sessionId") is not { Length: > 0 } id || Text(item, "cwd") is not { Length: > 0 } path)
                continue;
            var title = Text(Property(Property(item, "projections"), "values"), "title") ?? id;
            sessions.Add(new CodexRoomSession(id, title, path));
        }
        return sessions;
    }

    private async Task LoginAsync(CancellationToken ct)
    {
        if (_launch is null) return;
        using var login = await _http.GetAsync(_launch, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!login.IsSuccessStatusCode && login.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect))
            throw new IOException("DeepSeek Harness Web 登录失败，请更新启动链接。");
    }

    internal async Task<string> GenerateAsync(string directory, string title, string? sessionId, string input,
        bool allowWrites, Action<string> sessionReady, Action<string>? progress, CancellationToken ct, bool nameExisting = false,
        IReadOnlyList<string>? additionalWritableRoots = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var run = deadline.Token;
        var submitted = false;
        try
        {
            await LoginAsync(run);

            if (sessionId is null)
            {
                var registered = await RequestAsync("workspace/create", new { path = directory }, run);
                var workspaceId = Text(Property(registered, "workspace"), "workspaceId")
                    ?? throw new IOException("DeepSeek Harness Web 未返回项目编号。");
                var created = await RequestAsync("session/create", new { workspaceId }, run);
                sessionId = Text(created, "sessionId") ?? throw new IOException("DeepSeek Harness Web 未返回会话编号。");
                await RequestAsync("session/rename", new { sessionId, title }, run);
                sessionReady(sessionId);
            }
            else
            {
                var state = await RequestAsync("session/projections", new { sessionId }, run);
                var workingDirectory = Text(Property(state, "values"), "workingDirectory");
                if (string.IsNullOrWhiteSpace(workingDirectory) || !Path.IsPathFullyQualified(workingDirectory) ||
                    !LocalChatStore.SameProject(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory)),
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory))))
                    throw new IOException("DeepSeek Harness 会话或工作目录已变化，请在原客户端核对。");
                if (nameExisting) await RequestAsync("session/rename", new { sessionId, title }, run);
                sessionReady(sessionId);
            }

            var before = await RequestAsync("session/state", new { sessionId }, run);
            if (Property(before, "running").ValueKind == JsonValueKind.True ||
                Property(before, "queue") is { ValueKind: JsonValueKind.Array } queue && queue.GetArrayLength() > 0)
                throw new IOException("此 DeepSeek Harness 会话正在原客户端运行，请等当前回复结束。");

            var preset = allowWrites ? "workspace-write" : "read-only";
            var permission = await InvokeAsync("commands/execute",
                new { agentId = sessionId, line = $"/permission {preset}", submittedAttachments = Array.Empty<object>() }, run);
            if (Text(Property(permission, "result"), "kind") != "success")
                throw new IOException("DeepSeek Harness Web 无法应用所需的项目权限。");
            var projection = await RequestAsync("session/projections", new { sessionId }, run);
            if (Text(Property(Property(projection, "values"), "permissions"), "currentValue") != preset)
                throw new IOException("DeepSeek Harness Web 未确认所需的项目权限。");
            if (Property(before, "cursor") is not { ValueKind: JsonValueKind.Number } cursor ||
                !cursor.TryGetInt64(out var afterSeq))
                throw new IOException("DeepSeek Harness Web 未返回会话位置。");

            run.ThrowIfCancellationRequested();
            // Await admission independently so cancellation can target the native turn after it has been accepted.
            using (var admission = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
                await InvokeAsync("session/prompt", new { request = new
                {
                    sessionId, requestId = Guid.NewGuid().ToString(), mode = "queue",
                    content = new[] { new { type = "text", text = input } }
                } }, admission.Token, allowWrites && _desktopToken is not null ? additionalWritableRoots : null);
            submitted = true;
            progress?.Invoke(_desktopToken is null
                ? "\n▸ 已发送到 DeepSeek Harness Web"
                : "\n▸ 已发送到 DeepSeek Harness 桌面会话");
            var waitingForInput = false;
            while (true)
            {
                var settled = await RequestAsync("session/wait",
                    new { sessionId, afterSeq, timeoutMs = 10000, maxMessages = 12 }, run);
                var reason = Text(settled, "reason");
                if (reason == "idle")
                    return ReadReply(settled) ?? throw new IOException("DeepSeek Harness Web 未返回文字回复，请在原会话查看模型状态。");
                if (reason == "input-required")
                {
                    if (!waitingForInput) progress?.Invoke("\n▸ 请在 DeepSeek Harness 原客户端回答提问或处理授权");
                    waitingForInput = true;
                    await Task.Delay(800, run);
                }
                else if (reason != "timeout") throw new IOException("DeepSeek Harness Web 返回了未知运行状态。");
            }
        }
        catch (OperationCanceledException)
        {
            if (submitted && sessionId is not null)
            {
                try
                {
                    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    await RequestAsync("session/cancel", new { sessionId }, stop.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or HttpRequestException or JsonException)
                {
                    throw new RoomAgentInterruptException(ex);
                }
            }
            ct.ThrowIfCancellationRequested();
            throw new IOException("等待 DeepSeek Harness Web 回复超时。");
        }
        catch (HttpRequestException)
        {
            throw new IOException("无法连接 DeepSeek Harness，请确认对应客户端在线。");
        }
    }

    internal static string? ReadReply(JsonElement settled)
    {
        if (Property(Property(settled, "output"), "records") is not { ValueKind: JsonValueKind.Array } records)
            return null;
        foreach (var record in records.EnumerateArray())
        {
            var message = Property(Property(Property(record, "event"), "data"), "message");
            if (Property(message, "content") is not { ValueKind: JsonValueKind.Array } content) continue;
            var reply = string.Concat(content.EnumerateArray().Where(block => Text(block, "type") == "text")
                .Select(block => Text(block, "text"))).Trim();
            if (reply.Length > 0) return reply;
        }
        return null;
    }

    internal Task<JsonElement> RequestAsync(string method, object request, CancellationToken ct) =>
        InvokeAsync(method, new { request }, ct);

    internal async Task<JsonElement> InvokeAsync(string method, object args, CancellationToken ct,
        IReadOnlyList<string>? additionalWritableRoots = null)
    {
        object payload = additionalWritableRoots is { Count: > 0 } ? new { args, additionalWritableRoots } : new { args };
        var result = await PostAsync(method, _useRequestEnvelope
            ? new { type = "client-request", rpcId = Guid.NewGuid().ToString("N"), method, payload } : payload, ct);
        if (_useRequestEnvelope && Text(result, "rpcId") == "invalid-request")
        {
            _useRequestEnvelope = false;
            result = await PostAsync(method, payload, ct);
        }
        var envelope = Property(result, "result");
        if (Text(result, "type") == "server-response") result = envelope;
        if (Property(result, "ok").ValueKind == JsonValueKind.True) return Property(result, "value");
        var code = Text(Property(result, "error"), "code");
        throw new IOException($"DeepSeek Harness Web 未接受 {method}（{code ?? "未知错误"}）。");
    }

    private async Task<JsonElement> PostAsync(string method, object content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_origin, "/api/" + method));
        if (_desktopToken is null) request.Headers.Add("Origin", _origin.GetLeftPart(UriPartial.Authority));
        else request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _desktopToken);
        request.Content = JsonContent.Create(content);
        using var response = await _http.SendAsync(request, ct);
        using var document = await RoomExternalHttp.ReadAsync(response, "DeepSeek Harness Web", ct);
        return document.RootElement.Clone();
    }

    private static JsonElement Property(JsonElement root, string name) => RoomExternalHttp.Property(root, name);
    private static string? Text(JsonElement root, string name) => RoomExternalHttp.Text(root, name);

    public void Dispose() => _http.Dispose();
}
