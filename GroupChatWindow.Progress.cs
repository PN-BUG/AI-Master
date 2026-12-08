using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using AIMaster.Services;

namespace AIMaster;

public partial class GroupChatWindow
{
    private const int AgentProgressLimit = 1600;
    private readonly ConcurrentDictionary<string, AgentProgressState> _agentProgress = new(StringComparer.Ordinal);
    private readonly ObservableCollection<AgentProgressRow> _agentProgressRows = new();
    private readonly DispatcherTimer _agentProgressTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

    private void InitializeAgentProgress()
    {
        AgentProgressItems.ItemsSource = _agentProgressRows;
        _agentProgressTimer.Tick += (_, _) => FlushAgentProgress();
        _agentProgressTimer.Start();
    }

    /// <summary>Append one live progress fragment for the given room agent.</summary>
    internal void ReportAgentProgress(string roomId, string agentName, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var key = roomId + "|" + agentName;
        var state = _agentProgress.GetOrAdd(key, _ => new AgentProgressState(roomId, agentName));
        lock (state.Sync)
        {
            state.Text.Append(text);
            if (state.Text.Length > AgentProgressLimit)
                state.Text.Remove(0, state.Text.Length - AgentProgressLimit);
            state.Updated = Environment.TickCount64;
        }
    }

    private void CompleteAgentProgress(string roomId, string agentName) =>
        _agentProgress.TryRemove(roomId + "|" + agentName, out _);

    private void ClearAgentProgress() => _agentProgress.Clear();

    private IEnumerable<RoomCollaboration> RunningRoomCollaborations(LocalChatRoom room) =>
        _collaborationRuns.Count == 0 ? [] : room.Store.Collaborations(room.Id)
            .Where(task => _collaborationRuns.ContainsKey(task.Id));

    private void UpdateInterruptAiAction()
    {
        if (InterruptAiButton is null) return;
        UpdateNewConversationAction();
        var visible = false;
        var enabled = false;
        if (_joined && _client is LocalChatRoom room)
        {
            var cancellations = _agentReplyRuns.Where(run => run.RoomId == room.Id).Select(run => run.Cancellation)
                .Concat(RunningRoomCollaborations(room).Select(task => _collaborationRuns[task.Id]))
                .ToList();
            visible = cancellations.Count > 0;
            enabled = cancellations.Any(run => !run.IsCancellationRequested);
        }
        InterruptAiButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        InterruptAiButton.IsEnabled = enabled;
        InterruptAiButton.Content = visible && !enabled ? "正在中断…" : "中断 AI";
    }

    private void InterruptAi_Click(object sender, RoutedEventArgs e)
    {
        if (!_joined || _client is not LocalChatRoom room) return;
        var replies = _agentReplyRuns.Where(run => run.RoomId == room.Id && !run.Cancellation.IsCancellationRequested).ToList();
        var tasks = RunningRoomCollaborations(room).Where(task => !_collaborationRuns[task.Id].IsCancellationRequested).ToList();
        var active = replies.Select(run => run.Cancellation).Concat(tasks.Select(task => _collaborationRuns[task.Id])).ToList();
        if (active.Count == 0) return;
        var agents = tasks.Count == 0 ? [] : room.Store.Agents(room.Id);
        var external = replies.Any(run => run.Agent.Provider == WorkBuddyRoomConnector.Provider)
            || tasks.Any(task => agents.Any(agent => agent.Provider == WorkBuddyRoomConnector.Provider &&
                agent.MemberId == (task.IsPlannerTurn ? task.PlannerId : task.WorkerId)));
        foreach (var operation in active) operation.Cancel();
        UpdateInterruptAiAction();
        if (external) ShowNotice("已取消等待 WorkBuddy。已提交的操作可在 WorkBuddy 客户端停止。");
    }

    private void FlushAgentProgress()
    {
        if (_closed) return;
        var visible = _agentProgress.Values
            .Where(state => state.RoomId == _roomId)
            .OrderBy(state => state.Started)
            .ToList();
        for (var index = _agentProgressRows.Count - 1; index >= 0; index--)
        {
            var row = _agentProgressRows[index];
            if (visible.All(state => state.Key != row.Key)) _agentProgressRows.RemoveAt(index);
        }

        foreach (var state in visible)
        {
            var row = _agentProgressRows.FirstOrDefault(candidate => candidate.Key == state.Key);
            if (row is null)
            {
                row = new AgentProgressRow(state.Key);
                _agentProgressRows.Add(row);
            }
            string text;
            lock (state.Sync) text = state.Text.ToString();
            row.Update(state.Name, text, (int)((Environment.TickCount64 - state.Started) / 1000));
        }

        AgentProgressPanel.Visibility = _agentProgressRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_agentProgressRows.Count != 0) AgentProgressScroll.ScrollToEnd();
    }

    private sealed class AgentProgressState(string roomId, string name)
    {
        internal string Key { get; } = roomId + "|" + name;
        internal string RoomId { get; } = roomId;
        internal string Name { get; } = name;
        internal StringBuilder Text { get; } = new();
        internal object Sync { get; } = new();
        internal long Started { get; } = Environment.TickCount64;
        internal long Updated { get; set; }
    }

    internal sealed class AgentProgressRow(string key) : INotifyPropertyChanged
    {
        private string _header = string.Empty;
        private string _text = string.Empty;
        internal string Key { get; } = key;

        public string Header
        {
            get => _header;
            private set { _header = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Header))); }
        }

        public string Text
        {
            get => _text;
            private set { _text = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Update(string name, string text, int seconds)
        {
            Header = seconds > 0 ? $"{name} · 推理中 {seconds}s" : $"{name} · 推理中";
            if (!string.Equals(Text, text, StringComparison.Ordinal)) Text = text;
        }
    }
}
