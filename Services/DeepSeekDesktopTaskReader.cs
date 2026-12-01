using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIMaster.Models;

namespace AIMaster.Services;

internal static class DeepSeekDesktopPaths
{
    /// <summary>Profile root of the DeepSeek Harness desktop app; overridable for tests.</summary>
    public static string GetHome()
    {
        var configured = Environment.GetEnvironmentVariable("DSH_DESKTOP_HOME");
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "@deepseek-ai", "dsh-desktop")
            : configured;
    }

    public static string GetLevelDbDirectory(string? home = null) =>
        Path.Combine(string.IsNullOrWhiteSpace(home) ? GetHome() : home, "Local Storage", "leveldb");
}

/// <summary>
/// Reads the tasks of the DeepSeek Harness desktop app from its two local, read-only stores. The
/// harness session-projection cache supplies the real task state (generated title, selected model,
/// open turn, pending questions, project and update time), while Chromium LocalStorage keeps the
/// session ids and the prompt text the user has typed but not yet sent. The cache wins when both
/// describe a conversation; LocalStorage still contributes conversations it has not checkpointed.
/// Only local files are read, with shared locks so a running app may keep writing; nothing is
/// written or started.
/// </summary>
internal sealed class DeepSeekDesktopTaskReader
{
    private const string ConversationKey = "dsh.conversation.session-";
    private const string QuestionKey = "dsh.user-questions.drafts.v1.session-";
    private const string CurrentSessionKey = "dsh.sessions.current";
    private static readonly Regex SessionIdPattern = new(
        @"session-([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>How long an unanswered question still counts as waiting. Drafts outlive the
    /// conversation when the desktop app closes mid-question, so an old record is treated as
    /// history rather than as a task the user is expected to answer.</summary>
    internal static readonly TimeSpan StaleQuestionWindow = TimeSpan.FromMinutes(30);

    private readonly string _levelDbDirectory;
    private readonly DeepSeekHarnessSessionReader _sessionReader;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _cacheWindow;
    private readonly object _sync = new();
    private List<AiThreadSummary>? _cached;
    private DateTimeOffset _cachedAt;

    public DeepSeekDesktopTaskReader(string? levelDbDirectory = null,
        Func<DateTimeOffset>? clock = null, TimeSpan? cacheWindow = null,
        string? sessionCacheDirectory = null)
    {
        _levelDbDirectory = levelDbDirectory ?? DeepSeekDesktopPaths.GetLevelDbDirectory();
        _sessionReader = new DeepSeekHarnessSessionReader(sessionCacheDirectory, clock, cacheWindow);
        _clock = clock ?? (() => DateTimeOffset.Now);
        _cacheWindow = cacheWindow ?? TimeSpan.FromSeconds(1);
    }

    public string LevelDbDirectory => _levelDbDirectory;

    public IReadOnlyList<AiThreadSummary> Read(int limit, CancellationToken cancellationToken = default)
    {
        var now = _clock();
        List<AiThreadSummary>? cached;
        lock (_sync)
        {
            cached = _cached is not null && now - _cachedAt < _cacheWindow ? _cached : null;
        }
        if (cached is not null) return Limit(cached, limit);

        // The harness projection cache is the accurate local task state (title, model, open turn,
        // pending questions); LocalStorage remains the fallback for conversations it has not
        // checkpointed yet and for the prompt text the user has not sent.
        var tasks = MergeTasks(BuildTasks(ReadEntries(cancellationToken), now),
            _sessionReader.Read(limit, cancellationToken));
        lock (_sync)
        {
            _cached = tasks;
            _cachedAt = now;
        }
        return Limit(tasks, limit);
    }

    /// <summary>The checkpointed session wins over its LocalStorage draft; the draft only fills
    /// text the checkpoint does not carry yet.</summary>
    private static List<AiThreadSummary> MergeTasks(List<AiThreadSummary> storedTasks,
        IReadOnlyList<AiThreadSummary> checkpointedTasks)
    {
        var merged = new Dictionary<string, AiThreadSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in storedTasks) merged[task.Id] = task;
        foreach (var task in checkpointedTasks)
        {
            if (!merged.TryGetValue(task.Id, out var stored))
            {
                merged[task.Id] = task;
                continue;
            }
            merged[task.Id] = new AiThreadSummary
            {
                Id = task.Id,
                Title = string.IsNullOrWhiteSpace(task.Title) ? stored.Title : task.Title,
                ConversationTitle = task.ConversationTitle ?? stored.ConversationTitle,
                LatestUserMessage = task.LatestUserMessage ?? stored.LatestUserMessage,
                Status = task.Status,
                Source = task.Source,
                ModelName = task.ModelName ?? stored.ModelName,
                ReasoningEffort = task.ReasoningEffort ?? stored.ReasoningEffort,
                RolloutPath = task.RolloutPath ?? stored.RolloutPath,
                ProjectPath = task.ProjectPath ?? stored.ProjectPath,
                OpenUri = task.OpenUri ?? stored.OpenUri,
                UpdatedAt = task.UpdatedAt ?? stored.UpdatedAt
            };
        }
        return AiManagerService.SortTasksByStatusAndTime(merged.Values).ToList();
    }

    private static IReadOnlyList<AiThreadSummary> Limit(List<AiThreadSummary> tasks, int limit) =>
        tasks.Count <= Math.Max(1, limit)
            ? tasks
            : tasks.Take(Math.Max(1, limit)).ToList();

    /// <summary>
    /// A conversation leaves two kinds of records: the prompt being typed, which resets whenever a
    /// message is sent, and the pending questions the app asks while it works. The last prompt
    /// before a reset is a completed message, so the first one names the conversation the way chat
    /// apps usually do and the last one is the latest thing the user sent.
    /// </summary>
    private static List<AiThreadSummary> BuildTasks(List<DesktopEntry> entries, DateTimeOffset now)
    {
        var sessions = new Dictionary<string, SessionBuilder>(StringComparer.OrdinalIgnoreCase);
        var sequence = 0;
        foreach (var entry in entries)
        {
            var builder = GetSession(sessions, entry.SessionId);
            sequence++;
            switch (entry.Kind)
            {
                case DesktopEntryKind.Prompt:
                    builder.AddPrompt(entry.Text, entry.Timestamp, sequence);
                    break;
                case DesktopEntryKind.Questions:
                    builder.AddQuestions(entry.Text, entry.Timestamp, sequence);
                    break;
            }
        }

        return AiManagerService.SortTasksByStatusAndTime(
                sessions.Values.Where(builder => builder.HasContent).Select(builder => builder.Build(now)))
            .ToList();

        static SessionBuilder GetSession(Dictionary<string, SessionBuilder> sessions, string id)
        {
            if (!sessions.TryGetValue(id, out var builder))
                sessions[id] = builder = new SessionBuilder(id);
            return builder;
        }
    }

    private List<DesktopEntry> ReadEntries(CancellationToken cancellationToken)
    {
        var result = new List<DesktopEntry>();
        if (!Directory.Exists(_levelDbDirectory)) return result;
        string[] files;
        try
        {
            files = Directory.GetFiles(_levelDbDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        // Compacted tables hold older writes and current logs newer ones; newest write wins.
        var ordered = files
            .Where(path => path.EndsWith(".ldb", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path.EndsWith(".ldb", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase);
        foreach (var path in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<LevelDbRecord> records;
            try
            {
                records = path.EndsWith(".ldb", StringComparison.OrdinalIgnoreCase)
                    ? LevelDbTableReader.Read(path, cancellationToken)
                    : LevelDbLogReader.Read(path, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var record in records)
            {
                if (TryDescribe(record.Key, record.Value, record.Timestamp) is { } entry)
                    result.Add(entry);
            }
        }
        return result;
    }

    /// <summary>Classifies one LevelDB record and decodes the parts this reader uses.</summary>
    internal static DesktopEntry? TryDescribe(string key, byte[] value, DateTimeOffset timestamp)
    {
        if (key.Contains(CurrentSessionKey, StringComparison.Ordinal))
        {
            var sessionId = ReadJsonString(value, "sessionId");
            return string.IsNullOrWhiteSpace(sessionId) ? null
                : new DesktopEntry(DesktopEntryKind.CurrentSession, sessionId.Trim(), null, timestamp);
        }

        if (TrySessionId(key, QuestionKey, out var questionSession))
            return new DesktopEntry(DesktopEntryKind.Questions, questionSession, DecodeValue(value), timestamp);

        if (TrySessionId(key, ConversationKey, out var conversationSession))
            return new DesktopEntry(DesktopEntryKind.Prompt, conversationSession, DecodeValue(value), timestamp);

        return null;
    }

    private static bool TrySessionId(string key, string prefix, out string sessionId)
    {
        sessionId = string.Empty;
        var index = key.IndexOf(prefix, StringComparison.Ordinal);
        if (index < 0) return false;
        var match = SessionIdPattern.Match(key, index);
        if (!match.Success) return false;
        sessionId = "session-" + match.Groups[1].Value;
        return true;
    }

    /// <summary>
    /// Chromium tags every LocalStorage value with its encoding: <c>0</c> for UTF-16LE and <c>1</c>
    /// for Latin-1, which is what JSON made only of ASCII characters uses. Ignoring that tag dropped
    /// every ASCII-only record: English prompts disappeared, and the empty
    /// <c>{"progressByRequest":{}}</c> write that clears an answered question was never seen, so a
    /// task could stay stuck on "waiting for input". Untagged values are still read by prefix probing.
    /// </summary>
    internal static string? DecodeValue(byte[] value)
    {
        if (value.Length == 0) return null;
        if (value[0] == 0 && value.Length % 2 == 1)
        {
            var text = Encoding.Unicode.GetString(value, 1, value.Length - 1);
            if (text.StartsWith('{') || text.StartsWith('[')) return text;
        }
        else if (value[0] == 1)
        {
            var latin1 = Encoding.Latin1.GetString(value, 1, value.Length - 1);
            if (latin1.StartsWith('{') || latin1.StartsWith('[')) return latin1;
            var utf8Tagged = Encoding.UTF8.GetString(value, 1, value.Length - 1);
            if (utf8Tagged.StartsWith('{') || utf8Tagged.StartsWith('[')) return utf8Tagged;
        }

        for (var start = 0; start <= 2 && start < value.Length; start++)
        {
            var text = Encoding.Unicode.GetString(value, start, value.Length - start);
            if (text.StartsWith('{') || text.StartsWith('[')) return text;
        }
        var utf8 = Encoding.UTF8.GetString(value);
        return utf8.StartsWith('{') || utf8.StartsWith('[') ? utf8 : null;
    }

    private static string? ReadJsonString(byte[] value, string property)
    {
        var text = DecodeValue(value);
        if (text is null) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(property, out var element) &&
                   element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal enum DesktopEntryKind
    {
        Prompt,
        Questions,
        CurrentSession
    }

    internal sealed record DesktopEntry(DesktopEntryKind Kind, string SessionId,
        string? Text, DateTimeOffset Timestamp);

    private sealed class SessionBuilder(string id)
    {
        private string? _openPrompt;
        private string? _firstPrompt;
        private string? _latestPrompt;
        private bool _questionsPending;
        private int _questionsAt = -1;
        private int _sentAt = -1;
        private DateTimeOffset _questionsAtUtc;
        private DateTimeOffset _updatedAt;

        public void AddPrompt(string? value, DateTimeOffset timestamp, int sequence)
        {
            if (timestamp > _updatedAt) _updatedAt = timestamp;
            var text = ReadPromptText(value);
            if (string.IsNullOrWhiteSpace(text))
            {
                // A reset closes the prompt that was being typed; that text is a sent message.
                if (_openPrompt is null) return;
                _firstPrompt ??= _openPrompt;
                _latestPrompt = _openPrompt;
                _openPrompt = null;
                _sentAt = sequence;
                return;
            }
            _openPrompt = text;
        }

        /// <summary>
        /// The record always repeats the question state, so the last write decides: an empty
        /// <c>progressByRequest</c> means the question was answered and must clear the state. Only
        /// latching a pending question kept finished conversations stuck on "waiting for input".
        /// </summary>
        public void AddQuestions(string? value, DateTimeOffset timestamp, int sequence)
        {
            if (timestamp > _updatedAt) _updatedAt = timestamp;
            if (value is null) return;
            try
            {
                using var document = JsonDocument.Parse(value);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return;
                if (!document.RootElement.TryGetProperty("progressByRequest", out var progress)) return;
                _questionsPending = progress.ValueKind == JsonValueKind.Object && progress.EnumerateObject().Any();
                if (_questionsPending)
                {
                    _questionsAt = sequence;
                    _questionsAtUtc = timestamp;
                }
            }
            catch (JsonException) { }
        }

        public bool HasContent => !string.IsNullOrWhiteSpace(_openPrompt) ||
                                  !string.IsNullOrWhiteSpace(_firstPrompt) ||
                                  !string.IsNullOrWhiteSpace(_latestPrompt);

        public AiThreadSummary Build(DateTimeOffset now)
        {
            if (_openPrompt is not null)
            {
                _firstPrompt ??= _openPrompt;
                _latestPrompt = _openPrompt;
            }
            // A question nobody answered while the app kept writing is a real wait. Once the
            // session has been silent for a long time the app was closed or the conversation moved
            // on, and the leftover draft would otherwise mark a finished task as waiting forever.
            var waiting = _questionsPending && _questionsAt > _sentAt &&
                          now - _questionsAtUtc <= StaleQuestionWindow;
            return new AiThreadSummary
            {
                Id = id,
                Title = TaskTitleFormatter.Clean(_firstPrompt) is { Length: > 0 } first ? first : "未命名任务",
                ConversationTitle = _firstPrompt,
                LatestUserMessage = _latestPrompt,
                Status = waiting ? "waitingOnUserInput" : "completed",
                Source = AiProviderModes.DeepSeek,
                // The app keeps its model choice in the cloud; nothing local names the model.
                OpenUri = "dsh://open",
                UpdatedAt = _updatedAt == default ? null : _updatedAt
            };
        }

        private static string? ReadPromptText(string? value)
        {
            if (value is null) return null;
            try
            {
                using var document = JsonDocument.Parse(value);
                return document.RootElement.ValueKind == JsonValueKind.Object &&
                       document.RootElement.TryGetProperty("draft", out var draft) &&
                       draft.ValueKind == JsonValueKind.Object &&
                       draft.TryGetProperty("text", out var text) &&
                       text.ValueKind == JsonValueKind.String
                    ? text.GetString()
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}

/// <summary>One key/value record read from a LevelDB store, with its estimated write time.</summary>
internal sealed record LevelDbRecord(string Key, byte[] Value, DateTimeOffset Timestamp);

/// <summary>
/// Reads LevelDB write-ahead logs (<c>*.log</c>): 32 KiB blocks of records carrying WriteBatch
/// payloads. A running app appends while this reader walks the file, so a truncated tail simply
/// ends the scan.
/// </summary>
internal static class LevelDbLogReader
{
    private const int BlockSize = 32 * 1024;
    private const int HeaderSize = 7;

    public static List<LevelDbRecord> Read(string path, CancellationToken cancellationToken = default)
    {
        var bytes = ReadShared(path);
        if (bytes is null) return new List<LevelDbRecord>();
        var created = File.GetCreationTimeUtc(path);
        var lastWrite = File.GetLastWriteTimeUtc(path);
        var span = lastWrite > created ? lastWrite - created : TimeSpan.Zero;
        var records = new List<LevelDbRecord>();

        var offset = 0;
        var fragment = new List<byte>();
        var assembling = false;
        while (offset < bytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blockRemaining = BlockSize - offset % BlockSize;
            if (blockRemaining < HeaderSize)
            {
                offset += blockRemaining;
                continue;
            }

            var length = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 4, 2));
            var type = bytes[offset + 6];
            offset += HeaderSize;
            if (length > bytes.Length - offset) break; // torn tail from a concurrent writer
            var data = bytes.AsSpan(offset, length).ToArray();
            offset += length;

            byte[] payload;
            switch (type)
            {
                case 1: // full record
                    if (assembling) { fragment.Clear(); assembling = false; }
                    payload = data;
                    break;
                case 2: // first fragment
                    fragment.Clear();
                    fragment.AddRange(data);
                    assembling = true;
                    continue;
                case 3: // middle fragment
                    if (!assembling) continue;
                    fragment.AddRange(data);
                    continue;
                case 4: // last fragment
                    if (!assembling) continue;
                    fragment.AddRange(data);
                    payload = fragment.ToArray();
                    fragment.Clear();
                    assembling = false;
                    break;
                default:
                    continue;
            }

            foreach (var record in ParseBatch(payload, TimestampAt(offset, bytes.Length, created, span)))
                records.Add(record);
        }
        return records;
    }

    /// <summary>The log is append-only, so a record's byte offset orders it between creation and the
    /// last write; interpolating between them is the best available estimate of when it was saved.</summary>
    private static DateTimeOffset TimestampAt(int endOffset, int length, DateTime created, TimeSpan span)
    {
        if (length <= 0 || span <= TimeSpan.Zero) return new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc));
        var fraction = Math.Clamp((double)endOffset / length, 0d, 1d);
        return new DateTimeOffset(created.AddTicks((long)(span.Ticks * fraction)));
    }

    /// <summary>Decodes a WriteBatch: an 8-byte sequence, a 4-byte count, then tagged key/value pairs.</summary>
    internal static List<LevelDbRecord> ParseBatch(byte[] payload, DateTimeOffset timestamp)
    {
        var records = new List<LevelDbRecord>();
        if (payload.Length < 12) return records;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8, 4));
        var position = 12;
        for (var index = 0; index < count && position < payload.Length; index++)
        {
            var tag = payload[position++];
            var key = ReadLengthPrefixed(payload, ref position);
            if (key is null) break;
            if (tag != 1) continue; // deletions carry no value
            var value = ReadLengthPrefixed(payload, ref position);
            if (value is null) break;
            records.Add(new LevelDbRecord(Encoding.UTF8.GetString(key), value, timestamp));
        }
        return records;
    }

    private static byte[]? ReadLengthPrefixed(byte[] payload, ref int position)
    {
        var length = 0;
        var shift = 0;
        while (position < payload.Length)
        {
            var next = payload[position++];
            length |= (next & 0x7f) << shift;
            if ((next & 0x80) == 0) break;
            shift += 7;
            if (shift > 28) return null;
        }
        if (length < 0 || length > payload.Length - position) return null;
        var value = payload.AsSpan(position, length).ToArray();
        position += length;
        return value;
    }

    private static byte[]? ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            var read = 0;
            while (read < bytes.Length)
            {
                var count = stream.Read(bytes, read, bytes.Length - read);
                if (count <= 0) break;
                read += count;
            }
            return read == bytes.Length ? bytes : bytes.AsSpan(0, read).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// Reads LevelDB table files (<c>*.ldb</c>): a footer pointing at an index block whose entries
/// point at data blocks of prefix-compressed key/value pairs, each optionally Snappy-compressed.
/// </summary>
internal static class LevelDbTableReader
{
    private const int FooterSize = 48;
    private const int BlockTrailerSize = 5;

    public static List<LevelDbRecord> Read(string path, CancellationToken cancellationToken = default)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[stream.Length];
            var read = 0;
            while (read < bytes.Length)
            {
                var count = stream.Read(bytes, read, bytes.Length - read);
                if (count <= 0) break;
                read += count;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new List<LevelDbRecord>();
        }
        if (bytes.Length < FooterSize) return new List<LevelDbRecord>();

        // Compaction rewrote these keys once, so every entry is as old as the table itself.
        var timestamp = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
        var footer = bytes.AsSpan(bytes.Length - FooterSize, FooterSize);
        // The footer ends with two handles: the metaindex block, then the index block.
        var metaIndexLength = ReadVarintLength(footer);
        var indexStart = metaIndexLength + (metaIndexLength < footer.Length
            ? ReadVarintLength(footer.Slice(metaIndexLength))
            : 0);
        if (indexStart <= 0 ||
            !TryReadHandle(footer.Slice(indexStart), out var indexOffset, out var indexSize))
            return new List<LevelDbRecord>();

        var index = ReadBlock(bytes, indexOffset, indexSize);
        if (index is null) return new List<LevelDbRecord>();

        var records = new List<LevelDbRecord>();
        foreach (var entry in index)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handle = entry.Value.AsSpan();
            if (!TryReadHandle(handle, out var blockOffset, out var blockSize)) continue;
            var block = ReadBlock(bytes, blockOffset, blockSize);
            if (block is null) continue;
            foreach (var pair in block)
                records.Add(new LevelDbRecord(pair.Key, pair.Value, timestamp));
        }
        return records;
    }

    /// <summary>Reads one block's trailer to learn its compression, then decodes its entries.</summary>
    private static List<KeyValuePair<string, byte[]>>? ReadBlock(byte[] bytes, int offset, int size)
    {
        if (offset < 0 || size < 0 || offset + size + BlockTrailerSize > bytes.Length) return null;
        var compression = bytes[offset + size];
        var contents = bytes.AsSpan(offset, size).ToArray();
        if (compression == 1)
        {
            try
            {
                contents = SnappyCodec.Decompress(contents);
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }
        else if (compression != 0)
        {
            return null;
        }
        return ParseBlock(contents);
    }

    /// <summary>Decodes a data block: shared-prefix entries, then the restart array footer.</summary>
    internal static List<KeyValuePair<string, byte[]>> ParseBlock(byte[] contents)
    {
        var entries = new List<KeyValuePair<string, byte[]>>();
        if (contents.Length < 4) return entries;
        var restarts = BinaryPrimitives.ReadInt32LittleEndian(contents.AsSpan(contents.Length - 4, 4));
        if (restarts < 0 || restarts > (contents.Length - 4) / 4) return entries;
        var end = contents.Length - 4 - restarts * 4;

        var position = 0;
        var previous = Array.Empty<byte>();
        while (position < end)
        {
            var shared = (int)ReadVarint(contents, ref position);
            var nonShared = (int)ReadVarint(contents, ref position);
            var valueLength = (int)ReadVarint(contents, ref position);
            if (shared < 0 || nonShared < 0 || valueLength < 0) break;
            if (position + nonShared + valueLength > end) break;

            var key = new byte[shared + nonShared];
            Array.Copy(previous, key, Math.Min(shared, previous.Length));
            Array.Copy(contents, position, key, shared, nonShared);
            position += nonShared;
            var value = contents.AsSpan(position, valueLength).ToArray();
            position += valueLength;
            previous = key;
            entries.Add(new KeyValuePair<string, byte[]>(Encoding.UTF8.GetString(key), value));
        }
        return entries;
    }

    /// <summary>BlockHandle: an offset and a size, both varints.</summary>
    private static bool TryReadHandle(ReadOnlySpan<byte> buffer, out int offset, out int size)
    {
        offset = 0;
        size = 0;
        var position = 0;
        var readOffset = ReadVarint(buffer, ref position);
        var readSize = ReadVarint(buffer, ref position);
        if (readOffset is < 0 or > int.MaxValue || readSize is < 0 or > int.MaxValue) return false;
        offset = (int)readOffset;
        size = (int)readSize;
        return true;
    }

    private static int ReadVarintLength(ReadOnlySpan<byte> buffer)
    {
        var position = 0;
        ReadVarint(buffer, ref position);
        return position;
    }

    private static long ReadVarint(ReadOnlySpan<byte> buffer, ref int position)
    {
        long result = 0;
        var shift = 0;
        while (position < buffer.Length)
        {
            var next = buffer[position++];
            result |= (long)(next & 0x7f) << shift;
            if ((next & 0x80) == 0) return result;
            shift += 7;
            if (shift > 63) return result;
        }
        return result;
    }
}

/// <summary>
/// Minimal decoder for the raw Snappy block format LevelDB uses: an uncompressed length followed by
/// literal runs and back-reference copies.
/// </summary>
internal static class SnappyCodec
{
    public static byte[] Decompress(byte[] input)
    {
        var position = 0;
        var expected = ReadVarint(input, ref position);
        if (expected is < 0 or > int.MaxValue) throw new InvalidDataException("Snappy length out of range.");
        var output = new byte[(int)expected];
        var written = 0;

        while (position < input.Length)
        {
            var tag = input[position++];
            switch (tag & 0x03)
            {
                case 0: // literal
                {
                    var length = tag >> 2;
                    if (length >= 60)
                    {
                        var extra = length - 59;
                        if (position + extra > input.Length) throw new InvalidDataException("Truncated literal length.");
                        length = 0;
                        for (var index = 0; index < extra; index++)
                            length |= input[position++] << (index * 8);
                    }
                    length++;
                    if (position + length > input.Length) throw new InvalidDataException("Truncated literal.");
                    if (written + length > output.Length) throw new InvalidDataException("Literal overruns output.");
                    Array.Copy(input, position, output, written, length);
                    position += length;
                    written += length;
                    break;
                }
                default: // back-reference copies
                {
                    int length;
                    int offset;
                    switch (tag & 0x03)
                    {
                        case 1:
                            length = 4 + ((tag >> 2) & 0x07);
                            if (position >= input.Length) throw new InvalidDataException("Truncated copy offset.");
                            offset = ((tag & 0xe0) << 3) | input[position++];
                            break;
                        case 2:
                            length = 1 + (tag >> 2);
                            if (position + 2 > input.Length) throw new InvalidDataException("Truncated copy offset.");
                            offset = input[position] | (input[position + 1] << 8);
                            position += 2;
                            break;
                        default:
                            length = 1 + (tag >> 2);
                            if (position + 4 > input.Length) throw new InvalidDataException("Truncated copy offset.");
                            offset = input[position] | (input[position + 1] << 8) |
                                     (input[position + 2] << 16) | (input[position + 3] << 24);
                            position += 4;
                            break;
                    }
                    if (offset <= 0 || offset > written) throw new InvalidDataException("Copy offset before output.");
                    if (written + length > output.Length) throw new InvalidDataException("Copy overruns output.");
                    for (var index = 0; index < length; index++)
                        output[written + index] = output[written + index - offset];
                    written += length;
                    break;
                }
            }
        }
        return written == output.Length ? output : output.AsSpan(0, written).ToArray();
    }

    private static int ReadVarint(byte[] input, ref int position)
    {
        int result = 0;
        var shift = 0;
        while (position < input.Length)
        {
            var next = input[position++];
            result |= (next & 0x7f) << shift;
            if ((next & 0x80) == 0) return result;
            shift += 7;
            if (shift > 28) throw new InvalidDataException("Snappy length varint is too long.");
        }
        throw new InvalidDataException("Truncated Snappy length.");
    }
}
