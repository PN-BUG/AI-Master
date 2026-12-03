using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using AIMaster.Services;

namespace AIMaster;

public partial class GroupChatWindow
{
    private bool _connectingSharedCodex;
    private bool CanSwitchCodexConnection => !_agentReplyRuns.Any(run => run.Agent.Provider == "codex") && _collaborationRuns.Count == 0;

    private void UpdateNativeAgentActions(RoomAgent? agent)
    {
        if (NativeAgentDetails is null || OpenNativeAgentButton is null || OpenCodexTerminalButton is null ||
            ConnectSharedCodexButton is null) return;
        var hasSession = agent?.ThreadId is { Length: > 0 };
        var codex = agent?.Provider == "codex";
        var harness = agent?.Provider == DeepSeekHarnessRoomConnector.Provider;
        var harnessWeb = harness && agent?.Connection?.Endpoint is not null;
        OpenNativeAgentButton.Visibility = (hasSession && (codex || harness)) ? Visibility.Visible : Visibility.Collapsed;
        OpenNativeAgentButton.Content = codex ? "Codex 桌面" : harnessWeb ? "Harness Web" : "Harness 桌面";
        OpenCodexTerminalButton.Visibility = codex && hasSession ? Visibility.Visible : Visibility.Collapsed;
        ConnectSharedCodexButton.Visibility = codex && !CodexConnector.UsingSharedDaemon ? Visibility.Visible : Visibility.Collapsed;
        ConnectSharedCodexButton.IsEnabled = !_connectingSharedCodex && CanSwitchCodexConnection;
        NativeAgentDetails.Visibility = agent is null ? Visibility.Collapsed : Visibility.Visible;
        NativeAgentDetails.Text = agent?.Provider switch
        {
            "codex" when !hasSession => "首次回复时创建 Codex 会话。",
            "codex" => agent!.NativeSessionTitle ?? "已有对话优先交给 Codex 桌面运行。",
            DeepSeekHarnessRoomConnector.Provider when harnessWeb && !hasSession => "首次回复时在 Harness Web 创建实时会话。",
            DeepSeekHarnessRoomConnector.Provider when harnessWeb && _client is LocalChatRoom room =>
                agent!.NativeSessionTitle ?? DeepSeekHarnessWebRoomConnector.SessionTitle(room.Store.GetRoomName(room.Id), agent.Name),
            DeepSeekHarnessRoomConnector.Provider when DeepSeekHarnessWebRoomConnector.HasDesktopDescriptor =>
                agent?.NativeSessionTitle ?? "下一条消息将发送到 Harness 桌面会话。",
            DeepSeekHarnessRoomConnector.Provider when hasSession => "当前使用 dsh 命令行。桌面端可查看已保存的会话。",
            DeepSeekHarnessRoomConnector.Provider => "在 AI 设置中填写 Harness Web 启动链接可启用实时会话。",
            WorkBuddyRoomConnector.Provider => "消息由 WorkBuddy 本地助理处理。",
            _ => "由 API 生成回复，聊天记录保存在 AI聊天室。"
        };
        if (agent is not null && (codex || harness) && _client is LocalChatRoom local)
        {
            var project = local.Store.GetProjectDirectory(local.Id, agent);
            NativeAgentDetails.Text = (project is null ? "房间独立目录" : ProjectName(project)) + "\n" + NativeAgentDetails.Text;
            NativeAgentDetails.ToolTip = string.Join("\n", new[] { project, agent.ThreadId }.OfType<string>());
        }
        else NativeAgentDetails.ToolTip = null;
    }

    private async void ConnectSharedCodex_Click(object sender, RoutedEventArgs e)
    {
        if (_connectingSharedCodex || !CanSwitchCodexConnection) return;
        _connectingSharedCodex = true;
        UpdateNativeAgentActions(SelectedEditableAgent());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            await CodexAppServerClient.StartSharedDaemonAsync(deadline.Token);
            if (_closed) return;
            if (!CanSwitchCodexConnection)
            {
                ShowNotice("Codex 共用服务已启动。当前任务结束后可重新连接。");
                return;
            }
            await CodexConnector.ReconnectAsync(deadline.Token);
            ShowNotice(CodexConnector.UsingSharedDaemon ? "Codex 共用服务已连接。可用「Codex 终端」实时跟随。"
                : "当前 Codex 仍使用独立服务。");
        }
        catch (Exception ex) when (CodexRoomConnector.IsConnectorError(ex) || ex is Win32Exception)
        {
            if (!_closed) ShowNotice(ex is OperationCanceledException ? "等待 Codex 共用服务超时。" : ex.Message);
        }
        finally
        {
            _connectingSharedCodex = false;
            if (!_closed) UpdateNativeAgentActions(SelectedEditableAgent());
        }
    }

    private void OpenNativeAgent_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEditableAgent() is not { ThreadId.Length: > 0 } agent) return;
        OpenNativeSession(agent, agent.ThreadId);
    }

    private void OpenNativeSession(RoomAgent agent, string threadId, string? title = null)
    {
        try
        {
            if (agent.Provider == "codex" && Guid.TryParse(threadId, out var id))
                OpenShell($"codex://threads/{id:D}");
            else if (agent.Provider == DeepSeekHarnessRoomConnector.Provider && agent.Connection is { Endpoint: not null } web)
            {
                OpenShell(DeepSeekHarnessWebRoomConnector.LaunchUri(web).AbsoluteUri);
                if (title is null && _client is LocalChatRoom room)
                    title = agent.NativeSessionTitle ?? DeepSeekHarnessWebRoomConnector.SessionTitle(room.Store.GetRoomName(room.Id), agent.Name);
                if (title is not null) ShowNotice($"在 Harness Web 的项目列表中选择「{title}」。");
            }
            else if (agent.Provider == DeepSeekHarnessRoomConnector.Provider)
            {
                if (!DeepSeekDesktopApp.Activate(DeepSeekDesktopApp.OpenUri)) ShowNotice("无法打开 DeepSeek Harness 桌面端。");
                else if ((title ?? agent.NativeSessionTitle) is { } sessionTitle)
                    ShowNotice($"在 Harness 桌面端选择「{sessionTitle}」。");
            }
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            ShowNotice("无法打开原客户端，请检查客户端安装或连接。");
        }
    }

    private void OpenCodexTerminal_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom room || SelectedEditableAgent() is not { Provider: "codex" } agent ||
            !Guid.TryParse(agent.ThreadId, out var threadId)) return;
        OpenCodexTerminal(room, room.Store.GetProjectDirectory(room.Id, agent), threadId);
    }

    private void OpenCodexTerminal(LocalChatRoom room, string? project, Guid threadId)
    {
        try
        {
            var path = CodexAppServerClient.ResolveCodexExecutable();
            if (path is null) throw new IOException("未找到 Codex CLI。");
            var info = new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WorkingDirectory = room.Store.GetExecutionDirectory(room.Id, project),
                Arguments = CodexConnector.UsingSharedDaemon ? $"resume --remote unix:// {threadId:D}" : $"resume {threadId:D}",
            };
            using var process = Process.Start(info);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            ShowNotice("无法在终端打开 Codex 会话。");
        }
    }

    private static void OpenShell(string target)
    {
        using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }
}
