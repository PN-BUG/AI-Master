using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AIMaster.Services;

internal sealed class DeepSeekRoomConnector(HttpClient http)
{
    internal const string Model = "deepseek-flash";
    internal static DeepSeekRoomConnector Shared { get; } = new(new HttpClient { Timeout = TimeSpan.FromMinutes(2) });

    internal async Task<List<RoomModelOption>> ListModelsAsync(string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{DeepSeekClient.ApiBaseUrl}/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var payload = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return RoomModelOption.ReadCatalog(payload.RootElement, "id", "name");
    }

    internal async Task ReplyAsync(LocalChatRoom room, RoomAgent agent, RoomMessage prompt, string key, CancellationToken ct)
    {
        var text = await GenerateAsync(room, agent, prompt, key, ct);
        ct.ThrowIfCancellationRequested();
        room.Store.Append(room.Id, agent.Name, text, [], null, agent.RequestedModel ?? Model);
    }

    internal async Task<string> GenerateAsync(LocalChatRoom room, RoomAgent agent, RoomMessage prompt, string key,
        CancellationToken ct, string? collaborationInput = null)
    {
        var recent = room.Store.Read(room.Id, 0).Messages.Where(message => message.Id <= prompt.Id)
            .TakeLast(20).Select(message => $"{message.From}: {message.Text}").ToArray();
        var context = collaborationInput ?? string.Join("\n", recent);
        if (collaborationInput is null && context.Length > 16_000) context = context[^16_000..];
        var contentParts = new List<object> { new { type = "text", text = context } };
        foreach (var attachment in collaborationInput is null ? prompt.Attachments ?? [] : [])
        {
            var path = room.Store.AttachmentPath(attachment.Location);
            var extension = Path.GetExtension(attachment.Name).ToLowerInvariant();
            if (attachment.IsImage)
            {
                var mime = extension is ".jpg" or ".jpeg" ? "image/jpeg" : "image/" + extension.TrimStart('.');
                var bytes = await File.ReadAllBytesAsync(path, ct);
                contentParts.Add(new { type = "image_url", image_url = new { url = $"data:{mime};base64,{Convert.ToBase64String(bytes)}" } });
            }
            else if (extension is ".txt" or ".md" or ".csv" or ".tsv" or ".json" or ".xml" or ".yaml" or ".yml" or ".log")
            {
                using var reader = new StreamReader(path);
                var buffer = new char[12_000];
                var count = await reader.ReadBlockAsync(buffer.AsMemory(), ct);
                var excerpt = new string(buffer, 0, count);
                contentParts.Add(new { type = "text", text = $"附件 {attachment.Name}：\n{excerpt}" });
            }
            else
            {
                contentParts.Add(new { type = "text", text = $"附件 {attachment.Name} 的文件格式无法直接读取。" });
            }
        }
        var model = agent.RequestedModel ?? Model;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{DeepSeekClient.ApiBaseUrl}/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        request.Content = JsonContent.Create(new
        {
            model,
            messages = new object[]
            {
                new { role = "system", content = collaborationInput is null
                    ? "你是 AI 聊天室的 DeepSeek 成员。前面的对话是聊天背景，请回答最新一条消息。只提供文字回复。"
                    : "你是协作任务成员。请按任务指示只返回一个 JSON 对象。" },
                new { role = "user", content = contentParts },
            },
            thinking = new { type = "disabled" },
            max_tokens = 4096,
        });
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"DeepSeek API 返回 HTTP {(int)response.StatusCode}。", null, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0 || !choices[0].TryGetProperty("message", out var message)
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String
            || content.GetString() is not { Length: > 0 } text)
            throw new IOException("DeepSeek API 没有返回文字回复。");
        return text;
    }
}
