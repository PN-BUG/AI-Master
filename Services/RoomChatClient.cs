using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIMaster.Services;

internal sealed record RoomMember(string Name, string Kind, long SeenAt, string? Status, bool Online, string? Model,
    string? Team = null, string? Owner = null, bool Enabled = true, bool CanConfigure = false);

internal sealed record RoomAttachment(string Name, long Size, string Location, bool IsImage)
{
    public static bool IsSupportedImage(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp";
}

internal sealed record RoomMessage(long Id, string From, string Text, List<string> Mentions, long At,
    string? Image, string? Model, List<RoomAttachment>? Attachments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool StartsConversation = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long ConversationId = 0);

internal sealed record RoomState(string Room, string Id, long LastId, List<RoomMember> Members, bool CanManageTeam = false);

internal sealed record RoomInfo(string Id, string Name, long Members, long LastId);

internal sealed record RoomEvent(string Method, RoomMessage? Message, List<RoomMessage>? Backlog);

internal interface IRoomChatClient : IDisposable
{
    bool SupportsFiles { get; }
    Task<List<RoomInfo>> ListRoomsAsync(CancellationToken ct);
    Task<RoomInfo?> CreateRoomAsync(string name, CancellationToken ct);
    Task<RoomState?> GetStateAsync(CancellationToken ct);
    Task<RoomMessage?> SayAsync(string from, string text, IEnumerable<string> mentions, CancellationToken ct,
        IReadOnlyList<RoomAttachment>? attachments = null);
    Task<bool> JoinAsync(string name, CancellationToken ct, string? model = null);
    Task<bool> SetModelAsync(string name, string model, CancellationToken ct);
    Task<bool> SetPresenceAsync(string name, string status, CancellationToken ct);
    Task<RoomAttachment?> UploadAsync(string path, CancellationToken ct);
    string MediaUrl(string pathOrUrl);
    IAsyncEnumerable<RoomEvent> StreamAsync(long since, CancellationToken ct);
}

/// <summary>HTTP + SSE client for an existing shared AI Room server.</summary>
internal sealed class RoomChatClient : IRoomChatClient
{
    public const int MaxAttachmentBytes = 12 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly string _base;
    private readonly string _room;

    public RoomChatClient(string baseUrl, string token, string room = "main", HttpMessageHandler? handler = null)
    {
        _base = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        _room = string.IsNullOrWhiteSpace(room) ? "main" : room;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false });
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("X-Room-Token", token);
    }

    public bool SupportsFiles => false;

    internal void IdentifyMember(string key) => _http.DefaultRequestHeaders.Add("X-Room-Member-Key", key);

    internal async Task<bool> SetTeamAsync(string name, string? team, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(Url("/team"), new { name, team }, JsonOptions, ct);
        return response.IsSuccessStatusCode;
    }

    internal async Task<bool> ConfigureAgentAsync(string name, string model, bool enabled, bool inTeam, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(Url("/agent-config"),
            new { name, model, enabled, inTeam }, JsonOptions, ct);
        return response.IsSuccessStatusCode;
    }

    internal async Task<string?> CreateAgentTicketAsync(string name, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(Url("/agent-ticket"), new { name }, JsonOptions, ct);
        if (!response.IsSuccessStatusCode) return null;
        return (await response.Content.ReadFromJsonAsync<AgentTicket>(JsonOptions, ct))?.Ticket;
    }

    private sealed record AgentTicket(string Ticket);

    private string Url(string path)
    {
        var sep = path.Contains('?') ? "&" : "?";
        return $"{_base}{path}{sep}room={Uri.EscapeDataString(_room)}";
    }

    public async Task<List<RoomInfo>> ListRoomsAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync($"{_base}/rooms", ct);
            if (!response.IsSuccessStatusCode) return new List<RoomInfo>();
            var payload = await response.Content.ReadFromJsonAsync<RoomsPayload>(JsonOptions, ct);
            return payload?.Rooms ?? new List<RoomInfo>();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            return new List<RoomInfo>();
        }
    }

    public async Task<RoomInfo?> CreateRoomAsync(string name, CancellationToken ct)
    {
        try
        {
            using var response = await _http.PostAsync(
                $"{_base}/rooms",
                JsonBody(new CreateRoomPayload(name)), ct);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<RoomInfo>(JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            return null;
        }
    }

    public async Task<RoomState?> GetStateAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync(Url("/state"), ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<RoomState>(JsonOptions, ct);
    }

    public async Task<RoomMessage?> SayAsync(string from, string text, IEnumerable<string> mentions, CancellationToken ct,
        IReadOnlyList<RoomAttachment>? attachments = null)
    {
        var body = new SayPayload(from, text, mentions.ToList(), attachments?.FirstOrDefault()?.Location);
        using var response = await _http.PostAsync(Url("/say"), JsonBody(body), ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<RoomMessage>(JsonOptions, ct);
    }

    public async Task<bool> JoinAsync(string name, CancellationToken ct, string? model = null)
    {
        using var response = await _http.PostAsync(Url("/join"), JsonBody(new JoinPayload(name, "human", model)), ct);
        return response.IsSuccessStatusCode;
    }

    public async Task<bool> SetModelAsync(string name, string model, CancellationToken ct)
    {
        using var response = await _http.PostAsync(Url("/model"), JsonBody(new ModelPayload(name, model)), ct);
        return response.IsSuccessStatusCode;
    }

    public async Task<bool> SetPresenceAsync(string name, string status, CancellationToken ct)
    {
        using var response = await _http.PostAsync(Url("/presence"), JsonBody(new PresencePayload(name, status)), ct);
        return response.IsSuccessStatusCode;
    }

    /// <summary>Uploads an image file and returns its absolute URL, or null on failure.</summary>
    public async Task<RoomAttachment?> UploadAsync(string path, CancellationToken ct)
    {
        if (!RoomAttachment.IsSupportedImage(path)) return null;
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, useAsync: true);
            var length = file.Length;
            if (length is <= 0 or > MaxAttachmentBytes) return null;
            var bytes = new byte[(int)length];
            await file.ReadExactlyAsync(bytes, ct);
            var payload = new UploadPayload(Path.GetFileName(path), Convert.ToBase64String(bytes));
            using var response = await _http.PostAsync(Url("/upload"), JsonBody(payload), ct);
            if (!response.IsSuccessStatusCode) return null;
            var result = await response.Content.ReadFromJsonAsync<UploadResult>(JsonOptions, ct);
            return result?.Url is null ? null : new RoomAttachment(Path.GetFileName(path), length, _base + result.Url, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Absolute URL for a media path returned by the server.</summary>
    public string MediaUrl(string pathOrUrl) =>
        pathOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? pathOrUrl : _base + pathOrUrl;

    /// <summary>Streams room events; yields each SSE data frame.</summary>
    public async IAsyncEnumerable<RoomEvent> StreamAsync(long since, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url($"/events?since={since}"));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) yield break;
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;

            RoomEvent? evt = null;
            try
            {
                using var doc = JsonDocument.Parse(line[6..]);
                var root = doc.RootElement;
                var method = root.TryGetProperty("method", out var m) ? m.GetString() ?? string.Empty : string.Empty;
                if (!root.TryGetProperty("params", out var p)) continue;

                if (method == "room/message")
                {
                    var msg = p.Deserialize<RoomMessage>(JsonOptions);
                    evt = new RoomEvent(method, msg, null);
                }
                else if (method == "room/backlog")
                {
                    var list = p.TryGetProperty("messages", out var arr)
                        ? arr.Deserialize<List<RoomMessage>>(JsonOptions)
                        : null;
                    evt = new RoomEvent(method, null, list);
                }
            }
            catch (JsonException)
            {
                continue;
            }

            if (evt is not null) yield return evt;
        }
    }

    public void Dispose() => _http.Dispose();

    private static StringContent JsonBody<T>(T value) =>
        new(JsonSerializer.Serialize(value, JsonOptions), Encoding.UTF8, "application/json");

    private sealed record SayPayload(
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("mentions")] List<string> Mentions,
        [property: JsonPropertyName("image")] string? Image);

    private sealed record JoinPayload(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("model")] string? Model);

    private sealed record ModelPayload(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("model")] string Model);

    private sealed record PresencePayload(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("status")] string Status);

    private sealed record UploadPayload(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("data")] string Data);

    private sealed record UploadResult(
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("size")] long Size);

    private sealed record CreateRoomPayload(
        [property: JsonPropertyName("name")] string Name);

    private sealed record RoomsPayload(
        [property: JsonPropertyName("rooms")] List<RoomInfo>? Rooms);

}
