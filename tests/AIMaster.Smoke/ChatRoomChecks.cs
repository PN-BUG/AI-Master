using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AIMaster;
using AIMaster.Services;

internal static partial class Program
{
    private static void VerifyChatRoom()
    {
        LocalizationService.Initialize(LocalizationService.Chinese);
        VerifyRoomAgentsAsync().GetAwaiter().GetResult();
        var directory = Path.Combine(AppContext.BaseDirectory, "chat-room-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var config = Path.Combine(directory, "room-chat.json");
        var image = Path.Combine(directory, "attachment.png");
        File.WriteAllText(config, """{"url":"http://localhost:8800","token":"fixture","name":"Tester","room":"main"}""");
        File.WriteAllBytes(image, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aOGQAAAAASUVORK5CYII="));

        var fixture = new ChatRoomFixture();
        var window = new GroupChatWindow(config, (url, token, room) =>
            new RoomChatClient(url, token, room, new ChatRoomHandler(fixture, room)));
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());

        try
        {
            T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Check(window.Title == "AI聊天室", "chat window uses the renamed title");
            Check(Control<PasswordBox>("TokenBox").Password == "fixture", "the previous room configuration still loads");
            Click("ConnectButton");
            PumpUntil(() => Control<ComboBox>("RoomBox").IsEnabled, "chat room connects and receives the backlog");
            Check(Control<ListBox>("MessageList").Items.Count == 2, "room backlog is displayed");

            var search = Control<TextBox>("SearchBox");
            Control<Border>("SearchPanel").Visibility = Visibility.Visible;
            var root = (FrameworkElement)window.Content;
            root.Measure(new System.Windows.Size(850, 580));
            root.Arrange(new Rect(0, 0, 850, 580));
            root.UpdateLayout();
            Check(Control<ListBox>("MessageList").ActualHeight > 250 && search.ActualWidth > 160,
                "the conversation and search field retain usable space at minimum width");

            search.Text = "fixture-model";
            Check(Control<ListBox>("MessageList").Items.Count == 1, "search matches a message model");
            search.Text = "hello";
            Check(Control<ListBox>("MessageList").Items.Count == 1, "search matches message text");
            search.Clear();
            Check(Control<ListBox>("MessageList").Items.Count == 2, "clearing search restores the conversation");

            var input = Control<TextBox>("InputBox");
            input.Text = "@Agent Smith check this";
            window.AddAttachments([image]);
            var rooms = Control<ComboBox>("RoomBox");
            rooms.SelectedIndex = 1;
            PumpUntil(() => rooms.IsEnabled && Control<TextBlock>("RoomTitle").Text == "Other", "switches rooms");
            Check(input.Text.Length == 0 && Control<ItemsControl>("AttachmentPanel").Visibility == Visibility.Collapsed,
                "a different room starts with its own draft");
            input.Text = "Other draft";
            rooms.SelectedIndex = 0;
            PumpUntil(() => rooms.IsEnabled && Control<TextBlock>("RoomTitle").Text == "Main", "returns to the original room");

            var attachment = Control<ItemsControl>("AttachmentPanel");
            Check(input.Text == "@Agent Smith check this" && attachment.Visibility == Visibility.Visible,
                "switching back restores both draft text and the image");
            Click("SendButton");
            PumpUntil(() => fixture.Sends == 1 && Control<Button>("SendButton").IsEnabled, "failed send restores the send action");
            Check(input.Text == "@Agent Smith check this" && fixture.Uploads == 1 && attachment.Visibility == Visibility.Visible,
                "failure retains both text and the uploaded attachment");
            Click("SendButton");
            PumpUntil(() => fixture.Sends == 2 && attachment.Visibility == Visibility.Collapsed, "retry sends and clears the attachment");
            using var sent = JsonDocument.Parse(fixture.LastMessage);
            Check(input.Text.Length == 0 && fixture.Uploads == 1 &&
                  sent.RootElement.GetProperty("text").GetString() == "@Agent Smith check this" &&
                  sent.RootElement.GetProperty("image").GetString() == "http://localhost:8800/media/fixture.png" &&
                  sent.RootElement.GetProperty("mentions")[0].GetString() == "Agent Smith",
                "retry reuses the uploaded image and sends text and the full mention together");

            window.AddAttachments([image]);
            Check(Control<Button>("SendButton").IsEnabled && attachment.Visibility == Visibility.Visible,
                "adding an image enables send with an empty text box");
            Click("SendButton");
            PumpUntil(() => fixture.Sends == 3 && attachment.Visibility == Visibility.Collapsed, "an image can be sent by itself");
            Control<TextBox>("NewRoomBox").Text = "共享研发";
            Click("CreateRoomButton");
            PumpUntil(() => rooms.IsEnabled && Control<TextBlock>("RoomTitle").Text == "共享研发" && rooms.Items.Count == 3,
                "shared room creation uses the server route and selects the newly created room");
            VerifyLocalRoomWindow(directory, image);
        }
        finally
        {
            window.Close();
            SynchronizationContext.SetSynchronizationContext(previousContext);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void VerifyLocalRoomWindow(string directory, string image)
    {
        var path = Path.Combine(directory, "local");
        var config = Path.Combine(path, "config.json");
        var storePath = Path.Combine(path, "rooms");
        var window = new GroupChatWindow(config, (_, _, _) => throw new InvalidOperationException("Unexpected shared server"),
            new LocalChatStore(storePath));
        try
        {
            T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, window));
            var rooms = Control<ComboBox>("RoomBox");
            Check(rooms.IsEnabled && Control<TextBlock>("RoomTitle").Text == "大厅",
                "a clean installation opens the local lobby without a server or token");
            Control<TextBox>("NewRoomBox").Text = "研讨室 🚀";
            Click("CreateRoomButton");
            Check(rooms.IsEnabled && Control<TextBlock>("RoomTitle").Text == "研讨室 🚀" && rooms.Items.Count == 2,
                "the desktop create action immediately joins and lists a new room");
            var roomId = ((RoomInfo)rooms.SelectedItem).Id;
            Click("AddAiButton");
            Control<TextBox>("AgentNameBox").Text = "代码审阅";
            Click("AgentJoinButton");
            Click("AddAiButton");
            Control<TextBox>("AgentNameBox").Text = "历史助手";
            var discovered = Control<ComboBox>("AgentSessionBox");
            discovered.ItemsSource = new[] { new CodexRoomSession("known-session", "现有会话", "G:/fixture") };
            discovered.SelectedIndex = 0;
            Click("AgentJoinButton");
            Check(Control<ListBox>("MemberList").Items.OfType<GroupChatWindow.MemberRow>().Where(member => member.IsAi)
                    .Select(member => member.Name).ToHashSet().SetEquals(["代码审阅", "历史助手"]),
                "the room lists agents by their member name, whether or not history was selected");
            var doc = Path.Combine(path, "笔记.txt");
            File.WriteAllText(doc, "persisted file bytes");
            var fileDrop = new DataObject(DataFormats.FileDrop, new[] { image, doc });
            var clipboardImage = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
                new byte[] { 255, 128, 0, 255 }, 4);
            Check(window.AddAttachmentsFromData(fileDrop) &&
                  window.AddAttachmentsFromData(new DataObject(DataFormats.Bitmap, clipboardImage)) &&
                  !window.AddAttachmentsFromData(new DataObject(DataFormats.UnicodeText, "text")),
                "files and screenshot data enter the attachment queue while plain text keeps normal paste behavior");
            var attachments = Control<ItemsControl>("AttachmentPanel");
            Check(attachments.Items.Count == 3 && Control<Button>("AttachmentButton").Content.Equals("+"),
                "the plus composer displays multiple removable pending attachments");
            Control<TextBox>("InputBox").Text = "附件测试";
            Click("SendButton");
            var messages = Control<ListBox>("MessageList");
            PumpUntil(() => messages.Items.Count == 1 && attachments.Items.Count == 0,
                "sending attaches all files to one real local message");

            var reopened = new LocalChatStore(storePath);
            var history = reopened.Read(roomId, 0).Messages;
            var saved = history.Single();
            Check(saved.Text == "附件测试" && saved.Attachments?.Count == 3 &&
                  saved.Attachments.Any(attachment => attachment.Name == "剪贴板图片.png") &&
                  File.ReadAllText(reopened.AttachmentPath(saved.Attachments.Single(attachment => attachment.Name == "笔记.txt").Location))
                      == "persisted file bytes" && reopened.Read("main", 0).Messages.Count == 0,
                "a new storage instance reloads the room, message and bytes and isolates the lobby");
            var agents = reopened.Agents(roomId);
            Check(agents.Single(agent => agent.Name == "代码审阅").SourceThreadId is null &&
                  agents.Single(agent => agent.Name == "历史助手").SourceThreadId == "known-session" &&
                  agents.Select(agent => agent.MemberId).Distinct().Count() == 2,
                "reopening keeps agent identities and optional history separate");
        }
        finally { window.Close(); }

        var unavailableConfig = Path.Combine(path, "legacy.json");
        File.WriteAllText(unavailableConfig, """{"url":"http://localhost:8800","token":"old-token","name":"Tester","room":"main"}""");
        var unavailable = new GroupChatWindow(unavailableConfig, (url, token, id) =>
            new RoomChatClient(url, token, id, new UnavailableChatFixture()), new LocalChatStore(storePath));
        try
        {
            unavailable.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, unavailable));
            PumpUntil(() => unavailable.FindName("RoomStatus") is TextBlock { Text: "本机房间" },
                "an unavailable remembered server automatically falls back to local rooms");
            Check(unavailable.FindName("TokenBox") is PasswordBox { Password: "old-token" },
                "fallback keeps the shared-service configuration available to reconnect later");
        }
        finally { unavailable.Close(); }
    }

    private static async Task VerifyRoomAgentsAsync()
    {
        await WithConnectionFixtureAsync("chat-room", async (client, directory) =>
        {
            var connector = new CodexRoomConnector(client);
            var sessions = await connector.DiscoverAsync(CancellationToken.None);
            Check(sessions.Single() == new CodexRoomSession("source-1", "已有会话", "G:/fixture"),
                "the native App Server client discovers an existing Codex session");
            var store = new LocalChatStore(Path.Combine(directory, "rooms"));
            var info = store.Create("Agent fixture");
            var room = store.Open(info.Id);
            var destination = store.AddAgent(info.Id, "历史助手", "codex", sourceThreadId: sessions[0].Id);
            var file = Path.Combine(directory, "task.txt");
            File.WriteAllText(file, "fixture file");
            var attachment = (await room.UploadAsync(file, CancellationToken.None))!;
            var prompt = store.Append(info.Id, "Tester", "@历史助手 看附件", [destination.Name], [attachment]);
            await connector.ReplyAsync(room, destination, prompt, CancellationToken.None);
            await connector.ReplyAsync(room, destination, prompt, CancellationToken.None);
            var history = store.Read(info.Id, 0).Messages;
            var agent = store.Agents(info.Id).Single();
            var calls = Directory.GetFiles(directory, "*.requests").SelectMany(File.ReadAllLines).ToList();
            Check(agent.ThreadId == "room-fork-1" && calls.SequenceEqual(["thread/list", "thread/fork", "turn/start", "thread/resume", "turn/start"]) &&
                  history.Skip(1).All(message => message.From == agent.Name && message.Text == "房间内的实际回复") && history.Count == 3,
                "turn notifications become room replies and subsequent messages resume the saved branch");
            using var parameters = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "chat-turn.json")));
            Check(parameters.RootElement.GetProperty("threadId").GetString() == "room-fork-1" &&
                  parameters.RootElement.GetProperty("input")[0].GetProperty("text").GetString()!.Contains("task.txt"),
                "the selected room attachment is passed to the Codex branch");

            var fresh = store.AddAgent(info.Id, "代码审阅", "codex");
            var freshPrompt = store.Append(info.Id, "Tester", "@代码审阅 你好", [fresh.Name], []);
            await connector.ReplyAsync(room, fresh, freshPrompt, CancellationToken.None);
            await connector.ReplyAsync(room, fresh, freshPrompt, CancellationToken.None);
            var updated = store.Agents(info.Id).Single(member => member.MemberId == fresh.MemberId);
            calls = Directory.GetFiles(directory, "*.requests").SelectMany(File.ReadAllLines).ToList();
            Check(updated.ThreadId == "room-native-1" && updated.SourceThreadId is null &&
                  calls.TakeLast(4).SequenceEqual(["thread/start", "turn/start", "thread/resume", "turn/start"]) &&
                  store.Agents(info.Id).Single(member => member.MemberId == agent.MemberId).ThreadId == "room-fork-1",
                "an agent with no history starts its own thread and resumes it independently");

            var deepSeek = store.AddAgent(info.Id, "DeepSeek", "deepseek", model: DeepSeekRoomConnector.Model);
            var cloudPrompt = store.Append(info.Id, "Tester", "@DeepSeek 看附件", [deepSeek.Name], [attachment]);
            using var http = new HttpClient(new ChatDeepSeekFixture());
            await new DeepSeekRoomConnector(http).ReplyAsync(room, deepSeek, cloudPrompt, "fixture-key", CancellationToken.None);
            Check(store.Read(info.Id, 0).Messages.Last() is { From: "DeepSeek", Text: "DeepSeek 房间回复" },
                "DeepSeek posts its API response to the same local room");
            store.RemoveAgent(info.Id, deepSeek.Name);
            Check(store.Agents(info.Id).Count == 2 && store.State(info.Id).Members.Count == 2,
                "removing an AI updates both persisted membership and dispatch configuration");
        });
    }

    private sealed class ChatDeepSeekFixture : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var parts = body.RootElement.GetProperty("messages")[1].GetProperty("content");
            Check(request.RequestUri?.AbsoluteUri == "https://api.deepseek.com/chat/completions"
                  && request.Headers.Authorization?.Parameter == "fixture-key"
                  && parts[1].GetProperty("text").GetString()!.Contains("fixture file"),
                "DeepSeek uses the configured credential and includes the current text attachment");
            return new HttpResponseMessage
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"DeepSeek 房间回复"}}]}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class ChatRoomFixture
    {
        public Dictionary<string, string> Rooms { get; } = new() { ["main"] = "Main", ["other"] = "Other" };
        public int Uploads { get; set; }
        public int Sends { get; set; }
        public string LastMessage { get; set; } = string.Empty;
    }

    private sealed class ChatRoomHandler(ChatRoomFixture fixture, string room) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string backlog = """
                data: {"method":"room/backlog","params":{"messages":[{"id":1,"from":"Agent Smith","text":"hello","mentions":[],"at":1760000000000,"model":"fixture-model"},{"id":2,"from":"Tester","text":"world","mentions":[],"at":1760000001000}]}}
                """;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/rooms":
                    if (request.Method == HttpMethod.Post)
                    {
                        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                        var name = body.RootElement.GetProperty("name").GetString()!;
                        fixture.Rooms["created"] = name;
                        return Json(JsonSerializer.Serialize(new { id = "created", name }));
                    }
                    return Json(JsonSerializer.Serialize(new
                    {
                        rooms = fixture.Rooms.Select(room => new { id = room.Key, name = room.Value })
                    }));
                case "/state":
                    return Json(JsonSerializer.Serialize(new
                    {
                        room = fixture.Rooms[room],
                        id = room,
                        lastId = 2,
                        members = new[] { new { name = "Agent Smith", kind = "ai", online = true } }
                    }));
                case "/events":
                    return new HttpResponseMessage { Content = new StreamContent(new ChatEventStream(backlog + "\n\n")) };
                case "/upload":
                    fixture.Uploads++;
                    return Json("""{"url":"/media/fixture.png","size":68}""");
                case "/say":
                    fixture.LastMessage = await request.Content!.ReadAsStringAsync(ct);
                    fixture.Sends++;
                    return fixture.Sends == 1
                        ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                        : Json("""{"id":3,"from":"Tester","text":"","mentions":[],"at":1760000002000}""");
                default:
                    return Json("{}");
            }
        }

        private static HttpResponseMessage Json(string body) => new()
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private sealed class UnavailableChatFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    private sealed class ChatEventStream(string data) : MemoryStream(Encoding.UTF8.GetBytes(data))
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position < Length) return await base.ReadAsync(buffer, ct);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 0;
        }
    }
}
