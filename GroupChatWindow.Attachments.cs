using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using AIMaster.Services;

namespace AIMaster;

public partial class GroupChatWindow
{
    private const int MaximumAttachments = 8;
    private const long MaximumAttachmentBatchBytes = 32L * 1024 * 1024;
    private bool CanEditAttachments => _joined && !_sending && !_connecting && !_creatingRoom
        && AgentPanel.Visibility != Visibility.Visible && CollaborationPanel.Visibility != Visibility.Visible;

    private void AttachmentMenu_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditAttachments || AttachmentButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = AttachmentButton;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    private void ChooseAttachments_Click(object sender, RoutedEventArgs e)
    {
        var files = _client?.SupportsFiles == true;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "添加文件或图片",
            Filter = files ? "所有文件|*.*" : "图片|*.png;*.jpg;*.jpeg;*.gif;*.webp",
            Multiselect = files,
        };
        if (dialog.ShowDialog(this) != true) return;
        AddAttachments(dialog.FileNames);
        InputBox.Focus();
    }

    private void PasteAttachments_Click(object sender, RoutedEventArgs e)
    {
        if (!PasteClipboardAttachments()) ShowNotice("剪贴板中没有可添加的文件或图片。");
        InputBox.Focus();
    }

    private bool PasteClipboardAttachments()
    {
        try { return Clipboard.GetDataObject() is { } data && AddAttachmentsFromData(data); }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowNotice("剪贴板暂不可用，请重试。");
            return false;
        }
    }

    private void InputBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (AddAttachmentsFromData(e.DataObject)) e.CancelCommand();
    }

    internal bool AddAttachmentsFromData(IDataObject data)
    {
        if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files)
        {
            AddAttachments(files);
            return true;
        }
        if (!data.GetDataPresent(DataFormats.Bitmap) || data.GetData(DataFormats.Bitmap) is not BitmapSource image) return false;
        if (!CanEditAttachments) return true;
        if ((long)image.PixelWidth * image.PixelHeight > 32_000_000)
        {
            ShowNotice("剪贴板图片过大，请缩小后再粘贴。");
            return true;
        }

        var path = Path.Combine(Path.GetDirectoryName(_configPath)!,
            "clipboard-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var output = File.Open(path, FileMode.CreateNew))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                encoder.Save(output);
            }
            if (!AddAttachment(path, "剪贴板图片.png", temporary: true, out var error))
            {
                DeleteClipboardFile(path);
                ShowNotice(error);
            }
            else ShowNotice();
            UpdateActions();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            DeleteClipboardFile(path);
            ShowNotice("无法读取剪贴板中的图片。");
        }
        return true;
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = CanEditAttachments && (e.AllowedEffects & DragDropEffects.Copy) != 0
            ? DragDropEffects.Copy : DragDropEffects.None;
        DropCue.Visibility = e.Effects == DragDropEffects.Copy ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void Window_PreviewDragLeave(object sender, DragEventArgs e) => DropCue.Visibility = Visibility.Collapsed;

    private void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        DropCue.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (!CanEditAttachments) return;
        AddAttachmentsFromData(e.Data);
        InputBox.Focus();
    }

    internal void AddAttachments(IEnumerable<string> paths)
    {
        if (!CanEditAttachments) return;
        string? error = null;
        foreach (var path in paths)
        {
            if (!AddAttachment(path, Path.GetFileName(path), temporary: false, out var failure))
                error ??= failure;
        }
        ShowNotice(error);
        UpdateActions();
    }

    private bool AddAttachment(string path, string name, bool temporary, out string? error)
    {
        error = null;
        if (_draft.Attachments.Any(attachment => attachment.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            return true;
        var local = _client?.SupportsFiles == true;
        if (!local && (!RoomAttachment.IsSupportedImage(path) || _draft.Attachments.Count > 0))
            error = "此共享服务每条消息只支持一张图片。本机房间支持多文件。";
        else if (_draft.Attachments.Count >= MaximumAttachments)
            error = "每条消息最多附加 8 个文件。";
        else
        {
            try
            {
                var size = new FileInfo(path).Length;
                if (size > RoomChatClient.MaxAttachmentBytes || (!local && size == 0))
                    error = $"{name} 无法添加。单个文件上限为 12 MB。";
                else if (_draft.Attachments.Sum(attachment => attachment.Size) + size > MaximumAttachmentBatchBytes)
                    error = "每条消息的附件总大小上限为 32 MB。";
                else
                {
                    _draft.Attachments.Add(new DraftAttachment(path, name, size, temporary));
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                error = $"无法读取 {name}。请添加可访问的文件。";
            }
        }
        return false;
    }

    private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditAttachments || sender is not FrameworkElement { DataContext: DraftAttachment attachment }) return;
        if (_draft.Attachments.Remove(attachment))
            DiscardDraftAttachment(attachment, _client?.SupportsFiles == true, sent: false);
        ShowNotice();
        UpdateActions();
    }

    private void ClearDraftAttachments(Draft draft, bool local, bool sent)
    {
        foreach (var attachment in draft.Attachments) DiscardDraftAttachment(attachment, local, sent);
        draft.Attachments.Clear();
    }

    private void DiscardDraftAttachment(DraftAttachment attachment, bool local, bool sent)
    {
        if (local && !sent && attachment.Uploaded is { } uploaded) _localRooms.DiscardAttachment(uploaded.Location);
        if (attachment.Temporary) DeleteClipboardFile(attachment.Path);
    }

    private static void DeleteClipboardFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async void SaveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RoomAttachment attachment } || _client is not LocalChatRoom) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = attachment.Name,
            Title = "另存附件",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var source = _localRooms.AttachmentPath(attachment.Location);
            await Task.Run(() => File.Copy(source, dialog.FileName, overwrite: true));
            if (!_closed) ShowNotice($"已保存 {attachment.Name}。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_closed) ShowNotice($"无法保存 {attachment.Name}，请检查来源和目标位置。");
        }
    }

    internal sealed class DraftAttachment(string path, string name, long size, bool temporary)
    {
        public string Path { get; } = path;
        public string Name { get; } = name;
        public long Size { get; } = size;
        public bool Temporary { get; } = temporary;
        public RoomAttachment? Uploaded { get; set; }
    }
}
