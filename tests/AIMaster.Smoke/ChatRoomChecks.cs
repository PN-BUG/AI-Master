using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    private static async Task VerifyCodexDesktopRoomAsync()
    {
        var name = "aimaster-room-" + Guid.NewGuid().ToString("N");
        var thread = Guid.NewGuid().ToString();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serve = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(token);
            foreach (var method in new[] { "initialize", "thread-owner-discovery", "thread-follower-start-turn",
                         "thread-follower-interrupt-turn" })
            {
                using var request = await CodexDesktopIpcClient.ReadFrameAsync(server, token);
                var frame = request.RootElement;
                Check(frame.GetProperty("method").GetString() == method, "Codex connects to the native owner in order");
                var parameters = frame.GetProperty("params");
                if (method != "initialize") Check(parameters.GetProperty("conversationId").GetString() == thread,
                    "Codex desktop IPC addresses the exact room thread");
                if (method.StartsWith("thread-follower"))
                    Check(frame.GetProperty("targetClientId").GetString() == "desktop-owner",
                        "Codex sends only to the discovered desktop owner");
                if (method == "thread-follower-start-turn")
                    Check(parameters.GetProperty("turnStart").GetProperty("request").GetProperty("sandboxPolicy")
                            .GetProperty("type").GetString() == "readOnly",
                        "Codex desktop receives the room sandbox policy with the native prompt");
                object result = method == "initialize" ? new { clientId = "room-follower" }
                    : method == "thread-follower-start-turn" ? new { turn = new { id = "exact-turn" } } : new { };
                await CodexDesktopIpcClient.WriteFrameAsync(server, new
                {
                    type = "response", requestId = frame.GetProperty("requestId").GetString(),
                    method, resultType = "success", handledByClientId = "desktop-owner", result
                }, token);
            }
        }, token);
        using var client = await CodexDesktopRoomClient.TryOpenAsync(thread, null, token, name);
        Check(client is not null, "the room connects to the app's live Codex owner");
        var turn = await client!.StartAsync(thread, new JsonObject
        {
            ["threadId"] = thread, ["sandboxPolicy"] = new JsonObject { ["type"] = "readOnly" }
        }, token);
        Check(turn == "exact-turn", "the room retains the exact native turn identified by Codex");
        await client.InterruptAsync(thread, turn, token);
        await serve;
    }

    private static async Task VerifyHarnessRoomOutputAsync()
    {
        using var stdout = new StringReader("""
            {"type":"session","sessionId":"session-fixture"}
            {"type":"status","phase":"turn_start"}
            {"type":"status","phase":"step_start","step":1}
            {"type":"thinking","text":"先看代码。"}
            {"type":"tool_call","tool":"read","input":{"path":"a.cs"}}
            {"type":"text","text":"intermediate"}
            {"type":"final","reason":{"kind":"completed"},"sessionId":"session-fixture","text":" 你好，聊天室 "}
            """);
        var live = new List<string>();
        string? nativeId = null;
        var publishedBeforeProgress = false;
        var parsed = await DeepSeekHarnessRoomConnector.ReadOutputAsync(stdout, CancellationToken.None, item =>
        {
            if (live.Count == 0) publishedBeforeProgress = nativeId == "session-fixture";
            live.Add(item);
        }, id => nativeId = id);
        Check(publishedBeforeProgress && parsed is { Reply: "你好，聊天室", SessionId: "session-fixture" } &&
              live.Any(item => item.Contains("开始处理")) &&
              live.Any(item => item.Contains("先看代码")) &&
              live.Any(item => item.Contains("调用 read")),
            "Harness reports its native session and live reasoning/tool progress");

        using var failure = new StringReader("""
            {"type":"final","reason":{"kind":"error","error":{"code":"QUOTA","message":"secret diagnostic"}},"text":"partial"}
            """);
        var error = await DeepSeekHarnessRoomConnector.ReadOutputAsync(failure, CancellationToken.None);
        Check(error is { Reply: null, ErrorCode: "QUOTA" } &&
              DeepSeekHarnessRoomConnector.DescribeFailure(error.ErrorCode, 1, useGo: true) == "OpenCode Go 额度不足。",
            "Harness shows the provider error category without exposing raw diagnostics or partial answers");

        var go = DeepSeekHarnessRoomConnector.CreateStartInfo(@"C:\Harness CLI\dsh.cmd", @"C:\Room",
            "fixture-key", @"C:\Temp & files\route.yml");
        Check(go.Arguments.Contains("--profile headless --patch") && !go.Arguments.Contains("fixture-key") &&
              go.Environment["OPENCODE_GO_API_KEY"] == "fixture-key" &&
              go.Environment["AIMASTER_DSH_PATCH"] == @"C:\Temp & files\route.yml",
            "the Go model overlay uses the existing Harness launcher without putting its key on the command line");

        var writable = DeepSeekHarnessRoomConnector.CreateStartInfo(@"C:\Harness CLI\dsh.cmd", @"C:\Room",
            "fixture-key", null, "workspace-write", "session-fixture");
        Check(writable.Arguments.Contains("--permission-mode workspace-write") &&
              writable.Arguments.Contains("--session-id session-fixture") &&
              !writable.Arguments.Contains("fixture-key"),
            "Harness resumes the native session and applies the authorized write mode without exposing the key");
    }

    private static async Task VerifyHarnessSessionAsync()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "harness-session-" + Guid.NewGuid().ToString("N"));
        var roomDirectory = Path.Combine(root, "project");
        var fixture = Path.Combine(root, "fixture");
        Directory.CreateDirectory(roomDirectory);
        Directory.CreateDirectory(fixture);
        File.WriteAllText(Path.Combine(fixture, "dsh.cmd"), """
            @echo off
            set /a n=0
            if exist "%~dp0count.txt" set /p n=<"%~dp0count.txt"
            set /a n+=1
            > "%~dp0count.txt" echo %n%
            echo %* > "%~dp0args%n%.txt"
            echo {"type":"session","sessionId":"session-fixture"}
            echo {"type":"thinking","text":"正在读取房间上下文。"}
            echo {"type":"final","reason":{"kind":"completed"},"sessionId":"session-fixture","text":"会话回复"}
            """.ReplaceLineEndings("\r\n"));
        try
        {
            var store = new LocalChatStore(root);
            var room = store.Create("会话");
            store.SetProjectDirectory(room.Id, roomDirectory);
            var agent = store.AddAgent(room.Id, "Harness", DeepSeekHarnessRoomConnector.Provider, owner: "我",
                connection: new RoomAgentConnection(LauncherPath: Path.Combine(fixture, "dsh.cmd")),
                writeAccess: true);
            var first = store.Append(room.Id, "我", "第一条问题", ["Harness"], null);
            await DeepSeekHarnessRoomConnector.ReplyAsync(store.Open(room.Id), agent, first, null, null,
                CancellationToken.None);
            var saved = store.Agents(room.Id).Single(candidate => candidate.MemberId == agent.MemberId);
            var second = store.Append(room.Id, "我", "第二条问题", ["Harness"], null);
            await DeepSeekHarnessRoomConnector.ReplyAsync(store.Open(room.Id), saved, second, null, null,
                CancellationToken.None);
            var args = File.ReadAllText(Path.Combine(fixture, "args2.txt"));
            var firstArgs = File.ReadAllText(Path.Combine(fixture, "args1.txt"));
            Check(saved.ThreadId == "session-fixture" && saved.LastMessageId == first.Id &&
                  !firstArgs.Contains("--session-id") &&
                  args.Contains("--session-id session-fixture") &&
                  args.Contains("--permission-mode workspace-write"),
                "Harness starts a native session, resumes it, and applies the write grant");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void VerifyRoomProjectDirectory()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "project-room-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var directory = Path.Combine(root, "project");
        Directory.CreateDirectory(directory);
        foreach (var legacy in new[] { "old", "conflict" })
        {
            var models = legacy == "old"
                ? new[] { new RoomAgent("Old", WorkingDirectory: directory) }
                : new[] { new RoomAgent("Old", WorkingDirectory: directory), new RoomAgent("Other", WorkingDirectory: root) };
            File.WriteAllText(Path.Combine(root, $"room-{legacy}.json"), JsonSerializer.Serialize(new
            {
                Id = legacy, Name = legacy, Messages = Array.Empty<RoomMessage>(),
                Members = Array.Empty<RoomMember>(), Agents = models
            }));
        }
        var store = new LocalChatStore(root);
        Check(store.GetProjectDirectory("old") == directory &&
              store.GetProjectDirectory("conflict") is null,
            "unambiguous legacy directories migrate to the room while conflicting ones stay unbound");
        var first = store.Create("第一组");
        var second = store.Create("第二组");
        store.SetProjectDirectory(first.Id, directory);
        var reopened = new LocalChatStore(root);
        Check(reopened.GetAgentDirectory(first.Id) == directory &&
              reopened.GetAgentDirectory(second.Id) != directory &&
              reopened.GetAgentDirectory(second.Id) != reopened.GetAgentDirectory("main"),
            "room bindings persist independently and unbound rooms have separate workspaces");
        store.SetProjectDirectory("old", null);
        Check(new LocalChatStore(root).GetProjectDirectory("old") is null,
            "unbinding a migrated room does not restore the legacy Agent directory");

        var otherProject = Directory.CreateDirectory(Path.Combine(root, "other-project")).FullName;
        store.AddProjectDirectories(first.Id, [otherProject, directory]);
        var pinned = store.AddAgent(first.Id, "Pinned", "codex", owner: "Tester", writeAccess: true,
            projectDirectory: directory);
        var follower = store.AddAgent(first.Id, "Default", DeepSeekHarnessRoomConnector.Provider, writeAccess: true);
        store.SetAgentThread(first.Id, pinned.MemberId, "native-pinned", null);
        store.SetAgentThread(first.Id, follower.MemberId, "native-default", null);
        store.SetProjectDirectory(first.Id, otherProject);
        reopened = new LocalChatStore(root);
        var members = reopened.Agents(first.Id);
        pinned = members.Single(agent => agent.Name == "Pinned");
        follower = members.Single(agent => agent.Name == "Default");
        Check(reopened.GetProjectDirectories(first.Id).SequenceEqual([directory, otherProject]) &&
              reopened.GetAgentDirectory(first.Id, pinned) == directory &&
              reopened.GetAgentDirectory(first.Id, follower) == otherProject &&
              pinned.ThreadId == "native-pinned" && pinned.WriteAccess && follower.ThreadId is null && !follower.WriteAccess,
            "multiple project bindings persist and only changed effective directories reset session and grant");
        reopened.RemoveProjectDirectory(first.Id, directory);
        pinned = new LocalChatStore(root).Agents(first.Id).Single(agent => agent.Name == "Pinned");
        Check(pinned is { ProjectDirectory: null, ThreadId: null, WriteAccess: false },
            "removing an explicitly assigned directory revokes the previous session binding and write grant");

        var agentRoot = Path.Combine(AppContext.BaseDirectory, "agent-write-" + Guid.NewGuid().ToString("N"));
        var agentStore = new LocalChatStore(agentRoot);
        var writeRoom = agentStore.Create("写入测试");
        var writeAgent = agentStore.AddAgent(writeRoom.Id, "写入助手", DeepSeekHarnessRoomConnector.Provider,
            owner: "Tester", writeAccess: true);
        agentStore.ConfigureAgent(writeRoom.Id, writeAgent, "Tester", "写入助手", true, true, null,
            writeAccess: false);
        var reloadedAgent = new LocalChatStore(agentRoot).Agents(writeRoom.Id).Single();
        Check(writeAgent.WriteAccess && !reloadedAgent.WriteAccess,
            "an agent's room write grant persists and can be revoked");
    }

    private static void VerifyRoomCollaboration()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "collaboration-" + Guid.NewGuid().ToString("N"));
        var store = new LocalChatStore(directory);
        var room = store.Create("协作测试");
        var task = store.SaveCollaboration(room.Id, new RoomCollaboration(Guid.NewGuid(), DateTimeOffset.Now,
            "交付导出功能", "Tester", "a", "Planner", "b", "Worker", null));
        RoomCollaboration Accept(string result) =>
            store.SaveCollaboration(room.Id, CollaborationProtocol.ApplyReply(task, result));

        task = Accept("""{"action":"plan","text":"按格式导出，并验证样本"}""");
        Check(task.Phase == CollaborationPhase.Working && task.History.Single().Actor == "Planner",
            "a saved plan hands the task to the worker and records its author");
        task = Accept("""{"action":"ask_planner","text":"未知所需格式"}""");
        Check(task.Phase == CollaborationPhase.Consulting && task.History.Last().Actor == "Worker",
            "the worker question is routed back to the planner");
        task = Accept("""{"action":"clarify","text":"选择格式","options":["CSV","Excel","CSV"]}""");
        var reloaded = new LocalChatStore(directory);
        task = reloaded.Collaborations(room.Id).Single();
        Check(task.Phase == CollaborationPhase.WaitingForUser && task.Options.SequenceEqual(["CSV", "Excel"]),
            "a restarted task retains its pending question and choices");
        task = reloaded.SaveCollaboration(room.Id, task.ApplyAnswer("JSON（自定义回答）"));
        Check(task.Phase == CollaborationPhase.Consulting && CollaborationProtocol.Request(task).Contains("JSON（自定义回答）"),
            "a custom user answer returns to the planner with the original context");
        task = reloaded.SaveCollaboration(room.Id, CollaborationProtocol.ApplyReply(task, """{"action":"answer","text":"按 JSON 格式实现"}"""));
        task = reloaded.SaveCollaboration(room.Id, CollaborationProtocol.ApplyReply(task, """{"action":"done","text":"已完成并验证"}"""));
        Check(task.Finished && task.Phase == CollaborationPhase.Done && task.Turns == 5 && task.History.Count == 6,
            "the task records the complete handoff, user answer, and final delivery");
    }

    private static void VerifyChatRoom()
    {
        LocalizationService.Initialize(LocalizationService.Chinese);
        VerifyRoomAgentsAsync().GetAwaiter().GetResult();
        VerifyCodexDesktopRoomAsync().GetAwaiter().GetResult();
        VerifyRoomInterruptionAsync().GetAwaiter().GetResult();
        VerifyRoomInactivityTimeoutAsync().GetAwaiter().GetResult();
        VerifyRoomCollaboration();
        VerifyRoomProjectDirectory();
        VerifyExternalRoomAgentsAsync().GetAwaiter().GetResult();
        VerifyHarnessRoomOutputAsync().GetAwaiter().GetResult();
        VerifyHarnessSessionAsync().GetAwaiter().GetResult();
        VerifyDshProjectsAsync().GetAwaiter().GetResult();
        var copyAttempts = 0;
        const string clipboardText = "第一行\n第二行";
        Check(WindowsClipboardText.CopyWithRetryAsync(clipboardText, text =>
                text == clipboardText && ++copyAttempts == 3, CancellationToken.None).GetAwaiter().GetResult()
              && copyAttempts == 3, "chat copy retries temporary clipboard contention and keeps the text");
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
            Control<TextBox>("UrlBox").Text = "https://chat.example.test#room=other";
            Click("ConnectButton");
            PumpUntil(() => Control<ListBox>("RoomBox").IsEnabled && Control<TextBlock>("RoomTitle").Text == "Other",
                "a public HTTPS invitation selects the named room");
            Control<ListBox>("RoomBox").SelectedIndex = 0;
            PumpUntil(() => Control<ListBox>("RoomBox").IsEnabled && Control<TextBlock>("RoomTitle").Text == "Main",
                "chat room connects and receives the backlog");
            Check(Control<ListBox>("MessageList").Items.Count == 2, "room backlog is displayed");

            var search = Control<TextBox>("SearchBox");
            Control<Border>("SearchPanel").Visibility = Visibility.Visible;
            var root = (FrameworkElement)window.Content;
            root.Measure(new System.Windows.Size(850, 580));
            root.Arrange(new Rect(0, 0, 850, 580));
            root.UpdateLayout();
            Check(Control<ListBox>("MessageList").ActualHeight > 250 && search.ActualWidth > 160,
                "the conversation and search field retain usable space at minimum width");
            VerifySelectableMessageBody(window, Control<ListBox>("MessageList"));
            var quotePanel = Control<Border>("QuotePanel");
            Check(quotePanel.Visibility == Visibility.Visible && Control<TextBlock>("QuoteExcerpt").Text == "ello @Tester",
                "quoting a selection shows only the selected text in the composer");

            search.Text = "fixture-model";
            Check(Control<ListBox>("MessageList").Items.Count == 1, "search matches a message model");
            search.Text = "hello";
            Check(Control<ListBox>("MessageList").Items.Count == 1, "search matches message text");
            search.Clear();
            Check(Control<ListBox>("MessageList").Items.Count == 2, "clearing search restores the conversation");

            var input = Control<TextBox>("InputBox");
            input.Text = "@Agent Smith check this";
            window.AddAttachments([image]);
            var rooms = Control<ListBox>("RoomBox");
            rooms.SelectedIndex = 1;
            PumpUntil(() => rooms.IsEnabled && Control<TextBlock>("RoomTitle").Text == "Other", "switches rooms");
            Check(input.Text.Length == 0 && Control<ItemsControl>("AttachmentPanel").Visibility == Visibility.Collapsed &&
                  quotePanel.Visibility == Visibility.Collapsed,
                "a different room starts with its own draft");
            input.Text = "Other draft";
            rooms.SelectedIndex = 0;
            PumpUntil(() => rooms.IsEnabled && Control<TextBlock>("RoomTitle").Text == "Main", "returns to the original room");

            var attachment = Control<ItemsControl>("AttachmentPanel");
            Check(input.Text == "@Agent Smith check this" && attachment.Visibility == Visibility.Visible &&
                  quotePanel.Visibility == Visibility.Visible,
                "switching back restores draft text, the image and the quote");
            Click("SendButton");
            PumpUntil(() => fixture.Sends == 1 && Control<Button>("SendButton").IsEnabled, "failed send restores the send action");
            Check(input.Text == "@Agent Smith check this" && fixture.Uploads == 1 && attachment.Visibility == Visibility.Visible &&
                  quotePanel.Visibility == Visibility.Visible,
                "failure retains the text, uploaded attachment and quote");
            Click("SendButton");
            PumpUntil(() => fixture.Sends == 2 && attachment.Visibility == Visibility.Collapsed, "retry sends and clears the attachment");
            using var sent = JsonDocument.Parse(fixture.LastMessage);
            var sentText = sent.RootElement.GetProperty("text").GetString();
            var mentions = sent.RootElement.GetProperty("mentions");
            Check(input.Text.Length == 0 && fixture.Uploads == 1 && quotePanel.Visibility == Visibility.Collapsed &&
                  sentText == "> 引用 Agent Smith · #1\n> ello @Tester\n\n@Agent Smith check this" &&
                  sent.RootElement.GetProperty("image").GetString() == "https://chat.example.test/media/fixture.png" &&
                  mentions.GetArrayLength() == 1 && mentions[0].GetString() == "Agent Smith",
                "retry sends the quote and draft together without notifying people mentioned only in the quote");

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
            VerifyChatNavigationLayout(directory);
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
        var localStore = new LocalChatStore(storePath);
        var window = new GroupChatWindow(config, (_, _, _) => throw new InvalidOperationException("Unexpected shared server"),
            localStore);
        try
        {
            T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, window));
            var rooms = Control<ListBox>("RoomBox");
            Check(rooms.IsEnabled && Control<TextBlock>("RoomTitle").Text == "大厅",
                "a clean installation opens the local lobby without a server or token");
            Control<TextBox>("NewRoomBox").Text = "研讨室 🚀";
            Click("CreateRoomButton");
            Check(rooms.IsEnabled && Control<TextBlock>("RoomTitle").Text == "研讨室 🚀" && rooms.Items.Count == 2,
                "the desktop create action immediately joins and lists a new room");
            var roomId = ((GroupChatWindow.RoomNavigationItem)rooms.SelectedItem).Id;
            localStore.SetProjectDirectory(roomId, path);
            Click("RoomProjectButton");
            Check(Control<TextBlock>("RoomProjectLocation").Text == path &&
                  Control<TextBlock>("RoomProjectCaption").Text.Contains(Path.GetFileName(path)),
                "the room sidebar displays the project binding independently of Agent settings");
            Click("RoomProjectButton");
            var additionalProject = Directory.CreateDirectory(Path.Combine(directory, "project-two")).FullName;
            localStore.AddProjectDirectories(roomId, [additionalProject]);
            Click("AddAiButton");
            Control<TextBox>("AgentNameBox").Text = "代码审阅";
            var projectPicker = Control<ComboBox>("AgentProjectBox");
            Check(projectPicker.Items.Count == 3, "Agent settings lists inherited and explicit project directories");
            projectPicker.SelectedIndex = 2;
            var modelPicker = Control<ComboBox>("AgentRuntimeModel");
            GroupChatWindow.SetModelChoices(modelPicker, [RoomModelOption.Named("codex-fixture", "Fixture Catalog")],
                "custom-model", "使用运行时默认");
            Check(modelPicker.Text == "custom-model" && modelPicker.Items.OfType<RoomModelOption>().Any(model =>
                      model.Id == "custom-model"), "the dropdown keeps an existing custom model");
            modelPicker.SelectedItem = modelPicker.Items.OfType<RoomModelOption>().Single(model => model.Id == "codex-fixture");
            Check(modelPicker.Text == "codex-fixture", "selecting a labeled item stores the model ID");
            Click("AgentJoinButton");
            Click("AddAiButton");
            Control<TextBox>("AgentNameBox").Text = "历史助手";
            var discovered = Control<ComboBox>("AgentSessionBox");
            var chosenThread = Guid.NewGuid().ToString();
            discovered.ItemsSource = new[] { new CodexRoomSession(chosenThread, "现有会话", path) };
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
            Check(agents.Single(agent => agent.Name == "代码审阅") is
                      { SourceThreadId: null, RequestedModel: "codex-fixture", ProjectDirectory: var codeProject } &&
                  codeProject == additionalProject &&
                  agents.Single(agent => agent.Name == "历史助手") is { SourceThreadId: null, ThreadId: var boundThread } &&
                  boundThread == chosenThread &&
                  agents.Select(agent => agent.MemberId).Distinct().Count() == 2,
                "reopening keeps agent identities and optional history separate");

            var launcherDirectory = Path.Combine(path, "Harness CLI & fixture");
            Directory.CreateDirectory(launcherDirectory);
            File.WriteAllText(Path.Combine(launcherDirectory, "dsh.cmd"), """
                @echo off
                %SystemRoot%\System32\findstr.exe /c:"@DeepSeek Harness" >nul || exit /b 1
                echo {"type":"thinking","text":"正在分析房间消息。"}
                if exist "%~dp0wait-for-interrupt" %SystemRoot%\System32\ping.exe -n 12 127.0.0.1 >nul
                %SystemRoot%\System32\ping.exe -n 3 127.0.0.1 >nul
                echo {"type":"final","reason":{"kind":"completed"},"text":"Harness fixture reply"}
                """.ReplaceLineEndings("\r\n"));
            var previousPath = Environment.GetEnvironmentVariable("PATH");
            Environment.SetEnvironmentVariable("PATH", launcherDirectory + Path.PathSeparator + previousPath);
            try
            {
                Click("AddAiButton");
                var providers = Control<ComboBox>("AgentProviderBox");
                providers.SelectedItem = providers.Items.OfType<ComboBoxItem>().Single(item =>
                    Equals(item.Tag, DeepSeekHarnessRoomConnector.Provider));
                Check(Control<TextBlock>("HarnessAvailability").ToolTip is string launcher &&
                      launcher == Path.Combine(launcherDirectory, "dsh.cmd"),
                    "the invitation panel detects the Harness launcher");
                Click("AgentJoinButton");
                Control<TextBox>("InputBox").Text = "@DeepSeek Harness 你好";
                Click("SendButton");
                PumpUntil(() => Control<Border>("AgentProgressPanel").Visibility == Visibility.Visible,
                    "the chat window shows live Harness reasoning progress");
                PumpUntil(() => messages.Items.OfType<GroupChatWindow.RoomRow>().Any(message =>
                        message.Name == "DeepSeek Harness" && message.Text == "Harness fixture reply"),
                    "the full Harness mention reaches the CLI and returns its reply to the room");
                PumpUntil(() => Control<Border>("AgentProgressPanel").Visibility == Visibility.Collapsed,
                    "the reasoning panel clears after the reply arrives");
                File.WriteAllText(Path.Combine(launcherDirectory, "wait-for-interrupt"), "");
                Control<TextBox>("InputBox").Text = "@DeepSeek Harness 停止测试";
                Click("SendButton");
                var interrupt = Control<Button>("InterruptAiButton");
                try
                {
                    PumpUntil(() => interrupt.IsEnabled && Control<Border>("AgentProgressPanel").Visibility == Visibility.Visible,
                        "the room offers interruption while a reply is running");
                }
                catch (InvalidOperationException ex)
                {
                    var last = localStore.Read(roomId, 0).Messages.Last();
                    throw new InvalidOperationException($"Interrupt enabled={interrupt.IsEnabled}, progress={Control<Border>("AgentProgressPanel").Visibility}, last={last.Text}, mentions={string.Join(",", last.Mentions)}", ex);
                }
                Check(!Control<Button>("NewConversationButton").IsEnabled,
                    "a new conversation cannot replace the context of an active reply");
                Click("InterruptAiButton");
                PumpUntil(() => interrupt.Visibility == Visibility.Collapsed &&
                    Control<Border>("AgentProgressPanel").Visibility == Visibility.Collapsed,
                    "interrupting stops the Harness operation and clears live progress");
                Check(localStore.Read(roomId, 0).Messages.Count(message => message.Text == "Harness fixture reply") == 1 &&
                      localStore.Read(roomId, 0).Messages.Any(message => message.Text == "@DeepSeek Harness 停止测试"),
                    "interrupt keeps the sent prompt and suppresses the canceled reply");
                Check(new LocalChatStore(storePath).Agents(roomId).Any(agent =>
                        agent.Name == "DeepSeek Harness" && agent.Provider == DeepSeekHarnessRoomConnector.Provider),
                    "the Harness invitation is saved as its own provider");

                var list = Control<ListBox>("MemberList");
                list.SelectedItem = list.Items.OfType<GroupChatWindow.MemberRow>()
                    .Single(member => member.Name == "DeepSeek Harness");
                Click("EditAgentButton");
                Control<TextBox>("AgentNameBox").Text = "Harness 助手";
                Control<CheckBox>("AgentReplyEnabled").IsChecked = false;
                Click("AgentJoinButton");
                Click("TeamSettingsButton");
                Control<TextBox>("TeamNameBox").Text = "开发组";
                Click("SaveTeamButton");
                var configured = new LocalChatStore(storePath).Agents(roomId)
                    .Single(agent => agent.Provider == DeepSeekHarnessRoomConnector.Provider);
                Check(configured is { Name: "Harness 助手", Enabled: false } &&
                      list.Items.OfType<GroupChatWindow.MemberRow>().Any(member =>
                          member.Name == configured.Name && member.Group == "我的团队 · 开发组" && member.StatusText == "已暂停"),
                    "editing and pausing an AI persists its settings and groups it with its owner");

                File.WriteAllText(Path.Combine(launcherDirectory, "dsh.cmd"), """
                    @echo off
                    %SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0collaboration.ps1"
                    """.ReplaceLineEndings("\r\n"));
                File.WriteAllText(Path.Combine(launcherDirectory, "collaboration.ps1"), """
                    [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
                    $task = [Console]::In.ReadToEnd()
                    if ($task.Contains('你是规划者。给实现者')) {
                        $text = '{"action":"plan","text":"export plan"}'
                    } elseif ($task.Contains('你是规划者。回答实现者') -and !$task.Contains('decision from user')) {
                        $text = '{"action":"clarify","text":"Choose a format","options":["CSV","Excel"]}'
                    } elseif ($task.Contains('你是规划者。回答实现者')) {
                        $text = '{"action":"answer","text":"planner resolved the question"}'
                    } elseif (!$task.Contains('planner resolved the question')) {
                        $text = '{"action":"ask_planner","text":"what format should I use?"}'
                    } else {
                        $text = '{"action":"done","text":"verified delivery"}'
                    }
                    @{ type = 'final'; reason = @{ kind = 'completed' }; text = $text } | ConvertTo-Json -Compress
                    """, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                var planner = localStore.AddAgent(roomId, "Planner Fixture", DeepSeekHarnessRoomConnector.Provider);
                var worker = localStore.AddAgent(roomId, "Worker Fixture", DeepSeekHarnessRoomConnector.Provider);
                Click("CollaborationButton");
                var plannerBox = Control<ComboBox>("CollaborationPlanner");
                var workerBox = Control<ComboBox>("CollaborationWorker");
                plannerBox.SelectedItem = plannerBox.Items.OfType<RoomAgent>().Single(agent => agent.MemberId == planner.MemberId);
                workerBox.SelectedItem = workerBox.Items.OfType<RoomAgent>().Single(agent => agent.MemberId == worker.MemberId);
                Control<ComboBox>("CollaborationProjectBox").SelectedIndex = 2;
                Control<TextBox>("CollaborationGoal").Text = "export data";
                Click("StartCollaborationButton");
                var status = Control<TextBlock>("CollaborationStatus");
                Check(interrupt.IsEnabled, "interruption is available in the collaboration view");
                Click("InterruptAiButton");
                var resume = Control<Button>("ResumeCollaborationButton");
                PumpUntil(() => resume.Visibility == Visibility.Visible && !interrupt.IsEnabled,
                    "interruption pauses collaboration at a resumable stage");
                Click("ResumeCollaborationButton");
                PumpUntil(() => status.Text == "等待你回答", "the task card shows progress until the planner asks the user", TimeSpan.FromSeconds(20));
                Check(localStore.Collaborations(roomId).Single().ProjectDirectory == additionalProject,
                    "a collaboration can run in a project other than the room default");
                Check(Control<TextBlock>("CollaborationQuestion").Text == "Choose a format" &&
                      Control<ItemsControl>("CollaborationOptions").Items.OfType<string>().SequenceEqual(["CSV", "Excel"]) &&
                      Control<Button>("CollaborationButton").Content.ToString()!.Contains("待答"),
                    "the task card shows clickable choices and a pending-answer indicator");
                Control<TextBox>("CollaborationAnswer").Text = "decision from user";
                Click("SubmitCollaborationAnswerButton");
                PumpUntil(() => status.Text == "已完成", "submitting the answer resumes the planner and worker automatically", TimeSpan.FromSeconds(20));
                Check(Control<ItemsControl>("CollaborationHistory").Items.OfType<CollaborationEntry>().Any(entry =>
                          entry.Actor == "Worker Fixture" && entry.Text == "verified delivery"),
                    "the completed task card shows the worker's final delivery");

                Click("AddAiButton");
                providers.SelectedItem = providers.Items.OfType<ComboBoxItem>().Single(item =>
                    Equals(item.Tag, CompatibleRoomConnector.Provider));
                Control<TextBox>("AgentEndpointBox").Text = "http://localhost:11434/v1";
                Control<ComboBox>("AgentRuntimeModel").Text = "fixture-local";
                Click("AgentJoinButton");
                var external = new LocalChatStore(storePath).Agents(roomId)
                    .Single(agent => agent.Provider == CompatibleRoomConnector.Provider);
                Check(external.RequestedModel == "fixture-local" &&
                      external.Connection?.Endpoint == "http://localhost:11434/v1/",
                    "normal Agent settings persist a compatible endpoint and selected model");
            }
            finally { Environment.SetEnvironmentVariable("PATH", previousPath); }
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

    private static void VerifyChatNavigationLayout(string directory)
    {
        var path = Path.Combine(directory, "layout");
        var store = new LocalChatStore(Path.Combine(path, "rooms"));
        var project = store.Create("研发讨论");
        store.Create("版本发布");
        store.UpdateMember(project.Id, "我", join: true);
        var agent = store.AddAgent(project.Id, "Codex", "codex", model: "gpt-6",
            owner: "我", inTeam: true);
        store.AddAgent(project.Id, "DeepSeek", "deepseek", model: DeepSeekRoomConnector.Model, owner: "我", inTeam: true);
        store.Append(project.Id, "我", "@Codex 看一下这次发布前还有哪些地方需要检查？", [agent.Name], null);
        store.Append(project.Id, agent.Name,
            "**发布前检查**\n\n先核对安装后的首次启动和旧版配置迁移，再检查不同窗口宽度下的房间列表、成员面板和消息区。"
            + "\n\n1. 确认旧房间与草稿仍能加载。\n2. @我 运行 `--chat-room-tests` 验证消息复制和协作入口。",
            ["我"], null, "gpt-6");
        store.Append(project.Id, "我", "好", [], null);
        var window = new GroupChatWindow(Path.Combine(path, "config.json"),
            (_, _, _) => throw new InvalidOperationException("Unexpected shared server"), store);
        try
        {
            T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var root = (FrameworkElement)window.Content;
            void Layout(int width, int height)
            {
                root.Measure(new Size(width, height));
                root.Arrange(new Rect(0, 0, width, height));
                root.UpdateLayout();
            }
            void Preview(string fileName, int width, int height)
            {
                var output = Environment.GetEnvironmentVariable("AIMASTER_CHAT_PREVIEW_DIR");
                if (string.IsNullOrWhiteSpace(output)) return;
                Directory.CreateDirectory(output);
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(root);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(output, fileName));
                encoder.Save(file);
            }

            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, window));
            var rooms = Control<ListBox>("RoomBox");
            rooms.SelectedItem = rooms.Items.OfType<GroupChatWindow.RoomNavigationItem>().Single(room => room.Id == project.Id);
            var roomRail = Control<Border>("RoomRail");
            var memberRail = Control<Border>("MemberRail");
            var messages = Control<Border>("ConversationTimeline");
            var composer = Control<Border>("ComposerSurface");
            Layout(1200, 735);
            Check(roomRail.Visibility == Visibility.Visible && memberRail.Visibility == Visibility.Visible &&
                  messages.ActualWidth > 600 && messages.ActualHeight > 390,
                "wide chat shows both sidebars while reserving most of the window for messages");
            Preview("chat-wide.png", 1200, 735);
            var nightBackground = ((SolidColorBrush)root.GetValue(Panel.BackgroundProperty)).Color;
            window.ApplyTheme(ThemeModes.Light);
            Layout(1200, 735);
            Check(((SolidColorBrush)root.GetValue(Panel.BackgroundProperty)).Color != nightBackground &&
                  ((SolidColorBrush)Control<Border>("RoomRail").Background).Color ==
                  ((SolidColorBrush)window.FindResource("Panel")).Color,
                "changing the theme repaints the already open conversation and sidebar");
            Preview("chat-light.png", 1200, 735);
            window.ApplyTheme(ThemeModes.Dark);

            var input = Control<TextBox>("InputBox");
            input.Text = "还需要检查更新入口。";
            Click("CollaborationButton");
            Check(composer.Visibility == Visibility.Collapsed && messages.Visibility == Visibility.Collapsed &&
                  Equals(Control<Button>("CollaborationButton").Tag, "Selected"),
                "the collaboration tab replaces the conversation and composer in the tab order");
            Click("ConversationTab");
            Check(input.Text == "还需要检查更新入口。" && composer.Visibility == Visibility.Visible,
                "returning to messages restores the unsent text");
            rooms.SelectedIndex = 0;
            Check(rooms.Items.OfType<GroupChatWindow.RoomNavigationItem>().Single(room => room.Id == project.Id)
                      .DraftVisibility == Visibility.Visible,
                "room navigation marks a room with an unsent draft");
            rooms.SelectedItem = rooms.Items.OfType<GroupChatWindow.RoomNavigationItem>().Single(room => room.Id == project.Id);
            Check(input.Text == "还需要检查更新入口。", "entering the marked room restores its draft");
            var previousMessages = store.Read(project.Id, 0).Messages.Count;
            var conversationButton = Control<Button>("NewConversationButton");
            Check(conversationButton.IsVisible || conversationButton.Visibility == Visibility.Visible,
                "local rooms display the new conversation action");
            Click("NewConversationButton");
            Click("NewConversationButton");
            Check(store.Read(project.Id, 0).Messages.Count == previousMessages + 1 &&
                  Control<ListBox>("MessageList").Items.OfType<GroupChatWindow.RoomRow>().Count(row => row.StartsConversation) == 1 &&
                  Control<ListBox>("MessageList").Items.Count == 1 && input.Text.Length == 0,
                "starting a conversation opens a separate timeline and draft");
            var newConversation = store.ActiveConversation(project.Id);
            input.Text = "新对话草稿";
            Click("QuoteConversationButton");
            var quoteMenu = Control<Button>("QuoteConversationButton").ContextMenu;
            ((MenuItem)quoteMenu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            quoteMenu.IsOpen = false;
            Check(((TextBlock)window.FindName("QuoteExcerpt")).Text.Contains("发布前检查") && input.Text == "新对话草稿",
                "quoting another conversation previews its prior messages without changing the current draft");
            Layout(1200, 735);
            Preview("chat-new-conversation.png", 1200, 735);
            var conversationBox = Control<ComboBox>("ConversationBox");
            conversationBox.SelectedValue = 0L;
            Check(Control<ListBox>("MessageList").Items.Count == previousMessages && input.Text == "还需要检查更新入口。" &&
                  Control<Border>("QuotePanel").Visibility == Visibility.Collapsed,
                "switching back restores the old timeline and its own draft");
            conversationBox.SelectedValue = newConversation;
            Check(input.Text == "新对话草稿" && Control<Border>("QuotePanel").Visibility == Visibility.Visible,
                "returning to the new conversation restores its separate draft and conversation quote");
            conversationBox.SelectedValue = 0L;

            Layout(760, 540);
            Check(roomRail.Visibility == Visibility.Visible && memberRail.Visibility == Visibility.Collapsed
                  && messages.ActualWidth > 475 && messages.ActualHeight > 275,
                "at minimum width the room rail leaves usable conversation space");
            Preview("chat-compact.png", 760, 540);
            Click("MemberRailButton");
            Layout(760, 540);
            Check(roomRail.Visibility == Visibility.Collapsed && memberRail.Visibility == Visibility.Visible
                  && messages.ActualWidth > 450,
                "the compact layout swaps the room rail for members without narrowing the conversation twice");
            Click("AddAiButton");
            Layout(760, 540);
            Check(Control<Grid>("AgentPanel").Visibility == Visibility.Visible &&
                  !Control<Grid>("ChatContent").IsHitTestVisible &&
                  System.Windows.Input.KeyboardNavigation.GetTabNavigation(Control<Grid>("ChatContent")) ==
                      System.Windows.Input.KeyboardNavigationMode.None && Control<Button>("AgentJoinButton").ActualHeight > 22 &&
                  Control<Border>("AgentEditorCard").ActualHeight <= 490,
                "the Agent editor controls focus scope and keeps its save action visible on a small window");
            Preview("chat-agent-editor.png", 760, 540);
            Click("CancelAgentButton");
            Check(Control<Grid>("ChatContent").IsHitTestVisible && input.Text == "还需要检查更新入口。",
                "canceling the Agent editor returns to the same draft");
            Click("RoomRailButton");
            Click("NewRoomButton");
            Check(Control<Border>("NewRoomForm").Visibility == Visibility.Visible && !Control<Button>("CreateRoomButton").IsEnabled,
                "new-room form opens on demand and requires a name");
            Control<TextBox>("NewRoomBox").Text = "体验检查";
            Click("CreateRoomButton");
            Check(Control<Border>("NewRoomForm").Visibility == Visibility.Collapsed &&
                  Control<TextBlock>("RoomTitle").Text == "体验检查",
                "creating from the new-room form opens the room and closes the form");
        }
        finally { window.Close(); }
    }

    private static Task VerifyRoomInterruptionAsync() =>
        WithConnectionFixtureAsync("chat-interrupt", async (client, directory) =>
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var store = new LocalChatStore(Path.Combine(directory, "rooms"));
            using var room = store.Open("main");
            var agent = store.AddAgent(room.Id, "Codex", "codex");
            var prompt = store.Append(room.Id, "Tester", "@Codex 运行", [agent.Name], null);
            var reply = new CodexRoomConnector(client).ReplyAsync(room, agent, prompt, stop.Token);
            await WaitForConnectionFixtureAsync(() => File.Exists(Path.Combine(directory, "chat-turn.json")));
            stop.Cancel();
            try
            {
                await reply.WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException("The canceled turn posted a reply.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            using var parameters = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "chat-interrupt.json")));
            Check(parameters.RootElement.GetProperty("threadId").GetString() == "room-native-1" &&
                  parameters.RootElement.GetProperty("turnId").GetString() == "turn-1" &&
                  store.Read(room.Id, 0).Messages.Count == 1,
                "stopping before the Codex start response still interrupts the exact turn without posting a reply");
        });

    private static Task VerifyRoomInactivityTimeoutAsync() =>
        WithConnectionFixtureAsync("chat-progress", async (client, directory) =>
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var store = new LocalChatStore(Path.Combine(directory, "rooms"));
            using var room = store.Open("main");
            var agent = store.AddAgent(room.Id, "Codex", "codex");
            var prompt = store.Append(room.Id, "Tester", "@Codex", [agent.Name], null);
            var connector = new CodexRoomConnector(client, inactivityTimeout: TimeSpan.FromSeconds(2));
            var progress = new List<string>();
            await connector.ReplyAsync(room, agent, prompt, stop.Token, progress.Add);
            Check(store.Read(room.Id, 0).Messages.Last().Text == "房间内的实际回复" &&
                  progress.Count == 8 && progress.All(text => text == "working"),
                "matching turn progress keeps a reply alive beyond the idle timeout and unrelated progress is ignored");
        });

    private static void VerifySelectableMessageBody(GroupChatWindow window, ListBox messages)
    {
        var bubble = new ContentPresenter { Content = messages.Items[0], ContentTemplate = messages.ItemTemplate };
        bubble.Resources.MergedDictionaries.Add(window.Resources);
        bubble.Measure(new Size(540, 500));
        bubble.Arrange(new Rect(0, 0, 540, 500));

        static RichTextBox? FindBody(DependencyObject parent)
        {
            if (parent is RichTextBox box) return box;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (FindBody(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
            return null;
        }

        var body = FindBody(bubble) ?? throw new InvalidOperationException("The message template has no selectable body.");
        var copy = System.Windows.Input.ApplicationCommands.Copy;
        body.GetBindingExpression(MessageTextFormat.SourceProperty)?.UpdateTarget();
        Check(body.IsReadOnly && MessageTextFormat.GetSource(body) == ((GroupChatWindow.RoomRow)messages.Items[0]).Text,
            "the message template binds a read-only body");
        Check(body.ActualWidth < 160 && body.ActualWidth > 10, "a short message body sizes to its text");
        Check(!copy.CanExecute(null, body), "selection copy is disabled before selecting text");

        MessageTextFormat.SetSource(body, "**Before** https://example.test/a(a)). and http://[--\n\n```csharp\n    var x = 1;\n```\nAfter");
        var paragraph = (System.Windows.Documents.Paragraph)body.Document.Blocks.FirstBlock;
        var link = paragraph.Inlines.OfType<System.Windows.Documents.Hyperlink>().Single();
        var code = paragraph.Inlines.OfType<System.Windows.Documents.Run>().Single(run => run.Text == "    var x = 1;");
        body.Selection.Select(code.ContentStart, code.ContentEnd);
        Check(body.Selection.Text == "    var x = 1;" && copy.CanExecute(null, body),
            "selecting a code fragment preserves indentation and enables the Copy command");
        var displayed = new System.Windows.Documents.TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
        Check(link.NavigateUri.AbsoluteUri == "https://example.test/a(a)" &&
              link.TextDecorations.Count > 0 && link.FontWeight == FontWeights.SemiBold &&
              displayed.Replace("\r\n", "\n").Contains("http://[--\n\n    var x = 1;\nAfter"),
            "formatted message text preserves balanced URL punctuation and line breaks");
        Check(paragraph.Inlines.FirstInline is System.Windows.Documents.Bold && displayed.StartsWith("Before "),
            "bold markers render as emphasis while the selectable text stays clean");
        var darkLink = ((SolidColorBrush)link.Foreground).Color;
        var darkCode = ((SolidColorBrush)code.Background).Color;
        window.ApplyTheme(ThemeModes.Light);
        Check(((SolidColorBrush)link.Foreground).Color != darkLink && ((SolidColorBrush)code.Background).Color != darkCode &&
              body.Selection.Text == "    var x = 1;",
            "the same rich-text runs and selection update in place when the chat theme changes");

        static double Luminance(Color color)
        {
            static double Linear(byte channel)
            {
                var value = channel / 255d;
                return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        }

        static double Contrast(Color foreground, Color background)
        {
            var first = Luminance(foreground);
            var second = Luminance(background);
            return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
        }

        Color ThemeColor(string key) => ((SolidColorBrush)window.FindResource(key)).Color;
        bool ReadableSelection(string foreground, string background)
        {
            var overlay = ((SolidColorBrush)body.SelectionBrush).Color;
            Color Composite(Color baseColor)
            {
                byte Mix(byte from, byte to) => (byte)Math.Round(from + (to - from) * body.SelectionOpacity);
                return Color.FromRgb(Mix(baseColor.R, overlay.R), Mix(baseColor.G, overlay.G), Mix(baseColor.B, overlay.B));
            }
            var surface = ThemeColor(background);
            return Contrast(Composite(ThemeColor(foreground)), Composite(surface)) >= 4.5 &&
                   Contrast(Composite(surface), surface) >= 1.2;
        }

        foreach (var theme in new[] { ThemeModes.Light, ThemeModes.Dark })
        {
            window.ApplyTheme(theme);
            Check(Contrast(ThemeColor("ChatLink"), ThemeColor("PanelRaised")) >= 7 &&
                  Contrast(ThemeColor("ChatLink"), ThemeColor("ChatOutgoingSurface")) >= 7 &&
                  Contrast(ThemeColor("ChatLink"), ThemeColor("ChatMentionSurface")) >= 7 &&
                  ReadableSelection("Ink", "PanelRaised") &&
                  ReadableSelection("ChatCodeInk", "ChatCodeSurface") &&
                  ReadableSelection("ChatLink", "ChatOutgoingSurface") &&
                  ReadableSelection("ChatMention", "ChatMentionSurface"),
                $"the {theme} theme keeps foreground glyphs readable after the selection overlay is composited");

            // WPF paints the RichTextBox selection adorner over the already-rendered text.
            bubble.Measure(new Size(540, 180));
            bubble.Arrange(new Rect(0, 0, 540, 180));
            var first = code.ContentStart.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward);
            var last = code.ContentEnd.GetCharacterRect(System.Windows.Documents.LogicalDirection.Backward);
            var selected = body.TransformToAncestor(bubble).TransformBounds(Rect.Union(first, last));
            Check(selected.Width > 35 && selected.Height > 10, "the selected code range has visible glyph bounds");
            var messageBitmap = new RenderTargetBitmap(540, 180, 96, 96, PixelFormats.Pbgra32);
            messageBitmap.Render(bubble);
            var sample = new DrawingVisual();
            using (var drawing = sample.RenderOpen())
            {
                var bounds = new Rect(0, 0, 540, 180);
                drawing.DrawRectangle((Brush)window.FindResource("AppBackground"), null, bounds);
                drawing.DrawImage(messageBitmap, bounds);
                drawing.PushOpacity(body.SelectionOpacity);
                drawing.DrawRectangle(body.SelectionBrush, null, selected);
                drawing.Pop();
            }
            var bitmap = new RenderTargetBitmap(540, 180, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(sample);
            var scan = new Int32Rect((int)Math.Ceiling(selected.Left) + 2, (int)Math.Ceiling(selected.Top) + 2,
                (int)selected.Width - 5, (int)selected.Height - 5);
            var pixels = new byte[scan.Width * scan.Height * 4];
            bitmap.CopyPixels(scan, pixels, scan.Width * 4, 0);
            // The first character is an indented space, giving us a selection-background pixel.
            var center = (scan.Height / 2) * scan.Width * 4;
            var background = Color.FromRgb(pixels[center + 2], pixels[center + 1], pixels[center]);
            if (Environment.GetEnvironmentVariable("AIMASTER_CHAT_PREVIEW_DIR") is { Length: > 0 } output)
            {
                Directory.CreateDirectory(output);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(output, $"chat-selection-{theme}.png"));
                encoder.Save(file);
            }
            Check(Enumerable.Range(0, scan.Width * scan.Height).Any(index =>
            {
                var pixel = index * 4;
                return Contrast(Color.FromRgb(pixels[pixel + 2], pixels[pixel + 1], pixels[pixel]), background) >= 4.5;
            }), $"rendered {theme} selection keeps visible code glyphs");
        }
        MessageTextFormat.SetSource(body, "Next message");
        Check(body.Selection.IsEmpty, "rebinding a recycled message body clears its selection");

        var menu = body.ContextMenu;
        menu.Resources.MergedDictionaries.Add(window.Resources);
        menu.PlacementTarget = body;
        menu.ApplyTemplate();
        menu.Measure(new Size(220, 200));
        menu.Arrange(new Rect(0, 0, 220, menu.DesiredSize.Height));
        Check(VisualTreeHelper.GetChild(menu, 0) is Border &&
              menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "引用回复")).IsEnabled,
            "the message context menu has themed chrome and an enabled quote action");
        var quoteAction = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "引用回复"));
        quoteAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(((TextBlock)window.FindName("QuoteExcerpt")).Text == "hello @Tester",
            "quoting without a selection uses the whole original message");
        ((Button)window.FindName("RemoveQuoteButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(((Border)window.FindName("QuotePanel")).Visibility == Visibility.Collapsed,
            "canceling the quote removes it from the composer");

        MessageTextFormat.SetSource(body, "hello @Tester");
        var original = (System.Windows.Documents.Run)((System.Windows.Documents.Paragraph)body.Document.Blocks.FirstBlock).Inlines.FirstInline;
        body.Selection.Select(original.ContentStart.GetPositionAtOffset(1), body.Document.ContentEnd);
        quoteAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        if (Environment.GetEnvironmentVariable("AIMASTER_CHAT_PREVIEW_DIR") is { Length: > 0 } menuOutput)
        {
            Directory.CreateDirectory(menuOutput);
            foreach (var theme in new[] { ThemeModes.Light, ThemeModes.Dark })
            {
                window.ApplyTheme(theme);
                menu.UpdateLayout();
                var bitmap = new RenderTargetBitmap(220, (int)Math.Ceiling(menu.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(menu);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(menuOutput, $"chat-menu-{theme}.png"));
                encoder.Save(file);
            }
        }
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
            store.SetProjectDirectory(info.Id, directory);
            var related = Directory.CreateDirectory(Path.Combine(directory, "related-project")).FullName;
            store.AddProjectDirectories(info.Id, [related]);
            var destination = store.AddAgent(info.Id, "历史助手", "codex", sourceThreadId: sessions[0].Id,
                writeAccess: true, additionalProjects: [related]);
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
            Check(parameters.RootElement.GetProperty("cwd").GetString() == directory &&
                  parameters.RootElement.GetProperty("threadId").GetString() == "room-fork-1" &&
                  parameters.RootElement.GetProperty("input")[0].GetProperty("text").GetString()!.Contains("task.txt"),
                "the selected room attachment is passed to the Codex branch");
            Check(parameters.RootElement.GetProperty("sandboxPolicy").GetProperty("writableRoots")
                      .EnumerateArray().Select(root => root.GetString()).SequenceEqual([directory, related]) &&
                  parameters.RootElement.GetProperty("input")[0].GetProperty("text").GetString()!.Contains(related) &&
                  agent.AdditionalProjectDirectories!.SequenceEqual([related]),
                "Codex keeps one native conversation while receiving both selected project roots");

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

            var catalog = await connector.ListModelsAsync(CancellationToken.None);
            Check(catalog.Select(model => model.Id).SequenceEqual(["codex-a", "codex-b"]) &&
                  catalog[0].Label.Contains("Codex A"), "the Codex dropdown reads both pages and hides unavailable entries");

            var deepSeek = store.AddAgent(info.Id, "DeepSeek", "deepseek", model: DeepSeekRoomConnector.Model);
            var cloudPrompt = store.Append(info.Id, "Tester", "@DeepSeek 看附件", [deepSeek.Name], [attachment]);
            var cloud = new ChatDeepSeekFixture();
            using var http = new HttpClient(cloud);
            var deepSeekConnector = new DeepSeekRoomConnector(http);
            var cloudCatalog = await deepSeekConnector.ListModelsAsync("fixture-key", CancellationToken.None);
            Check(cloudCatalog.Single() is { Id: "cloud-model", Label: "Cloud Model · cloud-model" },
                "the DeepSeek dropdown reads the authenticated API catalog");
            await deepSeekConnector.ReplyAsync(room, deepSeek, cloudPrompt, "fixture-key", CancellationToken.None);
            Check(store.Read(info.Id, 0).Messages.Last() is { From: "DeepSeek", Text: "DeepSeek 房间回复" },
                "DeepSeek posts its API response to the same local room");

            var boundary = store.StartConversation(info.Id);
            var reset = store.Agents(info.Id).Single(member => member.MemberId == destination.MemberId);
            var reloaded = new LocalChatStore(Path.Combine(directory, "rooms"));
            Check(boundary.StartsConversation && reloaded.Read(info.Id, 0).Messages.Any(message => message.Id == prompt.Id) &&
                  reloaded.ReadConversation(info.Id, boundary.Id).Count == 0 &&
                  reset is { SourceThreadId: null, ThreadId: null, LastMessageId: 0, WriteAccess: true } &&
                  reset.AdditionalProjectDirectories!.SequenceEqual([related]),
                "the conversation boundary persists alongside old messages and clears sessions while preserving project permissions");
            store.Append(info.Id, "Tester", "只属于新对话的背景", [], null);
            var nextPrompt = store.Append(info.Id, "Tester", "@历史助手 看新任务", [destination.Name], []);
            await connector.ReplyAsync(room, destination, nextPrompt, CancellationToken.None);
            calls = Directory.GetFiles(directory, "*.requests").SelectMany(File.ReadAllLines).ToList();
            using var nextParameters = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "chat-turn.json")));
            var nextText = nextParameters.RootElement.GetProperty("input")[0].GetProperty("text").GetString()!;
            Check(calls.TakeLast(2).SequenceEqual(["thread/start", "turn/start"]) &&
                  nextText.Contains("只属于新对话的背景") && !nextText.Contains("看附件") && !nextText.Contains("新对话\n"),
                "Codex starts a fresh native thread and receives only messages inside the new conversation");
            var nextCloudPrompt = store.Append(info.Id, "Tester", "@DeepSeek 新讨论", [deepSeek.Name], [attachment]);
            await deepSeekConnector.ReplyAsync(room, deepSeek, nextCloudPrompt, "fixture-key", CancellationToken.None);
            Check(cloud.LastContext.Contains("只属于新对话的背景") && !cloud.LastContext.Contains("看附件"),
                "DeepSeek API also excludes all messages before the conversation boundary");
            store.SelectConversation(info.Id, 0);
            var resumed = store.Agents(info.Id).Single(member => member.MemberId == destination.MemberId);
            var resumePrompt = store.Append(info.Id, "Tester", "@历史助手 继续原来的任务", [destination.Name], []);
            await connector.ReplyAsync(room, destination, resumePrompt, CancellationToken.None);
            calls = Directory.GetFiles(directory, "*.requests").SelectMany(File.ReadAllLines).ToList();
            using var resumeParameters = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "chat-turn.json")));
            var resumeText = resumeParameters.RootElement.GetProperty("input")[0].GetProperty("text").GetString()!;
            Check(resumed.ThreadId == "room-fork-1" && calls.TakeLast(2).SequenceEqual(["thread/resume", "turn/start"]) &&
                  resumeText.Contains("看附件") && !resumeText.Contains("只属于新对话的背景"),
                "returning to the original conversation resumes the original Codex thread and context");
            var reopened = new LocalChatStore(Path.Combine(directory, "rooms"));
            Check(reopened.ActiveConversation(info.Id) == 0 && reopened.Conversations(info.Id).Count == 2,
                "the selected conversation and other conversation survive reopening the room");
            reopened.SelectConversation(info.Id, boundary.Id);
            Check(reopened.Agents(info.Id).Single(member => member.MemberId == destination.MemberId).ThreadId == "room-native-1" &&
                  reopened.ReadConversation(info.Id, long.MaxValue).All(message => message.ConversationId == boundary.Id),
                "a restarted room can switch back to the new conversation and restore its separate native session");
            reopened.RemoveAgent(info.Id, deepSeek.Name);
            Check(reopened.Agents(info.Id).Count == 2 && reopened.State(info.Id).Members.Count == 2,
                "removing an AI updates both persisted membership and dispatch configuration");
        });
    }

    private sealed class ChatDeepSeekFixture : HttpMessageHandler
    {
        internal string LastContext { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/models")
            {
                Check(request.Headers.Authorization?.Parameter == "fixture-key", "DeepSeek model discovery uses the configured key");
                return new HttpResponseMessage
                {
                    Content = new StringContent("""{"data":[{"id":"cloud-model","name":"Cloud Model"}]}""",
                        Encoding.UTF8, "application/json")
                };
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var parts = body.RootElement.GetProperty("messages")[1].GetProperty("content");
            LastContext = parts[0].GetProperty("text").GetString() ?? string.Empty;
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
                data: {"method":"room/backlog","params":{"messages":[{"id":1,"from":"Agent Smith","text":"hello @Tester","mentions":[],"at":1760000000000,"model":"fixture-model"},{"id":2,"from":"Tester","text":"world","mentions":[],"at":1760000001000}]}}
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
