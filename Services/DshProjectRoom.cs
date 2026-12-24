using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIMaster.Services;

// The console owns these journals. The WPF store only imports messages, never session IDs or permissions.
internal sealed record DshProjectRoom(string Project, string Topic, string? Session, List<RoomMessage> Messages,
    long? DesktopCursor = null, string[]? PendingRequests = null, string? Status = null, string? DesktopTitle = null)
{
    internal static string Folder(string chatRoot) => Path.Combine(chatRoot, "dsh");
    internal string Key => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Project.ToUpperInvariant() + "\0" + Topic.ToUpperInvariant())));
    internal string Title => $"DSH · {new DirectoryInfo(Project).Name} · {Topic} · {Key[..6]}";
    internal long LastId => Messages.LastOrDefault()?.Id ?? 0;

    internal static DshProjectRoom Open(string root, string project, string topic)
    {
        if (!Path.IsPathFullyQualified(project) || !Directory.Exists(project))
            throw new IOException("请指定已存在的项目绝对路径。");
        project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
        topic = topic.Trim();
        if (topic.Length is < 1 or > 64 || topic.Any(char.IsControl))
            throw new IOException("任务名应为 1 至 64 个可打印字符。");
        var room = new DshProjectRoom(project, topic, null, []);
        var file = room.FilePath(root);
        return File.Exists(file) ? Read(file) : room;
    }

    internal string FilePath(string root) => Path.Combine(Folder(root), Key + ".json");

    internal static DshProjectRoom Read(string file)
    {
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var room = JsonSerializer.Deserialize<DshProjectRoom>(stream);
        if (room is not { Project.Length: > 0, Topic.Length: > 0, Messages: not null } ||
            !Path.IsPathFullyQualified(room.Project) || room.Key != Path.GetFileNameWithoutExtension(file) ||
            room.Messages.Any(m => m is null || m.Text is null || m.From is not ("Codex" or "DSH" or "AIMaster" or "用户")))
            throw new IOException("DSH 项目记录无效。");
        return room;
    }

    internal FileStream Lock(string root)
    {
        Directory.CreateDirectory(Folder(root));
        try { return File.Open(FilePath(root) + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
        {
            throw new IOException("这个项目的同名任务正在执行，请等待结果或指定其他任务名。", ex);
        }
    }

    internal async Task<FileStream> LockAsync(string root, CancellationToken ct)
    {
        // Progress notifications may trigger a control request while the same snapshot
        // is still being committed. Retry the lock only, never the actual operation.
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return Lock(root); }
            catch (IOException ex) when (attempt < 50 && ex.InnerException is IOException inner &&
                                          (inner.HResult & 0xffff) == 32)
            {
                await Task.Delay(75, ct);
            }
        }
    }

    internal void Save(string root)
    {
        var file = FilePath(root);
        using (var stream = File.Create(file + ".tmp")) JsonSerializer.Serialize(stream, this);
        File.Move(file + ".tmp", file, overwrite: true);
    }

    internal void Append(string from, string text, long? at = null)
    {
        Messages.Add(new RoomMessage(LastId + 1, from, text, [], at ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, null));
        if (Messages.Count > 500) Messages.RemoveRange(0, Messages.Count - 500);
    }

    internal async Task<string> AskAsync(string root, string message, bool write, string? deepSeekKey, string? goKey,
        CancellationToken ct, string? launcher = null)
    {
        if (string.IsNullOrWhiteSpace(message) || message.Length > 100000)
            throw new IOException("请提供 1 至 100000 个字符的任务。");
        using var gate = Lock(root);
        // Another process could have finished between the initial lookup and opening the lock.
        var current = Open(root, Project, Topic);
        var permission = write ? "项目可写" : "只读";
        current.Append("Codex", $"【{permission}】{message}");
        current.Save(root);
        try
        {
            var input = $"你在 AIMaster 与 Codex 协作。项目目录为 {Project}，本轮{permission}。仅处理以下任务，" +
                "不要转派给其他 AI。向 Codex 返回结果、验证情况或需要澄清的问题。\n\n" + message;
            var output = await DeepSeekHarnessRoomConnector.GenerateCoreAsync(Project, input, deepSeekKey, goKey, ct,
                launcher, current.Session, write, null, id =>
                {
                    current = current with { Session = id };
                    current.Save(root);
                });
            if (string.IsNullOrWhiteSpace(output.Reply))
                throw new IOException(DeepSeekHarnessRoomConnector.DescribeFailure(output.ErrorCode,
                    output.ExitCode, !string.IsNullOrWhiteSpace(goKey)));
            current = current with { Session = output.SessionId ?? current.Session };
            current.Append("DSH", output.Reply);
            return output.Reply;
        }
        catch (Exception ex)
        {
            current.Append("AIMaster", ex is OperationCanceledException ? "已取消。" : "本轮未取得回复，请检查 DSH 状态。");
            throw;
        }
        finally { current.Save(root); }
    }
}
