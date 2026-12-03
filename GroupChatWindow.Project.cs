using System.Windows;
using System.Windows.Controls;
using AIMaster.Services;

namespace AIMaster;

public partial class GroupChatWindow
{
    private sealed record ProjectOption(string? Directory, string Label)
    {
        public string? ToolTip => Directory;
    }

    private bool RoomProjectIsBusy(LocalChatRoom room) =>
        AgentReplyCount(room.Id) != 0 ||
        room.Store.Collaborations(room.Id).Any(task => _collaborationRuns.ContainsKey(task.Id));

    private void UpdateRoomProjectActions()
    {
        if (RoomProjectButton is null) return;
        var room = _client as LocalChatRoom;
        RoomProjectButton.Visibility = _joined && room is not null ? Visibility.Visible : Visibility.Collapsed;
        if (!_joined || room is null) return;

        var directory = room.Store.GetProjectDirectory(room.Id);
        var projects = room.Store.GetProjectDirectories(room.Id);
        RoomProjectCaption.Text = directory is not null
            ? projects.Count == 1 ? $"项目目录 · {ProjectName(directory)}" : $"项目目录 · {ProjectName(directory)}（{projects.Count}）"
            : projects.Count == 0 ? "项目目录 · 未绑定" : $"项目目录 · {projects.Count} 个";
        RoomProjectButton.ToolTip = directory is null ? "管理这个房间的项目目录" : $"默认项目：{directory}";
        if (RoomProjectPanel.Visibility == Visibility.Visible)
        {
            var selected = (RoomProjectBox.SelectedItem as ProjectOption)?.Directory;
            var options = projects.Select(project => new ProjectOption(project, ProjectLabel(project, projects) +
                (LocalChatStore.SameProject(project, directory) ? " · 默认" : ""))).ToList();
            if (!RoomProjectBox.Items.OfType<ProjectOption>().SequenceEqual(options))
            {
                RoomProjectBox.ItemsSource = options;
                RoomProjectBox.SelectedItem = options.FirstOrDefault(option => LocalChatStore.SameProject(option.Directory, selected))
                    ?? options.FirstOrDefault(option => LocalChatStore.SameProject(option.Directory, directory)) ?? options.FirstOrDefault();
            }
        }
        var busy = RoomProjectIsBusy(room);
        ChangeRoomProjectButton.IsEnabled = !busy;
        ChangeRoomProjectButton.ToolTip = busy ? "当前房间有 AI 正在运行，请等它结束或停止后再更改目录。" : null;
        UpdateProjectSelection(room, busy);
        if (CollaborationForm.Visibility == Visibility.Visible)
            UpdateCollaborationWorkspaceLabel();
    }

    private static string ProjectName(string path) => new DirectoryInfo(path).Name;

    private static string ProjectLabel(string path, IReadOnlyList<string> projects)
    {
        var name = ProjectName(path);
        return projects.Any(other => !LocalChatStore.SameProject(other, path) &&
            string.Equals(ProjectName(other), name, StringComparison.OrdinalIgnoreCase)) ? path : name;
    }

    private void RoomProjectSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_client is LocalChatRoom room && ClearRoomProjectButton is not null)
            UpdateProjectSelection(room, RoomProjectIsBusy(room));
    }

    private void UpdateProjectSelection(LocalChatRoom room, bool busy)
    {
        var selected = (RoomProjectBox.SelectedItem as ProjectOption)?.Directory;
        var defaultProject = room.Store.GetProjectDirectory(room.Id);
        RoomProjectLocation.Text = selected ?? "尚未添加项目目录";
        RoomProjectLocation.ToolTip = selected;
        ClearRoomProjectButton.IsEnabled = !busy && selected is not null;
        DefaultRoomProjectButton.IsEnabled = !busy && !LocalChatStore.SameProject(selected, defaultProject) && Directory.Exists(selected);
        UnsetDefaultProjectButton.IsEnabled = !busy && defaultProject is not null;
    }

    private void RoomProject_Click(object sender, RoutedEventArgs e)
    {
        if (!_joined || _client is not LocalChatRoom) return;
        RoomProjectPanel.Visibility = RoomProjectPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
        UpdateRoomProjectActions();
    }

    private void ChangeRoomProject_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not LocalChatRoom room || RoomProjectIsBusy(room)) return;
        var previous = room.Store.GetProjectDirectory(room.Id);
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "添加房间项目目录", Multiselect = true };
        if (Directory.Exists(previous)) dialog.InitialDirectory = previous!;
        if (dialog.ShowDialog(this) == true && ReferenceEquals(_client, room))
            ChangeProjectBindings(room, () => room.Store.AddProjectDirectories(room.Id, dialog.FolderNames),
                "已更新房间项目列表。");
    }

    private void ClearRoomProject_Click(object sender, RoutedEventArgs e)
    {
        if (_client is LocalChatRoom room && RoomProjectBox.SelectedItem is ProjectOption { Directory: { } directory })
            ChangeProjectBindings(room, () => room.Store.RemoveProjectDirectory(room.Id, directory), "已从房间移除项目目录。");
    }

    private void DefaultRoomProject_Click(object sender, RoutedEventArgs e)
    {
        if (_client is LocalChatRoom room && RoomProjectBox.SelectedItem is ProjectOption { Directory: { } directory })
            ChangeProjectBindings(room, () => room.Store.SetProjectDirectory(room.Id, directory), "已更新默认项目。");
    }

    private void UnsetDefaultProject_Click(object sender, RoutedEventArgs e)
    {
        if (_client is LocalChatRoom room)
            ChangeProjectBindings(room, () => room.Store.SetProjectDirectory(room.Id, null), "已取消默认项目。");
    }

    private void ChangeProjectBindings(LocalChatRoom room, Action change, string notice)
    {
        if (RoomProjectIsBusy(room))
        {
            ShowNotice("当前房间有 AI 正在运行，请等它结束或停止后再更改目录。");
            return;
        }
        try
        {
            change();
            CollaborationAllowWrites.IsChecked = false;
            if (CollaborationForm.Visibility == Visibility.Visible) LoadCollaborationProjects(room);
            UpdateRoomProjectActions();
            UpdateCollaborationDetails(room);
            ShowNotice(notice);
        }
        catch (Exception ex) when (IsRequestError(ex)) { ShowNotice(ex.Message); }
    }
}
