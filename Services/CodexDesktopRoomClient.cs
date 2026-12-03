using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AIMaster.Services;

/// <summary>Submits a room turn to the Codex client that already owns its exact native conversation.</summary>
internal sealed class CodexDesktopRoomClient : IDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private string _clientId = "initializing-client";
    private string? _owner;

    private CodexDesktopRoomClient(string pipeName) =>
        _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

    internal static async Task<CodexDesktopRoomClient?> TryOpenAsync(string threadId, Action? openWindow,
        CancellationToken ct, string pipeName = "codex-ipc")
    {
        if (!Guid.TryParse(threadId, out _)) return null;
        var client = new CodexDesktopRoomClient(pipeName);
        var connected = false;
        try
        {
            await client._pipe.ConnectAsync(800, ct);
            var initialized = await client.RequestAsync("initialize", 0, new { clientType = "ai-master-room" }, null, ct);
            client._clientId = Text(Property(initialized, "result"), "clientId")
                ?? throw new IOException("Codex 没有接受桌面连接。");
            if (!await client.DiscoverAsync(threadId, ct) && openWindow is not null)
            {
                openWindow();
                for (var attempt = 0; attempt < 8 && client._owner is null; attempt++)
                {
                    await Task.Delay(500, ct);
                    await client.DiscoverAsync(threadId, ct);
                }
            }
            connected = client._owner is not null;
            return connected ? client : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException
                or JsonException or System.ComponentModel.Win32Exception)
        {
            Debug.WriteLine("[CodexDesktopRoom] Desktop owner not available.");
            return null;
        }
        finally { if (!connected) client.Dispose(); }
    }

    private async Task<bool> DiscoverAsync(string threadId, CancellationToken ct)
    {
        var result = await RequestAsync("thread-owner-discovery", 1, new { hostId = "local", conversationId = threadId },
            null, ct);
        _owner = Text(result, "resultType") == "success" ? Text(result, "handledByClientId") : null;
        if (_owner == _clientId || string.IsNullOrEmpty(_owner)) _owner = null;
        return _owner is not null;
    }

    internal async Task<string> StartAsync(string threadId, JsonObject turn, CancellationToken ct)
    {
        var result = await RequestAsync("thread-follower-start-turn", 2, new
        {
            conversationId = threadId,
            turnStart = new
            {
                request = turn,
                context = new { inheritThreadSettings = false, useAppServerPermissionDefault = false, usePermissionSelection = false }
            }
        }, _owner, ct, timeoutMs: 15_000);
        return Text(Property(Property(result, "result"), "turn"), "id")
            ?? throw new IOException("Codex 桌面未确认该回合。请在原会话核对发送状态。");
    }

    internal async Task InterruptAsync(string threadId, string turnId, CancellationToken ct)
    {
        var result = await RequestAsync("thread-follower-interrupt-turn", 2,
            new { conversationId = threadId, turnId }, _owner, ct);
        if (Text(result, "resultType") != "success") throw new IOException("Codex 桌面未确认中断。");
    }

    private async Task<JsonElement> RequestAsync(string method, int version, object parameters, string? targetClientId,
        CancellationToken ct, int timeoutMs = 1500)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeoutMs + 250);
        var request = new Request(Guid.NewGuid().ToString("D"), _clientId, version, method, parameters, timeoutMs, targetClientId);
        await CodexDesktopIpcClient.WriteFrameAsync(_pipe, request, deadline.Token);
        while (true)
        {
            using var document = await CodexDesktopIpcClient.ReadFrameAsync(_pipe, deadline.Token);
            var message = document.RootElement;
            if (Text(message, "type") == "client-discovery-request" && Text(message, "requestId") is { } discoveryId)
            {
                await CodexDesktopIpcClient.WriteFrameAsync(_pipe, new
                {
                    type = "client-discovery-response", requestId = discoveryId, response = new { canHandle = false }
                }, deadline.Token);
                continue;
            }
            if (Text(message, "type") == "response" && Text(message, "requestId") == request.RequestId &&
                (targetClientId is null || Text(message, "handledByClientId") == targetClientId))
                return message.Clone();
        }
    }

    private sealed record Request(
        [property: JsonPropertyName("requestId")] string RequestId,
        [property: JsonPropertyName("sourceClientId")] string SourceClientId,
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("method")] string Method,
        [property: JsonPropertyName("params")] object Parameters,
        [property: JsonPropertyName("timeoutMs")] int TimeoutMs,
        [property: JsonPropertyName("targetClientId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetClientId)
    {
        [JsonPropertyName("type")]
        public string Type => "request";
    }

    private static JsonElement Property(JsonElement root, string name) => RoomExternalHttp.Property(root, name);
    private static string? Text(JsonElement root, string name) => RoomExternalHttp.Text(root, name);

    public void Dispose() => _pipe.Dispose();
}
