using System.Windows;
using System.Windows.Controls;
using AIMaster.Services;

namespace AIMaster;

public partial class GroupChatWindow
{
    private readonly Dictionary<string, int> _agentActivity = new(StringComparer.Ordinal);
    private CancellationTokenSource? _agentDiscovery;
    private CodexRoomConnector? _codexConnector;
    private string? _agentWorkingDirectory;
    private CodexRoomConnector CodexConnector => _codexConnector ??= CodexRoomConnector.Shared;
    private string AgentProvider => (AgentProviderBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "codex";

    private void AddAi_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom)
        {
            ShowNotice("共享房间中的 Agent 由运行它的客户端或插件加入。本机房间可直接添加 Codex 或 DeepSeek。");
            return;
        }

        if (AgentPanel.Visibility == Visibility.Visible)
        {
            AgentPanel.Visibility = Visibility.Collapsed;
            _agentDiscovery?.Cancel();
            return;
        }
        AgentProviderBox.SelectedIndex = 0;
        AgentNameBox.Clear();
        AgentAdvancedPanel.IsExpanded = false;
        _agentWorkingDirectory = null;
        AgentDirectoryText.Text = "使用房间默认目录";
        AgentDirectoryText.ToolTip = null;
        AgentSessionBox.ItemsSource = null;
        AgentSessionBox.Visibility = Visibility.Collapsed;
        AgentDetails.Text = string.Empty;
        AgentDetails.ToolTip = null;
        AgentPanel.Visibility = Visibility.Visible;
        UpdateAgentActions();
    }

    private void ChooseAgentDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择 Codex Agent 工作目录" };
        if (dialog.ShowDialog(this) != true) return;
        _agentWorkingDirectory = dialog.FolderName;
        AgentDirectoryText.Text = _agentWorkingDirectory;
        AgentDirectoryText.ToolTip = _agentWorkingDirectory;
    }

    private void AgentProvider_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (AgentAdvancedPanel is null) return;
        AgentAdvancedPanel.Visibility = AgentProvider == "codex" ? Visibility.Visible : Visibility.Collapsed;
        UpdateAgentActions();
    }

    private void AgentRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadAgentHistoryAsync();

    private async Task LoadAgentHistoryAsync()
    {
        if (_client is not LocalChatRoom || _connection is not { } connection) return;
        _agentDiscovery?.Cancel();
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
        _agentDiscovery = lookup;
        AgentSessionBox.ItemsSource = null;
        AgentDetails.Text = "正在读取近期历史…";
        UpdateAgentActions();
        try
        {
            var sessions = await CodexConnector.DiscoverAsync(lookup.Token);
            if (lookup.IsCancellationRequested) return;
            var roomBranches = _localRooms.GetCodexBranchIds();
            sessions.RemoveAll(session => roomBranches.Contains(session.Id));
            AgentSessionBox.ItemsSource = sessions.Prepend(new CodexRoomSession(string.Empty, "从空白开始", string.Empty)).ToList();
            AgentSessionBox.Visibility = sessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            AgentSessionBox.SelectedIndex = 0;
            AgentDetails.Text = sessions.Count > 0
                ? "可选一份历史作为起点。"
                : "没有可导入的历史，可以直接添加 Agent。";
        }
        catch (Exception ex) when (CodexRoomConnector.IsConnectorError(ex))
        {
            if (lookup.IsCancellationRequested) return;
            AgentDetails.Text = ex is FileNotFoundException ? "未找到 Codex CLI。"
                : $"无法读取 Codex 会话：{ex.Message}";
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
        if (provider == "deepseek" && string.IsNullOrWhiteSpace(GetDeepSeekKey()))
        {
            ShowNotice("请先在 AIMaster 的「设置 → DeepSeek 接入」中保存 API Key。");
            return;
        }
        var name = AgentNameBox.Text.Trim();
        if (name.Length == 0) name = provider == "codex" ? "Codex" : "DeepSeek";
        var history = provider == "codex" && AgentSessionBox.SelectedItem is CodexRoomSession { Id.Length: > 0 } session
            ? session.Id : null;
        try
        {
            var agent = room.Store.AddAgent(room.Id, name, provider, sourceThreadId: history,
                workingDirectory: provider == "codex" ? _agentWorkingDirectory : null,
                model: provider == "deepseek" ? DeepSeekRoomConnector.Model : null);
            ApplyMembers(room.Store.State(room.Id));
            AgentPanel.Visibility = Visibility.Collapsed;
            _agentDiscovery?.Cancel();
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
        if (_client is not LocalChatRoom room || _agentActivity.GetValueOrDefault(room.Id) != 0
            || MemberList.SelectedItem is not MemberRow { IsAi: true } member) return;
        try
        {
            room.Store.RemoveAgent(room.Id, member.Name);
            ApplyMembers(room.Store.State(room.Id));
            ShowNotice($"已移除 {member.Name}。");
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            ShowNotice($"移除失败：{ex.Message}");
        }
    }

    private void UpdateAgentActions()
    {
        if (AgentJoinButton is null || AgentActivity is null || RemoveAgentButton is null) return;
        var available = _joined && _client is LocalChatRoom;
        AgentRefreshButton.IsEnabled = available && AgentProvider == "codex" && _agentDiscovery is null;
        AgentJoinButton.IsEnabled = available;
        var count = available ? _agentActivity.GetValueOrDefault(_roomId) : 0;
        RemoveAgentButton.Visibility = available && MemberList.SelectedItem is MemberRow { IsAi: true }
            ? Visibility.Visible : Visibility.Collapsed;
        RemoveAgentButton.IsEnabled = count == 0;
        AgentActivity.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AgentActivity.Text = count > 0 ? $"AI 正在处理 {count} 条消息…" : string.Empty;
    }

    private void DispatchAgentReplies(LocalChatRoom room, RoomMessage prompt)
    {
        if (prompt.Mentions.Count == 0) return;
        var agents = room.Store.Agents(room.Id)
            .Where(agent => prompt.Mentions.Contains(agent.Name, StringComparer.OrdinalIgnoreCase));
        foreach (var agent in agents) _ = ReplyFromAgentAsync(room, agent, prompt, _windowLifetime.Token);
    }

    private async Task ReplyFromAgentAsync(LocalChatRoom room, RoomAgent agent, RoomMessage prompt, CancellationToken ct)
    {
        _agentActivity[room.Id] = _agentActivity.GetValueOrDefault(room.Id) + 1;
        UpdateAgentActions();
        try
        {
            if (agent.Provider == "deepseek")
            {
                var key = GetDeepSeekKey();
                if (string.IsNullOrWhiteSpace(key)) throw new IOException("请先配置 DeepSeek API Key。");
                await DeepSeekRoomConnector.Shared.ReplyAsync(room, agent, prompt, key, ct);
            }
            else await CodexConnector.ReplyAsync(room, agent, prompt, ct);
        }
        catch (Exception ex) when (IsRequestError(ex) || CodexRoomConnector.IsConnectorError(ex))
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
            if (_agentActivity[room.Id] == 1) _agentActivity.Remove(room.Id);
            else _agentActivity[room.Id]--;
            if (!_closed) UpdateAgentActions();
        }
    }
}
