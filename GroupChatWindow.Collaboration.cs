using System.Windows;
using System.Windows.Controls;
using AIMaster.Services;

namespace AIMaster;

public partial class GroupChatWindow
{
    private readonly Dictionary<Guid, CancellationTokenSource> _collaborationRuns = [];
    private readonly Dictionary<Guid, string> _collaborationProgress = [];
    private readonly Dictionary<Guid, string> _collaborationWorkspaces = [];
    private bool _refreshingCollaborations;
    private sealed record CollaborationItem(Guid Id, string Title);

    private void ShowCollaboration_Click(object sender, RoutedEventArgs e)
    {
        if (!_joined || _client is not LocalChatRoom room) return;
        if (CollaborationPanel.Visibility == Visibility.Visible) return;
        CollaborationPanel.Visibility = Visibility.Visible;
        SetRoomView(collaboration: true);
        CollaborationNotice.Text = string.Empty;
        RefreshCollaborationList(room);
        if (CollaborationList.SelectedItem is null) OpenCollaborationForm(room);
    }

    private void CloseCollaborationPanel()
    {
        if (CollaborationPanel.Visibility != Visibility.Visible) return;
        CollaborationPanel.Visibility = Visibility.Collapsed;
        CollaborationForm.Visibility = Visibility.Collapsed;
        CollaborationDetails.Visibility = Visibility.Collapsed;
        CollaborationAnswer.Clear();
        SetRoomView(collaboration: false);
    }

    private void NewCollaboration_Click(object sender, RoutedEventArgs e)
    {
        if (_client is LocalChatRoom room) OpenCollaborationForm(room);
    }

    private void OpenCollaborationForm(LocalChatRoom room)
    {
        var agents = room.Store.Agents(room.Id).Where(agent => agent.Enabled &&
            agent.Provider is "codex" or "deepseek" or DeepSeekHarnessRoomConnector.Provider
                or CompatibleRoomConnector.Provider or WorkBuddyRoomConnector.Provider).ToList();
        CollaborationPlanner.ItemsSource = CollaborationWorker.ItemsSource = agents;
        CollaborationPlanner.SelectedIndex = agents.Count > 0 ? 0 : -1;
        CollaborationWorker.SelectedIndex = agents.Count > 1 ? 1 : -1;
        LoadCollaborationProjects(room, reset: true);
        CollaborationAllowWrites.IsChecked = false;
        UpdateCollaborationWorkspaceLabel();
        CollaborationGoal.Text = InputBox.Text;
        CollaborationForm.Visibility = Visibility.Visible;
        CollaborationDetails.Visibility = Visibility.Collapsed;
        CollaborationNotice.Text = agents.Count < 2 ? "请先在房间添加并启用两个 AI 成员。" : string.Empty;
        CollaborationGoal.Focus();
    }

    private void CollaborationWorker_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CollaborationAllowWrites is null) return;
        CollaborationAllowWrites.IsChecked = false;
        UpdateCollaborationWorkspaceLabel();
    }

    private void UpdateCollaborationWorkspaceLabel()
    {
        var directory = (CollaborationProjectBox?.SelectedItem as ProjectOption)?.Directory;
        CollaborationWorkspaceLabel.Text = directory is null ? "使用房间独立目录。" : directory;
        var allowed = Directory.Exists(directory) &&
            CollaborationWorker.SelectedItem is RoomAgent { Provider: "codex" or DeepSeekHarnessRoomConnector.Provider };
        CollaborationAllowWrites.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
        if (!allowed) CollaborationAllowWrites.IsChecked = false;
    }

    private void LoadCollaborationProjects(LocalChatRoom room, bool reset = false)
    {
        var selected = !reset && CollaborationProjectBox.SelectedItem is ProjectOption previous
            ? previous.Directory : room.Store.GetProjectDirectory(room.Id);
        var options = new List<ProjectOption> { new(null, "房间独立目录") };
        options.AddRange(room.Store.GetProjectDirectories(room.Id).Select(path => new ProjectOption(path, path)));
        CollaborationProjectBox.ItemsSource = options;
        CollaborationProjectBox.SelectedItem = options.FirstOrDefault(option =>
            LocalChatStore.SameProject(option.Directory, selected)) ?? options[0];
    }

    private void StartCollaboration_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom room) return;
        var goal = CollaborationGoal.Text.Trim();
        if (goal.Length == 0 || CollaborationPlanner.SelectedItem is not RoomAgent planner ||
            CollaborationWorker.SelectedItem is not RoomAgent worker || planner.MemberId == worker.MemberId)
        {
            CollaborationNotice.Text = "请输入任务目标，并选择两个不同的 AI。";
            return;
        }
        var project = (CollaborationProjectBox.SelectedItem as ProjectOption)?.Directory;
        if (!IsAvailableProject(room, project))
        {
            CollaborationNotice.Text = "房间项目目录已不可用，请在房间里重新绑定。";
            return;
        }
        var authorizedDirectory = CollaborationAllowWrites.IsChecked == true &&
            worker.Provider is "codex" or DeepSeekHarnessRoomConnector.Provider ? project : null;
        try
        {
            var task = room.Store.SaveCollaboration(room.Id, new RoomCollaboration(Guid.NewGuid(), DateTimeOffset.Now,
                goal, _me, planner.MemberId, planner.Name, worker.MemberId, worker.Name, authorizedDirectory)
                { ProjectDirectory = project ?? string.Empty });
            CollaborationForm.Visibility = Visibility.Collapsed;
            CollaborationNotice.Text = string.Empty;
            RefreshCollaborationList(room, task.Id);
            StartCollaborationRun(room, task);
        }
        catch (Exception ex) when (IsRequestError(ex)) { CollaborationNotice.Text = ex.Message; }
    }

    private void RefreshCollaborationList(LocalChatRoom room, Guid? select = null)
    {
        select ??= (CollaborationList.SelectedItem as CollaborationItem)?.Id;
        var items = room.Store.Collaborations(room.Id).Where(task => IsCollaborationOwner(task))
            .OrderByDescending(task => task.Created)
            .Select(task => new CollaborationItem(task.Id, task.Goal.Split('\n')[0].Trim()))
            .ToList();
        _refreshingCollaborations = true;
        try
        {
            CollaborationList.ItemsSource = items;
            CollaborationList.SelectedItem = items.FirstOrDefault(item => item.Id == select) ?? items.FirstOrDefault();
        }
        finally { _refreshingCollaborations = false; }
        UpdateCollaborationDetails(room);
    }

    private void CollaborationSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingCollaborations || _client is not LocalChatRoom room) return;
        CollaborationForm.Visibility = Visibility.Collapsed;
        CollaborationNotice.Text = string.Empty;
        CollaborationAnswer.Clear();
        UpdateCollaborationDetails(room);
    }

    private RoomCollaboration? SelectedCollaboration(LocalChatRoom room) =>
        CollaborationList.SelectedItem is CollaborationItem selected
            ? room.Store.Collaborations(room.Id).FirstOrDefault(task => task.Id == selected.Id && IsCollaborationOwner(task))
            : null;

    private bool IsCollaborationOwner(RoomCollaboration task) =>
        string.Equals(task.Owner, _me, StringComparison.OrdinalIgnoreCase);

    private void UpdateCollaborationBadge()
    {
        if (_closed) return;
        if (_client is not LocalChatRoom room) { CollaborationButton.Content = "协作任务"; return; }
        var tasks = room.Store.Collaborations(room.Id).Where(IsCollaborationOwner).ToList();
        var waiting = tasks.Count(task => task.Phase == CollaborationPhase.WaitingForUser);
        var running = tasks.Count(task => _collaborationRuns.ContainsKey(task.Id) && !task.Finished);
        CollaborationButton.Content = waiting > 0 ? $"协作任务 · {waiting} 待答"
            : running > 0 ? $"协作任务 · {running} 进行中" : "协作任务";
    }

    private void UpdateCollaborationDetails(LocalChatRoom room)
    {
        if (_closed || !ReferenceEquals(room, _client)) return;
        UpdateCollaborationBadge();
        if (CollaborationPanel.Visibility != Visibility.Visible || CollaborationForm.Visibility == Visibility.Visible) return;
        var task = SelectedCollaboration(room);
        CollaborationDetails.Visibility = task is null ? Visibility.Collapsed : Visibility.Visible;
        if (task is null) return;
        var waiting = task.Phase == CollaborationPhase.WaitingForUser;
        var running = _collaborationRuns.ContainsKey(task.Id);
        var phase = task.Phase switch
        {
            CollaborationPhase.Planning => $"{task.PlannerName} 正在规划",
            CollaborationPhase.Working => $"{task.WorkerName} 正在实现",
            CollaborationPhase.Consulting => $"{task.PlannerName} 正在答复 {task.WorkerName}",
            CollaborationPhase.WaitingForUser => "等待你回答",
            CollaborationPhase.Done => "已完成",
            _ => "已停止"
        };
        CollaborationStatus.Text = !task.Finished && !waiting && !running
            ? $"待继续 · {(task.IsPlannerTurn ? task.PlannerName : task.WorkerName)}" : phase;
        CollaborationRoles.Text = $"规划者 {task.PlannerName} · 实现者 {task.WorkerName} · 已执行 {task.Turns} 轮"
            + (task.Workspace is null ? $"\n{TaskProject(room, task) ?? "房间独立目录"} · 文字交付" : $"\n本任务授权修改：{task.Workspace}");
        var agents = room.Store.Agents(room.Id);
        OpenPlannerSessionButton.Visibility = task.PlannerSessionId is not null && agents.Any(agent => agent.MemberId == task.PlannerId)
            ? Visibility.Visible : Visibility.Collapsed;
        OpenWorkerSessionButton.Visibility = task.WorkerSessionId is not null && agents.Any(agent => agent.MemberId == task.WorkerId)
            ? Visibility.Visible : Visibility.Collapsed;
        var progress = _collaborationProgress.GetValueOrDefault(task.Id);
        CollaborationLiveProgress.Text = progress;
        CollaborationLiveProgress.Visibility = string.IsNullOrWhiteSpace(progress) ? Visibility.Collapsed : Visibility.Visible;
        CollaborationDescription.Text = task.Goal;
        CollaborationNotice.Text = task.Error ?? string.Empty;
        CollaborationDecision.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        CollaborationQuestion.Text = task.Question ?? string.Empty;
        CollaborationOptions.ItemsSource = task.Options;
        CollaborationHistory.ItemsSource = task.History.Reverse().ToList();
        ResumeCollaborationButton.Visibility = !task.Finished && !waiting && !running ? Visibility.Visible : Visibility.Collapsed;
        StopCollaborationButton.Visibility = !task.Finished ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResumeCollaboration_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom room || SelectedCollaboration(room) is not { Finished: false } task ||
            task.Phase == CollaborationPhase.WaitingForUser || _collaborationRuns.ContainsKey(task.Id)) return;
        try
        {
            if (!IsAvailableProject(room, TaskProject(room, task)))
            {
                var project = room.Store.GetProjectDirectory(room.Id);
                if (!IsAvailableProject(room, project)) project = null;
                var canWrite = project is not null && task.Workspace is not null;
                var confirm = project is null ? "房间已解绑项目目录。是否改为文字交付并继续？"
                    : canWrite ? $"是否允许实现者修改新的默认目录并继续？\n\n{project}"
                    : $"是否使用新的默认目录并继续？\n\n{project}";
                if (WpfMessageBox.Show(this, confirm, "确认任务权限", MessageBoxButton.YesNo,
                        MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                if (!ReferenceEquals(room, _client)) return;
                var log = project is null ? "本任务改用房间独立目录。" : $"本任务改用 {project}。";
                task = room.Store.SaveCollaboration(room.Id, task.Record(_me, "调整任务权限", log)
                    with
                    {
                        Workspace = canWrite ? project : null, ProjectDirectory = project ?? string.Empty,
                        PlannerSessionId = null, WorkerSessionId = null
                    });
            }
            StartCollaborationRun(room, task);
        }
        catch (Exception ex) when (IsRequestError(ex)) { CollaborationNotice.Text = ex.Message; }
    }

    private void StopCollaboration_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom room || SelectedCollaboration(room) is not { Finished: false } task) return;
        try
        {
            room.Store.SaveCollaboration(room.Id, task.Record(_me, "停止", "任务已由用户停止。")
                with { Phase = CollaborationPhase.Stopped, Error = null });
            if (_collaborationRuns.TryGetValue(task.Id, out var run)) run.Cancel();
            UpdateInterruptAiAction();
            UpdateCollaborationDetails(room);
        }
        catch (Exception ex) when (IsRequestError(ex)) { CollaborationNotice.Text = ex.Message; }
    }

    private void CollaborationOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Content: string option }) AnswerCollaboration(option);
    }

    private void SubmitCollaborationAnswer_Click(object sender, RoutedEventArgs e) =>
        AnswerCollaboration(CollaborationAnswer.Text.Trim());

    private void AnswerCollaboration(string answer)
    {
        if (_client is not LocalChatRoom room || SelectedCollaboration(room) is not { } task ||
            task.Phase != CollaborationPhase.WaitingForUser) return;
        try
        {
            var updated = room.Store.SaveCollaboration(room.Id, task.ApplyAnswer(answer));
            CollaborationAnswer.Clear();
            StartCollaborationRun(room, updated);
        }
        catch (Exception ex) when (IsRequestError(ex)) { CollaborationNotice.Text = ex.Message; }
    }

    private void StartCollaborationRun(LocalChatRoom room, RoomCollaboration task)
    {
        if (_collaborationRuns.ContainsKey(task.Id)) return;
        var project = TaskProject(room, task);
        if (!IsAvailableProject(room, project) ||
            (task.Workspace is not null && !LocalChatStore.SameProject(task.Workspace, project)))
        {
            UpdateCollaborationDetails(room);
            CollaborationNotice.Text = "任务项目目录已不可用，请点击「继续任务」重新确认目录。";
            return;
        }
        if (task.Workspace is { } workspace)
        {
            if (_collaborationWorkspaces.Values.Any(active => ContainsPath(active, workspace) || ContainsPath(workspace, active)))
            {
                UpdateCollaborationDetails(room);
                CollaborationNotice.Text = "另一个协作任务正在使用这个工作目录，请等它结束后继续。";
                return;
            }
            _collaborationWorkspaces.Add(task.Id, workspace);
        }
        var run = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        _collaborationRuns.Add(task.Id, run);
        if (ReferenceEquals(room, _client))
        {
            UpdateRoomProjectActions();
            UpdateInterruptAiAction();
        }
        _ = RunCollaborationAsync(room, task, run);
    }

    private static bool IsAvailableProject(LocalChatRoom room, string? directory) => directory is null ||
        (Directory.Exists(directory) && room.Store.GetProjectDirectories(room.Id).Any(path => LocalChatStore.SameProject(path, directory)));

    private static string? TaskProject(LocalChatRoom room, RoomCollaboration task)
    {
        var path = task.ProjectDirectory ?? task.Workspace ?? room.Store.GetProjectDirectory(room.Id);
        return string.IsNullOrEmpty(path) ? null : path;
    }

    private static bool ContainsPath(string parent, string candidate)
    {
        var relative = Path.GetRelativePath(parent, candidate);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private async Task RunCollaborationAsync(LocalChatRoom room, RoomCollaboration task, CancellationTokenSource run)
    {
        var ct = run.Token;
        string? interruptionError = null;
        try
        {
            if (task.Error is not null) task = room.Store.SaveCollaboration(room.Id, task with { Error = null });
            while (!task.Finished && task.Phase != CollaborationPhase.WaitingForUser)
            {
                ct.ThrowIfCancellationRequested();
                if (task.Turns >= CollaborationProtocol.MaximumTurns)
                {
                    room.Store.SaveCollaboration(room.Id, task.Record("协作任务", "停止", "已达到最大协作轮数。")
                        with { Phase = CollaborationPhase.Stopped });
                    break;
                }
                _collaborationProgress.Remove(task.Id);
                UpdateCollaborationDetails(room);
                var target = task.IsPlannerTurn ? task.PlannerId : task.WorkerId;
                var agents = room.Store.Agents(room.Id);
                var agent = agents.FirstOrDefault(candidate => candidate.MemberId == target && candidate.Enabled)
                    ?? throw new IOException("参与本阶段的 AI 已移除或暂停。");
                var input = CollaborationProtocol.Request(task);
                var reply = await GenerateCollaborationReplyAsync(room, task, agent, input, ct, sessionId =>
                {
                    ct.ThrowIfCancellationRequested();
                    if ((task.IsPlannerTurn ? task.PlannerSessionId : task.WorkerSessionId) == sessionId) return;
                    task = room.Store.SaveCollaboration(room.Id, task.IsPlannerTurn
                        ? task with { PlannerSessionId = sessionId } : task with { WorkerSessionId = sessionId });
                    UpdateCollaborationDetails(room);
                });
                ct.ThrowIfCancellationRequested();
                task = room.Store.SaveCollaboration(room.Id, CollaborationProtocol.ApplyReply(task, reply));
            }
        }
        catch (RoomAgentInterruptException ex)
        {
            interruptionError = ex.Message;
        }
        catch (Exception ex) when (IsRequestError(ex) || CodexRoomConnector.IsConnectorError(ex)
                                   || ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested)
            {
                var message = ex is System.Text.Json.JsonException ? "AI 没有按约定返回任务结果，可重试当前阶段。" : ex.Message;
                try { room.Store.SaveCollaboration(room.Id, task with { Error = message }); }
                catch (Exception storeError) when (IsRequestError(storeError))
                {
                    if (!_closed && ReferenceEquals(room, _client)) ShowNotice($"无法保存任务状态：{storeError.Message}");
                }
            }
        }
        finally
        {
            _collaborationRuns.Remove(task.Id);
            _collaborationWorkspaces.Remove(task.Id);
            _collaborationProgress.Remove(task.Id);
            run.Dispose();
            if (!_closed && _client is LocalChatRoom current && current.Id == room.Id)
            {
                UpdateRoomProjectActions();
                UpdateCollaborationDetails(current);
                UpdateInterruptAiAction();
                if (interruptionError is not null) ShowNotice(interruptionError);
            }
        }
    }

    private Task<string> GenerateCollaborationReplyAsync(LocalChatRoom room, RoomCollaboration task, RoomAgent agent,
        string input, CancellationToken ct, Action<string> sessionReady)
    {
        void Progress(string text)
        {
            if (_closed || ct.IsCancellationRequested) return;
            _collaborationProgress[task.Id] = text.Length > 1200 ? text[..1200] + "…" : text;
            UpdateCollaborationDetails(room);
        }

        var project = TaskProject(room, task);
        var sessionId = task.IsPlannerTurn ? task.PlannerSessionId : task.WorkerSessionId;
        var writable = !task.IsPlannerTurn && task.Workspace is not null;
        if (agent.Provider == "codex")
            return CodexConnector.RunCollaborationAsync(room, agent, input,
                project, writable ? task.Workspace : null, ct, Progress, sessionId, sessionReady);
        if (agent.Provider == DeepSeekHarnessRoomConnector.Provider)
        {
            return RunHarnessCollaborationAsync(room, task, agent, project, input, writable, sessionId, sessionReady, Progress, ct);
        }
        if (agent.Provider is CompatibleRoomConnector.Provider or WorkBuddyRoomConnector.Provider)
            return GenerateExternalAgentReplyAsync(agent, input, ct, collaboration: true);
        var key = GetDeepSeekKey();
        if (string.IsNullOrWhiteSpace(key)) throw new IOException("请先配置 DeepSeek API Key。");
        var prompt = new RoomMessage(0, task.Owner, input, [], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, null);
        return DeepSeekRoomConnector.Shared.GenerateAsync(room, agent, prompt, key, ct, collaborationInput: input);
    }

    private static string HarnessTaskTitle(LocalChatRoom room, RoomCollaboration task, RoomAgent agent)
    {
        var goal = task.Goal.Split('\n')[0].Trim();
        if (goal.Length > 36) goal = goal[..(char.IsHighSurrogate(goal[35]) ? 35 : 36)];
        var roleName = agent.MemberId == task.PlannerId ? task.PlannerName : task.WorkerName;
        return $"{DeepSeekHarnessWebRoomConnector.SessionTitle(room.Store.GetRoomName(room.Id), roleName)} · {goal}";
    }

    private static async Task<string> RunHarnessCollaborationAsync(LocalChatRoom room, RoomCollaboration task, RoomAgent agent,
        string? project, string input, bool writable, string? sessionId,
        Action<string> sessionReady, Action<string> progress, CancellationToken ct)
    {
        input = LocalChatStore.WithAdditionalProjectContext(input, room.Store.GetAdditionalProjects(room.Id, agent)
            .Where(path => !LocalChatStore.SameProject(path, project)).ToArray());
        using var client = agent.Connection is { Endpoint: not null } web
            ? new DeepSeekHarnessWebRoomConnector(web) : DeepSeekHarnessWebRoomConnector.TryOpenDesktop();
        if (client is not null)
            return await client.GenerateAsync(room.Store.GetExecutionDirectory(room.Id, project),
                HarnessTaskTitle(room, task, agent), sessionId, input, writable, sessionReady, progress, ct);
        return await DeepSeekHarnessRoomConnector.GenerateAsync(room, input, GetDeepSeekKey(),
            (WpfApplication.Current as App)?.ReadChatOpenCodeGoKey(), ct, agent.Connection?.LauncherPath,
            allowWrites: writable, progress: progress, projectDirectory: project, sessionId: sessionId, sessionReady: sessionReady);
    }

    private void OpenCollaborationNative_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom room || SelectedCollaboration(room) is not { } task) return;
        var planner = ReferenceEquals(sender, OpenPlannerSessionButton);
        var thread = planner ? task.PlannerSessionId : task.WorkerSessionId;
        var agent = room.Store.Agents(room.Id).FirstOrDefault(value => value.MemberId == (planner ? task.PlannerId : task.WorkerId));
        if (agent is null || thread is null) return;
        if (agent.Provider == "codex" && CodexConnector.UsingSharedDaemon && Guid.TryParse(thread, out var id))
            OpenCodexTerminal(room, TaskProject(room, task), id);
        else OpenNativeSession(agent, thread,
            agent.Provider == DeepSeekHarnessRoomConnector.Provider ? HarnessTaskTitle(room, task, agent) : null);
    }
}
