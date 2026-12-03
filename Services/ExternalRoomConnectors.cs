using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AIMaster.Services;

internal sealed record RoomAgentConnection(string? Endpoint = null, string? ProtectedCredential = null, string? LauncherPath = null)
{
    private const string Purpose = "AIMaster.ChatRoom.AgentCredential.v1";

    internal static string Protect(string value) => LocalSecretProtection.Protect(value, Purpose);

    internal string? Credential()
    {
        if (string.IsNullOrEmpty(ProtectedCredential)) return null;
        var credential = LocalSecretProtection.Unprotect(ProtectedCredential, Purpose);
        if (string.IsNullOrEmpty(credential)) throw new IOException("本机无法解密该凭证，请在 AI 设置中重新填写。");
        return credential;
    }
}

internal sealed class CompatibleRoomConnector(HttpClient http)
{
    internal const string Provider = "compatible-api";
    internal static CompatibleRoomConnector Shared { get; } = new(RoomExternalHttp.CreateClient());

    internal static Uri ParseEndpoint(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && (uri.Scheme != "http" || !uri.IsLoopback)) ||
            uri.Host.Length == 0 || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new IOException("请输入 HTTPS API Base URL，或 http://localhost 等本机地址。");

        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    internal static bool EndpointMatches(Uri expected, string? text)
    {
        try { return ParseEndpoint(text).AbsoluteUri == expected.AbsoluteUri; }
        catch (IOException) { return false; }
    }

    internal async Task<List<RoomModelOption>> ListModelsAsync(Uri endpoint, string? key, CancellationToken ct)
    {
        using var request = RoomExternalHttp.Request(HttpMethod.Get, new Uri(endpoint, "models"), key);
        using var response = await http.SendAsync(request, ct);
        using var payload = await RoomExternalHttp.ReadAsync(response, "兼容 API", ct);
        return RoomModelOption.ReadCatalog(payload.RootElement, "id", "name");
    }

    internal async Task<string> GenerateAsync(Uri endpoint, string? key, string model, string prompt, bool collaboration,
        CancellationToken ct)
    {
        using var request = RoomExternalHttp.Request(HttpMethod.Post, new Uri(endpoint, "chat/completions"), key);
        request.Content = JsonContent.Create(new
        {
            model, stream = false,
            messages = new[]
            {
                new { role = "system", content = collaboration ? "按当前协作任务指示，返回一个 JSON 对象。" : "你是 AIMaster 聊天室成员，请以文字回答当前消息。" },
                new { role = "user", content = prompt },
            }
        });
        using var response = await http.SendAsync(request, ct);
        using var payload = await RoomExternalHttp.ReadAsync(response, "兼容 API", ct);
        var choices = RoomExternalHttp.Property(payload.RootElement, "choices");
        if (choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
        {
            var message = RoomExternalHttp.Property(choices[0], "message");
            var content = RoomExternalHttp.Property(message, "content");
            var text = content.ValueKind == JsonValueKind.Array
                ? string.Concat(content.EnumerateArray().Select(part => RoomExternalHttp.Text(part, "text")))
                : RoomExternalHttp.Text(message, "content");
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        throw new IOException("兼容 API 未返回文字回复。");
    }
}

internal sealed class WorkBuddyRoomConnector(HttpClient http, TimeSpan? pollingInterval = null)
{
    internal const string Provider = "workbuddy";
    private static readonly Uri StatusEndpoint = new("https://www.workbuddy.cn/openapi/v2/localassistant");
    private static readonly Uri MessageEndpoint = new(StatusEndpoint.AbsoluteUri + "/message");
    internal static WorkBuddyRoomConnector Shared { get; } = new(RoomExternalHttp.CreateClient());

    internal async Task<string> GenerateAsync(string token, string prompt, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var run = deadline.Token;
        try
        {
            using var status = await SendAsync(HttpMethod.Get, StatusEndpoint, token, run);
            if (RoomExternalHttp.Property(Data(status), "online").ValueKind != JsonValueKind.True)
                throw new IOException("WorkBuddy 本地助理未在线，请先登录并保持客户端打开。");

            var marker = $"[AIMaster:{Guid.NewGuid():N}]";
            var text = $"请仅用文字回复以下消息。不要调用工具、执行命令或修改文件。输出的第一行必须原样为 {marker}，第二行开始是正文。若请求要求 JSON，把 JSON 放在第二行开始。\n\n{prompt}";
            using var sent = await SendAsync(HttpMethod.Post, MessageEndpoint, token, run,
                JsonContent.Create(new { content = text, msg_type = "text" }));
            var id = RoomExternalHttp.Text(Data(sent), "message_id");
            if (string.IsNullOrWhiteSpace(id)) throw new IOException("WorkBuddy 未返回消息编号。");
            var changes = new Uri(MessageEndpoint.AbsoluteUri + "?message_id=" + Uri.EscapeDataString(id));

            while (true)
            {
                await Task.Delay(pollingInterval ?? TimeSpan.FromSeconds(2), run);
                using var history = await SendAsync(HttpMethod.Get, changes, token, run);
                var messages = RoomExternalHttp.Property(Data(history), "messages");
                if (messages.ValueKind != JsonValueKind.Array) continue;
                foreach (var message in messages.EnumerateArray())
                {
                    if (RoomExternalHttp.Text(message, "role") != "assistant") continue;
                    var segments = RoomExternalHttp.Property(message, "content");
                    if (segments.ValueKind != JsonValueKind.Array) continue;
                    var reply = string.Concat(segments.EnumerateArray()
                        .Where(part => part.ValueKind == JsonValueKind.String).Select(part => part.GetString())).Trim();
                    if (!reply.StartsWith(marker, StringComparison.Ordinal)) continue;
                    var result = reply[marker.Length..].Trim();
                    if (result.Length != 0) return result;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("等待 WorkBuddy 回复超时。请查看客户端中是否有待处理的提问或授权。");
        }
    }

    private static JsonElement Data(JsonDocument document) => RoomExternalHttp.Property(document.RootElement, "data");

    private async Task<JsonDocument> SendAsync(HttpMethod method, Uri endpoint, string token, CancellationToken ct,
        HttpContent? content = null)
    {
        using var request = RoomExternalHttp.Request(method, endpoint, token);
        request.Content = content;
        using var response = await http.SendAsync(request, ct);
        var result = await RoomExternalHttp.ReadAsync(response, "WorkBuddy", ct);
        var code = RoomExternalHttp.Property(result.RootElement, "code");
        if (code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number) && number == 0)
            return result;
        result.Dispose();
        throw new IOException("WorkBuddy 未接受请求，请检查 Access Token 和本地助理授权。");
    }
}

internal static class RoomExternalHttp
{
    internal static HttpClient CreateClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(2) };

    internal static HttpRequestMessage Request(HttpMethod method, Uri endpoint, string? key)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    internal static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, string provider, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var detail = (int)response.StatusCode is 401 or 403 ? "，请检查凭证与授权" : string.Empty;
            throw new IOException($"{provider} 返回 HTTP {(int)response.StatusCode}{detail}。");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    internal static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    internal static string? Text(JsonElement value, string name)
    {
        var property = Property(value, name);
        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }
}
