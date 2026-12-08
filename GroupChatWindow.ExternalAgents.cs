using System.Windows;
using AIMaster.Services;

namespace AIMaster;

public partial class GroupChatWindow
{
    private string? _harnessLauncherPath;

    private void ResetAgentConnection(RoomAgent? agent)
    {
        AgentEndpointBox.Text = agent?.Connection?.Endpoint ?? string.Empty;
        AgentCredentialBox.Clear();
        AgentClearCredential.IsChecked = false;
        _harnessLauncherPath = agent?.Connection?.LauncherPath;
    }

    private void UpdateAgentConnectionActions(bool showHarness)
    {
        if (AgentConnectionPanel is null || AgentCredentialLabel is null) return;
        var compatible = AgentProvider == CompatibleRoomConnector.Provider;
        var workBuddy = AgentProvider == WorkBuddyRoomConnector.Provider;
        AgentConnectionPanel.Visibility = compatible || workBuddy || showHarness ? Visibility.Visible : Visibility.Collapsed;
        AgentEndpointPanel.Visibility = compatible ? Visibility.Visible : Visibility.Collapsed;
        AgentCredentialLabel.Text = showHarness ? "DeepSeek Harness Web 启动链接（实时）"
            : workBuddy ? "WorkBuddy Access Token" : "API Key（可选）";
        var hasCredential = !string.IsNullOrEmpty(_editingAgent?.Connection?.ProtectedCredential);
        AgentClearCredential.Visibility = hasCredential && (compatible || showHarness) ? Visibility.Visible : Visibility.Collapsed;
        AgentClearCredential.Content = showHarness ? "移除 Web 连接" : "清除已保存的 API Key";
        AgentConnectionHint.Text = showHarness
            ? hasCredential ? $"已保存 {_editingAgent?.Connection?.Endpoint}。留空保留链接，Web 重启后可更新。"
                : "粘贴 dsh web 输出的本机启动链接，可在 Web 客户端实时看同一会话。留空使用 dsh 命令行。"
            : workBuddy
            ? "使用 WorkBuddy 开放平台授权的本地助理 Token，保持桌面客户端在线。"
            : hasCredential ? "留空保留原 Key。更改服务地址后请重新填写。"
                : "使用兼容 Chat Completions 的服务地址。";
        HarnessLauncherPanel.Visibility = showHarness ? Visibility.Visible : Visibility.Collapsed;
        HarnessLauncherText.Text = _harnessLauncherPath is null ? "自动检测" : Path.GetFileName(_harnessLauncherPath);
        HarnessLauncherText.ToolTip = _harnessLauncherPath;
        ResetHarnessLauncherButton.IsEnabled = _harnessLauncherPath is not null;
    }

    private void ChooseHarnessLauncher_Click(object sender, RoutedEventArgs e)
    {
        var browser = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 DeepSeek Harness 的 dsh 启动器",
            Filter = "DeepSeek Harness 启动器|dsh.cmd;dsh.exe",
        };
        if (browser.ShowDialog(this) != true) return;
        if (!DeepSeekHarnessRoomConnector.IsLauncherFile(browser.FileName))
        {
            ShowNotice("请选择安装目录内的 dsh.cmd 或 dsh.exe。");
            return;
        }
        _harnessLauncherPath = browser.FileName;
        UpdateAgentActions();
    }

    private void ResetHarnessLauncher_Click(object sender, RoutedEventArgs e)
    {
        _harnessLauncherPath = null;
        UpdateAgentActions();
    }

    private RoomAgentConnection? ReadAgentConnection()
    {
        if (AgentProvider == DeepSeekHarnessRoomConnector.Provider)
        {
            var launchUrl = AgentCredentialBox.Password.Trim();
            if (launchUrl.Length > 0) return DeepSeekHarnessWebRoomConnector.ParseLaunchUrl(launchUrl, _harnessLauncherPath);
            if (AgentClearCredential.IsChecked != true && _editingAgent?.Connection is { Endpoint: not null } web)
                return web with { LauncherPath = _harnessLauncherPath };
            if (_harnessLauncherPath is null) return null;
            if (DeepSeekHarnessRoomConnector.FindLauncher(_harnessLauncherPath) is null)
                throw new IOException("指定的 dsh 启动器不可用，请重新选择。");
            return new RoomAgentConnection(LauncherPath: _harnessLauncherPath);
        }

        var workBuddy = AgentProvider == WorkBuddyRoomConnector.Provider;
        if (!workBuddy && AgentProvider != CompatibleRoomConnector.Provider) return null;
        var endpoint = workBuddy ? null : CompatibleRoomConnector.ParseEndpoint(AgentEndpointBox.Text).AbsoluteUri;
        var previous = _editingAgent?.Connection;
        var input = AgentCredentialBox.Password.Trim();
        ValidateCredential(input);
        if (workBuddy && input.Length == 0 && string.IsNullOrEmpty(previous?.ProtectedCredential))
            throw new IOException("请填写已授权本地助理的 WorkBuddy Access Token。");

        var sameEndpoint = previous?.Endpoint == endpoint;
        var credential = input.Length > 0 ? RoomAgentConnection.Protect(input)
            : sameEndpoint && AgentClearCredential.IsChecked != true ? previous?.ProtectedCredential : null;
        return new RoomAgentConnection(endpoint, credential);
    }

    private string? ReadAgentCredential(string endpoint)
    {
        var input = AgentCredentialBox.Password.Trim();
        ValidateCredential(input);
        if (input.Length != 0) return input;
        var previous = _editingAgent?.Connection;
        return previous?.Endpoint == endpoint && AgentClearCredential.IsChecked != true ? previous?.Credential() : null;
    }

    private static void ValidateCredential(string input)
    {
        if (input.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))) throw new IOException("凭证中不能含有空格或换行。");
    }

    private static string BuildExternalAgentPrompt(LocalChatRoom room, RoomMessage prompt)
    {
        var recent = string.Join("\n", room.Store.ReadConversation(room.Id, prompt.Id - 1, conversationId: prompt.ConversationId)
            .TakeLast(8).Select(message => $"{message.From}：{message.Text}"));
        if (recent.Length > 6000) recent = recent[^6000..];
        var files = string.Join("、", (prompt.Attachments ?? []).Select(file => file.Name));
        var context = recent.Length == 0 ? string.Empty : $"房间最近消息（供参考）：\n{recent}\n\n";
        var text = $"{context}当前消息：\n{prompt.From}：{prompt.Text}";
        return files.Length == 0 ? text : $"{text}\n\n附件（仅提供名称）：{files}";
    }

    private static Task<string> GenerateExternalAgentReplyAsync(RoomAgent agent, string input, CancellationToken ct,
        bool collaboration = false)
    {
        var connection = agent.Connection ?? throw new IOException("请先在 AI 设置中配置接入信息。");
        var credential = connection.Credential();
        if (agent.Provider == WorkBuddyRoomConnector.Provider)
            return WorkBuddyRoomConnector.Shared.GenerateAsync(credential ??
                throw new IOException("请配置 WorkBuddy Access Token。"), input, ct);

        var endpoint = CompatibleRoomConnector.ParseEndpoint(connection.Endpoint);
        return CompatibleRoomConnector.Shared.GenerateAsync(endpoint, credential, agent.RequestedModel ??
            throw new IOException("请在 AI 设置中选择模型。"), input, collaboration, ct);
    }
}
