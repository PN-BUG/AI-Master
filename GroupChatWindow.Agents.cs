using System.Windows;
using System.Windows.Controls;
using AIMaster.Services;

namespace AIMaster;

public partial class GroupChatWindow
{
    private readonly List<AgentReplyRun> _agentReplyRuns = [];
    private CancellationTokenSource? _agentDiscovery;
    private CancellationTokenSource? _agentModelLookup;
    private CodexRoomConnector? _codexConnector;
    private RoomAgent? _editingAgent;
    private CodexRoomConnector CodexConnector => _codexConnector ??= CodexRoomConnector.Shared;
    private string AgentProvider => (AgentProviderBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "codex";

    private void AddAi_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom)
        {
            if (_sharedTeamSettings && TeamSettingsPanel.Visibility != Visibility.Visible)
                TeamSettings_Click(sender, e);
            ShowNotice(_sharedTeamSettings ? "在「我的团队」生成接入码，交给运行 AI 的客户端。"
                : "共享房间中的 Agent 由运行它的客户端或插件加入。");
            return;
        }

        if (AgentPanel.Visibility == Visibility.Visible)
        {
            CloseAgentEditor_Click(sender, e);
            return;
        }
        OpenAgentEditor();
    }

    private void EditAgent_Click(object sender, RoutedEventArgs e)
    {
        if (_client is LocalChatRoom room && SelectedEditableAgent() is { } agent && !RoomProjectIsBusy(room))
            OpenAgentEditor(agent);
    }

    private RoomAgent? SelectedEditableAgent()
    {
        if (_client is not LocalChatRoom room || MemberList.SelectedItem is not MemberRow { IsAi: true } row)
            return null;
        return room.Store.Agents(room.Id).FirstOrDefault(agent => agent.Name == row.Name &&
            (agent.Owner is null || string.Equals(agent.Owner, _me, StringComparison.OrdinalIgnoreCase)));
    }

    private void OpenAgentEditor(RoomAgent? agent = null)
    {
        _agentDiscovery?.Cancel();
        _editingAgent = agent;
        AgentProviderBox.IsEnabled = agent is null;
        AgentProviderBox.SelectedItem = AgentProviderBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, agent?.Provider ?? "codex"));
        ResetAgentConnection(agent);
        AgentNameBox.Text = agent?.Name ?? string.Empty;
        LoadAgentProjects(agent);
        AgentReplyEnabled.IsChecked = agent?.Enabled ?? true;
        AgentTeamCheck.IsChecked = agent?.Detached != true;
        AgentWriteAccess.IsChecked = agent?.WriteAccess == true;
        UpdateAgentWriteAccess();
        ResetAgentModelChoices(agent?.RequestedModel);
        AgentJoinButton.Content = agent is null ? "加入房间" : "保存 AI 设置";
        AgentAdvancedPanel.IsExpanded = false;
        AgentSessionBox.ItemsSource = null;
        AgentSessionBox.Visibility = Visibility.Collapsed;
        AgentDetails.Text = string.Empty;
        AgentDetails.ToolTip = null;
        AgentEditorTitle.Text = agent is null ? "添加 Agent" : $"编辑 {agent.Name}";
        SetAgentEditorOpen(true);
        UpdateHarnessSessionDetails(agent);
        UpdateAgentActions();
    }

    private void CloseAgentEditor_Click(object sender, RoutedEventArgs e)
    {
        _agentDiscovery?.Cancel();
        _agentModelLookup?.Cancel();
        SetAgentEditorOpen(false);
        if (_editingAgent is not null && EditAgentButton.IsVisible) EditAgentButton.Focus();
        else if (AddAiButton.IsVisible) AddAiButton.Focus();
        _editingAgent = null;
    }

    private void AgentProvider_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (AgentAdvancedPanel is null) return;
        AgentAdvancedPanel.Visibility = AgentProvider is "codex" or DeepSeekHarnessRoomConnector.Provider
            ? Visibility.Visible : Visibility.Collapsed;
        _agentDiscovery?.Cancel();
        if (AgentSessionBox is not null) AgentSessionBox.ItemsSource = null;
        if (AgentRuntimeModel is not null && AgentModelStatus is not null)
            ResetAgentModelChoices(_editingAgent?.RequestedModel);
        if (AgentEndpointBox is not null && AgentCredentialBox is not null && AgentClearCredential is not null)
            ResetAgentConnection(_editingAgent);
        UpdateAgentWriteAccess();
        UpdateHarnessSessionDetails(_editingAgent);
        UpdateAgentActions();
    }

    private void AgentRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadAgentHistoryAsync();

    private async Task LoadAgentHistoryAsync()
    {
        if (_client is not LocalChatRoom room || _connection is not { } connection) return;
        _agentDiscovery?.Cancel();
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
        _agentDiscovery = lookup;
        AgentSessionBox.ItemsSource = null;
        AgentDetails.Text = "正在读取所选项目的对话…";
        UpdateAgentActions();
        try
        {
            var directory = room.Store.GetExecutionDirectory(room.Id, SelectedAgentProject(room));
            List<CodexRoomSession> sessions;
            if (AgentProvider == "codex") sessions = await CodexConnector.DiscoverAsync(lookup.Token);
            else
            {
                var config = ReadAgentConnection();
                using var harness = config is { Endpoint: not null }
                    ? new DeepSeekHarnessWebRoomConnector(config) : DeepSeekHarnessWebRoomConnector.TryOpenDesktop();
                if (harness is null) throw new IOException("请连接 Harness 桌面或填写 Web 启动链接。");
                sessions = await harness.DiscoverAsync(lookup.Token);
            }
            if (lookup.IsCancellationRequested) return;
            sessions.RemoveAll(session => !LocalChatStore.SameProject(
                Path.IsPathFullyQualified(session.WorkingDirectory) ? Path.GetFullPath(session.WorkingDirectory) : null, directory));
            var options = sessions.Prepend(new CodexRoomSession(string.Empty, "使用聊天室对话", directory)).ToList();
            if (_editingAgent?.ThreadId is { } current && options.All(session => session.Id != current))
                options.Insert(1, new CodexRoomSession(current, _editingAgent.NativeSessionTitle ?? "保留当前对话", directory));
            AgentSessionBox.ItemsSource = options;
            AgentSessionBox.Visibility = Visibility.Visible;
            AgentSessionBox.SelectedItem = options.FirstOrDefault(session => session.Id == _editingAgent?.ThreadId) ?? options[0];
            AgentDetails.Text = sessions.Count > 0
                ? "选中的原客户端对话会直接接收该 Agent 的消息。"
                : "此项目暂无可选对话，可使用聊天室对话。";
        }
        catch (Exception ex) when (CodexRoomConnector.IsConnectorError(ex) || IsRequestError(ex) || ex is ArgumentException)
        {
            if (lookup.IsCancellationRequested) return;
            AgentDetails.Text = ex is FileNotFoundException ? "未找到 Codex CLI。"
                : $"无法读取原客户端对话：{ex.Message}";
            AgentDetails.ToolTip = AgentDetails.Text;
        }
        finally
        {
            if (ReferenceEquals(_agentDiscovery, lookup)) _agentDiscovery = null;
            if (!_closed) UpdateAgentActions();
        }
    }

    private void AgentSession_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (AgentDetails is null) return;
        if (AgentSessionBox.SelectedItem is CodexRoomSession { Id.Length: > 0 } session)
        {
            AgentDetails.Text = string.IsNullOrEmpty(session.WorkingDirectory) ? session.Id : session.WorkingDirectory;
            AgentDetails.ToolTip = $"{session.Title}\n{session.WorkingDirectory}\n{session.Id}";
        }
        else
        {
            AgentDetails.Text = string.Empty;
            AgentDetails.ToolTip = null;
        }
        UpdateAgentActions();
    }

    private void AgentJoin_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom room) return;
        var provider = AgentProvider;
        var requestedModel = provider is "codex" or "deepseek" or CompatibleRoomConnector.Provider
            ? AgentRuntimeModel.Text.Trim() : null;
        if (requestedModel?.Length > 80) { ShowNotice("模型 ID 不能超过 80 个字符。"); return; }
        if (requestedModel?.Length == 0) requestedModel = null;
        var name = AgentNameBox.Text.Trim();
        RoomAgentConnection? connection;
        try { connection = ReadAgentConnection(); }
        catch (Exception ex) when (IsRequestError(ex) || ex is System.Security.Cryptography.CryptographicException)
        {
            ShowNotice(ex is System.Security.Cryptography.CryptographicException ? "无法在本机加密凭证。" : ex.Message);
            return;
        }
        if (provider == CompatibleRoomConnector.Provider && requestedModel is null)
        {
            ShowNotice("请从下拉框选择模型，或输入服务提供的模型 ID。");
            return;
        }
        var writeAccess = provider is "codex" or DeepSeekHarnessRoomConnector.Provider &&
            AgentWriteAccess.IsChecked == true && Directory.Exists(SelectedAgentProject(room));
        var projectDirectory = provider is "codex" or DeepSeekHarnessRoomConnector.Provider
            ? (AgentProjectBox.SelectedItem as ProjectOption)?.Directory : null;
        var additionalProjects = provider is "codex" or DeepSeekHarnessRoomConnector.Provider
            ? AgentAdditionalProjects.SelectedItems.OfType<ProjectOption>().Select(option => option.Directory).OfType<string>().ToArray()
            : [];
        var nativeConversation = AgentSessionBox.SelectedItem as CodexRoomSession;
        if (_editingAgent is { } existing)
        {
            if (RoomProjectIsBusy(room)) return;
            try
            {
                room.Store.ConfigureAgent(room.Id, existing, _me, name, AgentTeamCheck.IsChecked == true,
                    AgentReplyEnabled.IsChecked == true, requestedModel, connection, writeAccess, projectDirectory,
                    additionalProjects, nativeConversation);
                ApplyMembers(room.Store.State(room.Id));
                CloseAgentEditor_Click(sender, e);
                ShowNotice($"已保存 {name} 的设置。");
            }
            catch (Exception ex) when (IsRequestError(ex)) { ShowNotice(ex.Message); }
            return;
        }

        if (provider == "deepseek" && string.IsNullOrWhiteSpace(GetDeepSeekKey()))
        {
            ShowNotice("请先在 AIMaster 的「设置 → DeepSeek 接入」中保存 API Key。");
            return;
        }
        if (provider == DeepSeekHarnessRoomConnector.Provider && connection?.Endpoint is null &&
            !DeepSeekHarnessWebRoomConnector.HasDesktopDescriptor &&
            DeepSeekHarnessRoomConnector.FindLauncher(connection?.LauncherPath) is null)
        {
            ShowNotice("未找到 dsh。请启用 DeepSeek Harness 的命令行入口，或启动桌面版后重试。");
            UpdateAgentActions();
            return;
        }
        if (name.Length == 0)
            name = provider switch
            {
                "codex" => "Codex",
                DeepSeekHarnessRoomConnector.Provider => DeepSeekHarnessRoomConnector.DisplayName,
                CompatibleRoomConnector.Provider => "兼容 API",
                WorkBuddyRoomConnector.Provider => "WorkBuddy",
                _ => "DeepSeek",
            };
        try
        {
            var agent = room.Store.AddAgent(room.Id, name, provider,
                model: provider switch
                {
                    "deepseek" => DeepSeekRoomConnector.Model,
                    DeepSeekHarnessRoomConnector.Provider => DeepSeekHarnessRoomConnector.DisplayName,
                    WorkBuddyRoomConnector.Provider => "WorkBuddy",
                    _ => null,
                }, owner: _me, inTeam: AgentTeamCheck.IsChecked == true,
                enabled: AgentReplyEnabled.IsChecked == true, requestedModel: requestedModel, connection: connection,
                writeAccess: writeAccess, projectDirectory: projectDirectory, additionalProjects: additionalProjects,
                nativeConversation: nativeConversation is { Id.Length: > 0 } ? nativeConversation : null);
            ApplyMembers(room.Store.State(room.Id));
            CloseAgentEditor_Click(sender, e);
            ShowNotice($"已添加 {agent.Name}。双击成员名或输入 @ 来呼叫。");
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            ShowNotice($"接入失败：{ex.Message}");
        }
    }

    private static string? GetDeepSeekKey() => (WpfApplication.Current as App)?.ReadChatDeepSeekKey();

    private void RemoveAgent_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom room || RoomProjectIsBusy(room)
            || SelectedEditableAgent() is not { } member) return;
        try
        {
            room.Store.RemoveAgent(room.Id, member.Name, _me);
            ApplyMembers(room.Store.State(room.Id));
            ShowNotice($"已移除 {member.Name}。");
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            ShowNotice($"移除失败：{ex.Message}");
        }
    }

    private void LoadAgentProjects(RoomAgent? agent)
    {
        if (_client is not LocalChatRoom room) return;
        var project = room.Store.GetProjectDirectory(room.Id);
        var projects = room.Store.GetProjectDirectories(room.Id);
        var options = projects.Select(directory => new ProjectOption(directory, ProjectLabel(directory, projects)))
            .Prepend(new ProjectOption(null, project is null ? "房间默认 · 独立目录" : $"房间默认 · {ProjectLabel(project, projects)}")).ToList();
        AgentProjectBox.ItemsSource = options;
        AgentProjectBox.SelectedItem = options.FirstOrDefault(option =>
            LocalChatStore.SameProject(option.Directory, agent?.ProjectDirectory)) ?? options[0];
        AgentAdditionalProjects.ItemsSource = options.Skip(1).ToArray();
        foreach (var option in AgentAdditionalProjects.Items.OfType<ProjectOption>())
            if (agent?.AdditionalProjectDirectories?.Any(path => LocalChatStore.SameProject(option.Directory, path)) == true)
                AgentAdditionalProjects.SelectedItems.Add(option);
    }

    private void AgentAdditionalProjects_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (AgentWriteAccess is null) return;
        AgentWriteAccess.IsChecked = false;
        UpdateAgentWriteAccess();
    }

    private string? SelectedAgentProject(LocalChatRoom room) =>
        (AgentProjectBox?.SelectedItem as ProjectOption)?.Directory ?? room.Store.GetProjectDirectory(room.Id);

    private void AgentProject_Changed(object sender, SelectionChangedEventArgs e)
    {
        _agentDiscovery?.Cancel();
        if (AgentSessionBox is not null)
        {
            AgentSessionBox.ItemsSource = null;
            AgentSessionBox.Visibility = Visibility.Collapsed;
        }
        if (_client is LocalChatRoom room && AgentWriteAccess is not null &&
            !LocalChatStore.SameProject(_editingAgent?.ProjectDirectory ?? room.Store.GetProjectDirectory(room.Id),
                SelectedAgentProject(room)))
            AgentWriteAccess.IsChecked = false;
        if (AgentProjectBox is not null && _client is LocalChatRoom local)
            AgentProjectBox.ToolTip = SelectedAgentProject(local);
        UpdateAgentWriteAccess();
    }

    private void UpdateAgentWriteAccess()
    {
        if (AgentWriteAccess is null) return;
        var supported = AgentProvider is "codex" or DeepSeekHarnessRoomConnector.Provider;
        AgentProjectPanel.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        var project = _client is LocalChatRoom room ? SelectedAgentProject(room) : null;
        var hasProject = Directory.Exists(project);
        AgentWriteAccess.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        AgentWriteAccess.IsEnabled = supported && hasProject;
        AgentWriteAccess.ToolTip = hasProject
            ? AgentProvider == "codex" ? $"允许修改主项目和所选附加项目。主项目：{project}"
                : DeepSeekHarnessWebRoomConnector.HasDesktopDescriptor && _editingAgent?.Connection?.Endpoint is null
                    ? $"允许用 Harness 文件工具修改附加项目。终端写入仅限主项目：{project}"
                : $"允许修改主项目。附加项目用于读取和比较。主项目：{project}"
            : "请为这个 Agent 选择可用的项目目录，才能授予修改权限。";
        if (!supported || !hasProject) AgentWriteAccess.IsChecked = false;
    }

    private void UpdateHarnessSessionDetails(RoomAgent? agent)
    {
        if (HarnessSessionDetails is null) return;
        var show = AgentPanel.Visibility == Visibility.Visible &&
            agent is { Provider: DeepSeekHarnessRoomConnector.Provider, ThreadId.Length: > 0 };
        HarnessSessionDetails.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            HarnessSessionDetails.Text = string.Empty;
            HarnessSessionDetails.ToolTip = null;
            return;
        }

        string? directory = null;
        try { directory = (_client as LocalChatRoom)?.Store.GetAgentDirectory(_roomId, agent); }
        catch (IOException) { }
        HarnessSessionDetails.Text = agent?.Connection?.Endpoint is not null
            ? $"Harness Web 会话：{agent.NativeSessionTitle ?? agent.ThreadId}"
            : directory is null
            ? $"原客户端会话：{agent!.ThreadId}\n在原客户端打开本房间的工作区即可继续这段对话。"
            : $"原客户端会话：{agent!.ThreadId}\n在 DeepSeek Harness 中打开工作区 {directory} 即可继续这段对话。";
        HarnessSessionDetails.ToolTip = HarnessSessionDetails.Text;
    }

    private void UpdateAgentActions()
    {
        if (AgentJoinButton is null || AgentActivity is null || RemoveAgentButton is null || HarnessAvailability is null) return;
        var available = _joined && _client is LocalChatRoom;
        AgentRefreshButton.IsEnabled = available && _agentDiscovery is null &&
            AgentProvider is "codex" or DeepSeekHarnessRoomConnector.Provider;
        AgentRuntimeModelPanel.Visibility = AgentProvider is "codex" or "deepseek" or CompatibleRoomConnector.Provider
            ? Visibility.Visible : Visibility.Collapsed;
        var showHarnessStatus = AgentPanel.Visibility == Visibility.Visible
            && AgentProvider == DeepSeekHarnessRoomConnector.Provider;
        UpdateHarnessAvailability(showHarnessStatus);
        UpdateAgentConnectionActions(showHarnessStatus);
        var count = available ? AgentReplyCount(_roomId) : 0;
        AgentJoinButton.IsEnabled = available && (_editingAgent is null || count == 0);
        var canEdit = available && SelectedEditableAgent() is not null;
        EditAgentButton.Visibility = RemoveAgentButton.Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed;
        var canChange = _client is LocalChatRoom room && !RoomProjectIsBusy(room);
        EditAgentButton.IsEnabled = RemoveAgentButton.IsEnabled = canChange;
        if (_editingAgent is not null) AgentJoinButton.IsEnabled = available && canChange;
        AgentActivity.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AgentActivity.Text = count > 0 ? $"AI 正在处理 {count} 条消息…" : string.Empty;
        UpdateAgentWriteAccess();
        UpdateHarnessSessionDetails(_editingAgent);
        UpdateNativeAgentActions(SelectedEditableAgent());
        UpdateRoomProjectActions();
        UpdateInterruptAiAction();
    }

    private void UpdateHarnessAvailability(bool visible)
    {
        HarnessAvailability.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        if (DeepSeekHarnessWebRoomConnector.HasDesktopDescriptor && _editingAgent?.Connection?.Endpoint is null)
        {
            HarnessAvailability.Text = "已检测到 Harness 桌面连接，可在原客户端查看对话。";
            HarnessAvailability.ToolTip = null;
            return;
        }
        if (_editingAgent?.Connection?.Endpoint is not null)
        {
            HarnessAvailability.Text = "此 Agent 使用 Harness Web 中配置的模型与凭证。";
            HarnessAvailability.ToolTip = null;
            return;
        }
        var launcher = DeepSeekHarnessRoomConnector.FindLauncher(_harnessLauncherPath);
        HarnessAvailability.Text = launcher is null ? "未找到 dsh。启用命令行入口或打开桌面版后再加入。"
            : "已检测到 dsh。已配置 OpenCode Go 时使用 Go，否则使用 headless 的 DeepSeek 凭据。";
        HarnessAvailability.ToolTip = launcher;
    }

    private void DispatchAgentReplies(LocalChatRoom room, RoomMessage prompt)
    {
        if (prompt.Mentions.Count == 0) return;
        var agents = room.Store.Agents(room.Id)
            .Where(agent => agent.Enabled && prompt.Mentions.Contains(agent.Name, StringComparer.OrdinalIgnoreCase));
        foreach (var agent in agents) _ = ReplyFromAgentAsync(room, agent, prompt);
    }

    private int AgentReplyCount(string roomId) => _agentReplyRuns.Count(run => run.RoomId == roomId);

    private async Task ReplyFromAgentAsync(LocalChatRoom room, RoomAgent agent, RoomMessage prompt)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        var ct = cancellation.Token;
        var run = new AgentReplyRun(room.Id, agent, cancellation);
        _agentReplyRuns.Add(run);
        UpdateAgentActions();
        void Progress(string text)
        {
            if (!ct.IsCancellationRequested) ReportAgentProgress(room.Id, agent.Name, text);
        }
        void SessionReady()
        {
            if (!_closed && _roomId == room.Id) UpdateAgentActions();
        }
        Progress($"\n▸ 正在连接 {agent.Name}…");
        try
        {
            if (agent.Provider == "deepseek")
            {
                var key = GetDeepSeekKey();
                if (string.IsNullOrWhiteSpace(key)) throw new IOException("请先配置 DeepSeek API Key。");
                ReportAgentProgress(room.Id, agent.Name, "\n▸ 正在生成回复…");
                await DeepSeekRoomConnector.Shared.ReplyAsync(room, agent, prompt, key, ct);
            }
            else if (agent.Provider == DeepSeekHarnessRoomConnector.Provider)
                await DeepSeekHarnessRoomConnector.ReplyAsync(room, agent, prompt, GetDeepSeekKey(),
                    (WpfApplication.Current as App)?.ReadChatOpenCodeGoKey(), ct,
                    Progress, SessionReady);
            else if (agent.Provider is CompatibleRoomConnector.Provider or WorkBuddyRoomConnector.Provider)
            {
                ReportAgentProgress(room.Id, agent.Name, "\n▸ 正在生成回复…");
                var reply = await GenerateExternalAgentReplyAsync(agent, BuildExternalAgentPrompt(room, prompt), ct);
                ct.ThrowIfCancellationRequested();
                room.Store.Append(room.Id, agent.Name, reply, [], null, agent.RequestedModel ?? agent.Model);
            }
            else
                await CodexConnector.ReplyAsync(room, agent, prompt, ct, Progress, SessionReady);
        }
        catch (RoomAgentInterruptException ex)
        {
            if (!_closed && _client is LocalChatRoom current && current.Id == room.Id) ShowNotice(ex.Message);
        }
        catch (Exception ex) when (IsRequestError(ex) || CodexRoomConnector.IsConnectorError(ex)
                                   || ex is System.ComponentModel.Win32Exception)
        {
            if (ct.IsCancellationRequested) return;
            var text = $"调用 {agent.Name} 失败：{ex.Message}";
            try { room.Store.Append(room.Id, "AI聊天室", text, [], null); }
            catch (Exception persistError) when (IsRequestError(persistError))
            {
                if (!_closed && _roomId == room.Id) ShowNotice(text);
            }
        }
        finally
        {
            _agentReplyRuns.Remove(run);
            if (!_agentReplyRuns.Any(active => active.RoomId == room.Id && active.Agent.Name == agent.Name))
                CompleteAgentProgress(room.Id, agent.Name);
            if (!_closed) UpdateAgentActions();
        }
    }

    private sealed record AgentReplyRun(string RoomId, RoomAgent Agent, CancellationTokenSource Cancellation);
}
