using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIMaster.Services;

internal static partial class Program
{
    private static async Task VerifyExternalRoomAgentsAsync()
    {
        using var http = new HttpClient(new ExternalAgentHttpFixture());
        var compatible = new CompatibleRoomConnector(http);
        var baseUrl = CompatibleRoomConnector.ParseEndpoint("http://localhost:11434/v1");
        var models = await compatible.ListModelsAsync(baseUrl, null, CancellationToken.None);
        Check(models.Count == 1 && models[0].Id == "fixture-local", "a compatible API model catalog preserves the configured base path");
        Check(await compatible.GenerateAsync(baseUrl, "fixture-api", models[0].Id, "Question", false,
                  CancellationToken.None) == "Compatible reply", "a compatible API replies using the selected model and credential");

        var workBuddy = new WorkBuddyRoomConnector(http, TimeSpan.Zero);
        Check(await workBuddy.GenerateAsync("fixture-buddy", "Fixture request", CancellationToken.None) == "WorkBuddy reply",
            "WorkBuddy waits for its own correlated response and ignores unrelated assistant messages");

        var isolated = Path.Combine(AppContext.BaseDirectory, "harness-launcher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(isolated);
        var launcher = Path.Combine(isolated, "dsh.cmd");
        File.WriteAllText(launcher, "@exit /b 0");
        Check(DeepSeekHarnessRoomConnector.FindLauncher(launcher) == launcher &&
              DeepSeekHarnessRoomConnector.FindLauncher(Path.Combine(isolated, "missing", "dsh.cmd")) is null,
            "a Harness Agent honors the selected local launcher");

        var connection = DeepSeekHarnessWebRoomConnector.ParseLaunchUrl("http://127.0.0.1:3080/?token=local-fixture", null);
        Check(connection.Endpoint == "http://127.0.0.1:3080" && connection.ProtectedCredential != "local-fixture",
            "Harness Web stores the launch token separately as a protected credential");
        string? opened = null;
        var harnessHttp = new HarnessWebFixture(isolated, () => opened);
        using (var harness = new DeepSeekHarnessWebRoomConnector(connection, harnessHttp))
        {
            var reply = await harness.GenerateAsync(isolated, "Fixture conversation", null, "Question", false,
                id => opened = id, null, CancellationToken.None);
            Check(reply == "Native reply" && opened == "session-fixture",
                "Harness Web submits to its native project session and reads only the new assistant output");
            await harness.GenerateAsync(isolated, "Fixture conversation", opened, "Follow-up", false,
                id => opened = id, null, CancellationToken.None);
            Check(harnessHttp.SessionsCreated == 1, "Harness Web keeps the same conversation for follow-up messages");
        }

        using var stop = new CancellationTokenSource();
        var interruptHttp = new HarnessWebFixture(isolated, () => opened, stop);
        using var interrupted = new DeepSeekHarnessWebRoomConnector(connection, interruptHttp);
        try
        {
            await interrupted.GenerateAsync(isolated, "Fixture conversation", opened, "Stop", false,
                id => opened = id, null, stop.Token);
            Check(false, "Harness Web should cancel an accepted prompt");
        }
        catch (OperationCanceledException)
        {
            Check(interruptHttp.StoppedSession == "session-fixture",
                "interrupting Harness Web cancels the same session in the native client");
        }
    }

    private sealed class HarnessWebFixture(string directory, Func<string?> opened, CancellationTokenSource? stop = null) : HttpMessageHandler
    {
        private bool _readOnly;
        public int SessionsCreated { get; private set; }
        public string? StoppedSession { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Check(request.RequestUri!.Query == "?token=local-fixture", "Harness Web authenticates through the launch route");
                return new HttpResponseMessage(HttpStatusCode.SeeOther);
            }
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = json.RootElement;
            var args = body.GetProperty("payload").GetProperty("args");
            var input = RoomExternalHttp.Property(args, "request");
            var method = body.GetProperty("method").GetString();
            switch (method)
            {
                case "workspace/create":
                    Check(input.GetProperty("path").GetString() == directory, "Harness Web registers the selected project");
                    return Result(new { workspace = new { workspaceId = "workspace-fixture" } });
                case "session/create":
                    Check(input.GetProperty("workspaceId").GetString() == "workspace-fixture", "Harness Web explicitly binds the native session to that project");
                    SessionsCreated++;
                    return Result(new { sessionId = "session-fixture" });
                case "session/rename":
                    return Result(new { title = "Fixture conversation" });
                case "session/projections":
                    return Result(new { values = new { workingDirectory = directory,
                        permissions = new { currentValue = _readOnly ? "read-only" : "workspace-write" } } });
                case "session/state":
                    return Result(new { running = false, cursor = 21 });
                case "commands/execute":
                    _readOnly = args.GetProperty("line").GetString() == "/permission read-only";
                    return Result(new { result = new { kind = "success" } });
                case "session/prompt":
                    Check(opened() == "session-fixture" && _readOnly &&
                          input.GetProperty("sessionId").GetString() == "session-fixture",
                        "Harness Web exposes the session and confirms the actual permission before submission");
                    return Result(new { accepted = true });
                case "session/wait":
                    Check(input.GetProperty("afterSeq").GetInt32() == 21, "Harness Web filters the reply to the current turn");
                    if (stop is not null)
                    {
                        stop.Cancel();
                        ct.ThrowIfCancellationRequested();
                    }
                    return Result(JsonDocument.Parse("""
                        {"reason":"idle","output":{"records":[{"type":"event","event":{"data":{"message":{
                          "content":[{"type":"reasoning","text":"not a reply"},{"type":"text","text":"Native reply"}]}}}}]}}
                        """).RootElement.Clone());
                case "session/cancel":
                    StoppedSession = input.GetProperty("sessionId").GetString();
                    return Result(new { accepted = true });
                default:
                    throw new InvalidOperationException("Unexpected Harness Web request.");
            }
        }

        private static HttpResponseMessage Result(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                type = "server-response", result = new { ok = true, value }
            }), Encoding.UTF8, "application/json")
        };
    }

    private sealed class ExternalAgentHttpFixture : HttpMessageHandler
    {
        private string? _marker;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.IsLoopback && uri.AbsolutePath == "/v1/models")
                return Json("""{"data":[{"id":"fixture-local","name":"Fixture Local"}]}""");
            if (uri.IsLoopback && uri.AbsolutePath == "/v1/chat/completions")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Check(body.RootElement.GetProperty("model").GetString() == "fixture-local" &&
                      request.Headers.Authorization?.Parameter == "fixture-api", "compatible API request uses the saved model and bearer credential");
                return Json("""{"choices":[{"message":{"content":"Compatible reply"}}]}""");
            }

            Check(uri.Host == "www.workbuddy.cn" && request.Headers.Authorization?.Parameter == "fixture-buddy",
                "WorkBuddy sends the token only to its documented host");
            if (uri.AbsolutePath == "/openapi/v2/localassistant")
                return Json("""{"code":0,"data":{"online":true}}""");
            if (request.Method == HttpMethod.Post)
            {
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var text = payload.RootElement.GetProperty("content").GetString()!;
                _marker = Regex.Match(text, @"\[AIMaster:[0-9a-f]+\]").Value;
                Check(_marker.Length > 0 && text.EndsWith("Fixture request"), "WorkBuddy request includes a unique correlation marker");
                return Json("""{"code":0,"data":{"message_id":"seed"}}""");
            }

            Check(uri.Query == "?message_id=seed", "WorkBuddy polls only for messages after the submitted message");
            return Json(JsonSerializer.Serialize(new
            {
                code = 0,
                data = new
                {
                    messages = new[]
                    {
                        new { role = "assistant", content = new[] { "Unrelated response" } },
                        new { role = "assistant", content = new[] { $"{_marker}\nWorkBuddy reply" } },
                    }
                }
            }));
        }

        private static HttpResponseMessage Json(string value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }
}
