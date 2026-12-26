using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Agents.AI;

namespace AppBoxDesign.AI;

/// <summary>
/// MAF会话持久化：用官方SerializeSessionAsync/DeserializeSessionAsync将AgentSession存为本地JSON
/// (sessions/{sessionId}.json)，实现重启/换提供者可读入。
/// 反序列化失败(格式演进等)时删除坏文件并返回null，由调用方按新会话重建，不使任务崩溃。
/// </summary>
internal sealed class SessionStore(string? directory = null)
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>归档显示名旁路文件排版选项：不转义中文，便于人工查看与排查</summary>
    private static readonly JsonSerializerOptions MetaWriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>归档会话显示名最大长度(字符)</summary>
    public const int MaxArchiveTitleLength = 80;

    private readonly string _directory = directory ?? DefaultDirectory;

    /// <summary>默认存储目录：%LocalAppData%\AppBox\AI\sessions</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppBox", "AI", "sessions");

    /// <summary>读文件并经agent.DeserializeSessionAsync恢复；文件不存在或坏文件返回null(坏文件已删除并记日志)</summary>
    public async Task<AgentSession?> LoadAsync(AIAgent agent, string sessionId, CancellationToken ct = default)
    {
        var path = GetPath(sessionId);
        if (!File.Exists(path))
            return null;
        try
        {
            var element = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)).RootElement
                .Clone();
            element = ClearLegacyConversationId(element);
            //序列化选项必须交给agent默认(多态契约)，仅文件落盘用本类排版选项
            return await agent.DeserializeSessionAsync(element, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            Trace.TraceWarning($"SessionStore: 会话[{sessionId}]反序列化失败，删除坏文件按新会话重建: {e.Message}");
            TryDelete(path);
            return null;
        }
    }

    /// <summary>
    /// 迁移清理：历史版本经AsIChatClient接入时，适配器把响应ID(resp_...)回显为ConversationId并随会话落盘，
    /// MAF据此判定"服务端管历史"——摘除本地历史提供者、每轮携带previous_response_id续链；
    /// 引擎侧响应存储一旦过期/淘汰/重启即永久404(previous_response_not_found)且会话无法自愈。
    /// 客户端已改store=false无状态模式(AsIChatClientWithStoredOutputDisabled，不再产生ConversationId、本地历史全量重放)，
    /// 故读入时将非conv_的历史ID置空以恢复本地历史；真实conv_会话ID(OpenAI Conversations)原样保留。
    /// ChatClientAgentSession.ConversationId的setter为internal，只能在反序列化前于JSON层清理。
    /// </summary>
    private static JsonElement ClearLegacyConversationId(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("conversationId", out var idProperty) ||
            idProperty.ValueKind != JsonValueKind.String)
        {
            return root;
        }

        var id = idProperty.GetString();
        if (string.IsNullOrWhiteSpace(id) || id.StartsWith("conv_", StringComparison.OrdinalIgnoreCase))
        {
            return root;
        }

        var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("conversationId"))
                {
                    writer.WriteNull(property.Name);
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    /// <summary>agent.SerializeSessionAsync(默认选项保多态契约) → JsonElement → 排版写文件(临时文件+原子替换)</summary>
    public async Task SaveAsync(AIAgent agent, string sessionId, AgentSession session, CancellationToken ct = default)
    {
        var element = await agent.SerializeSessionAsync(session, cancellationToken: ct).ConfigureAwait(false);
        Directory.CreateDirectory(_directory);
        var path = GetPath(sessionId);
        var tmpPath = path + ".tmp";
        await using (var stream = File.Create(tmpPath))
        {
            await JsonSerializer.SerializeAsync(stream, element, WriteOptions, ct).ConfigureAwait(false);
        }

        File.Move(tmpPath, path, true);
    }

    public Task DeleteAsync(string sessionId, CancellationToken ct = default)
    {
        TryDelete(GetPath(sessionId));
        return Task.CompletedTask;
    }

    /// <summary>现行会话文件是否存在(未归档形态)</summary>
    public bool SessionExists(string sessionId) => File.Exists(GetPath(sessionId));

    /// <summary>读会话的第一条非空用户文本消息(默认显示名来源，截断由调用方决定)；无会话/无消息返回null</summary>
    public string? GetFirstUserMessage(string sessionId) => ReadFirstUserMessage(GetPath(sessionId));

    /// <summary>
    /// 重命名归档会话的显示名：写入{archiveFileName}.meta旁路文件，不改归档件本身；
    /// 空标题删除旁路文件(列表回退时间戳)。归档件不存在/不属于该会话/写入失败返回false。
    /// </summary>
    public bool RenameArchive(string sessionId, string archiveFileName, string title)
    {
        if (!TryGetArchivePath(sessionId, archiveFileName, out var archivePath))
            return false;
        title = title.Trim();
        if (title.Length > MaxArchiveTitleLength)
            return false;
        var metaPath = GetMetaPath(archivePath);
        var tmpPath = metaPath + ".tmp";
        try
        {
            if (title.Length == 0)
            {
                if (File.Exists(metaPath))
                    File.Delete(metaPath);
                return true;
            }

            File.WriteAllText(tmpPath, JsonSerializer.Serialize(new { title }, MetaWriteOptions));
            File.Move(tmpPath, metaPath, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"SessionStore: 归档[{archiveFileName}]显示名写入失败: {e.Message}");
            TryDelete(tmpPath);
            return false;
        }
    }

    /// <summary>
    /// 删除归档件及其显示名旁路文件；归档件不存在或不属于该会话返回false。
    /// </summary>
    public bool DeleteArchive(string sessionId, string archiveFileName)
    {
        if (!TryGetArchivePath(sessionId, archiveFileName, out var archivePath))
            return false;
        try
        {
            File.Delete(archivePath);
            TryDelete(GetMetaPath(archivePath));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"SessionStore: 归档[{archiveFileName}]删除失败: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// 归档会话：重命名为{sessionId}-{时间戳}.json留存(重置会话用)，返回归档文件名；
    /// 源文件不存在或改名失败返回null(归档失败不影响主流程)。LoadAsync按精确sessionId查找，归档件不再被读入。
    /// </summary>
    public string? ArchiveSession(string sessionId)
    {
        var path = GetPath(sessionId);
        if (!File.Exists(path))
            return null;
        var baseName = Path.GetFileNameWithoutExtension(path);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var archivePath = Path.Combine(_directory, baseName + "-" + stamp + ".json");
        var seq = 1;
        while (File.Exists(archivePath)) //同秒重名避让
            archivePath = Path.Combine(_directory, baseName + "-" + stamp + "-" + seq++ + ".json");
        try
        {
            File.Move(path, archivePath);
            return Path.GetFileName(archivePath);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// 列出该会话的归档件({sessionId}-{时间戳}*.json)，按归档时间降序；目录读取失败返回空列表。
    /// 时间戳取自文件名(ArchiveSession约定)，解析失败回退文件修改时间。
    /// </summary>
    public List<ArchivedSession> ListArchives(string sessionId)
    {
        var result = new List<ArchivedSession>();
        var basePath = GetPath(sessionId);
        var directory = Path.GetDirectoryName(basePath)!;
        var baseName = Path.GetFileNameWithoutExtension(basePath);
        try
        {
            foreach (var path in Directory.GetFiles(directory, baseName + "-*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                var stampText = name[(baseName.Length + 1)..];
                var at = DateTime.TryParseExact(stampText.Length >= 15 ? stampText[..15] : stampText,
                    "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                    ? parsed
                    : File.GetLastWriteTime(path);
                var title = ReadArchiveTitle(path);
                var firstUserMessage = ReadFirstUserMessage(path);
                result.Add(new ArchivedSession(Path.GetFileName(path), at, title, firstUserMessage));
            }
        }
        catch (IOException)
        {
            return [];
        }
        return [.. result.OrderByDescending(a => a.ArchivedAt).ThenByDescending(a => a.FileName, StringComparer.Ordinal)];
    }

    /// <summary>读归档显示名旁路文件；缺失/坏JSON/结构不符返回null(列表回退时间戳)，不删除坏旁路文件</summary>
    private string? ReadArchiveTitle(string archivePath)
    {
        var metaPath = GetMetaPath(archivePath);
        try
        {
            if (!File.Exists(metaPath))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("title", out var titleProperty) ||
                titleProperty.ValueKind != JsonValueKind.String)
                return null;
            var title = titleProperty.GetString();
            return string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            Trace.TraceWarning($"SessionStore: 归档[{Path.GetFileName(archivePath)}]显示名旁路文件读取失败，回退时间戳: {e.Message}");
            return null;
        }
    }

    /// <summary>读存档中第一条非空用户文本消息；坏档/结构不符返回null，不删除文件</summary>
    private string? ReadFirstUserMessage(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!TryGetMessagesArray(doc.RootElement, out var messages))
                return null;
            foreach (var message in messages.EnumerateArray())
            {
                if (message.ValueKind != JsonValueKind.Object ||
                    !message.TryGetProperty("role", out var roleProperty) ||
                    roleProperty.ValueKind != JsonValueKind.String ||
                    roleProperty.GetString() != "user" ||
                    !message.TryGetProperty("contents", out var contents) ||
                    contents.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var content in contents.EnumerateArray())
                {
                    if (content.ValueKind != JsonValueKind.Object ||
                        !content.TryGetProperty("$type", out var typeProperty) ||
                        typeProperty.ValueKind != JsonValueKind.String ||
                        typeProperty.GetString() != "text" ||
                        !content.TryGetProperty("text", out var textProperty) ||
                        textProperty.ValueKind != JsonValueKind.String)
                        continue;
                    var text = textProperty.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                        return text.Trim();
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            Trace.TraceWarning($"SessionStore: 会话[{Path.GetFileName(path)}]首条用户消息读取失败: {e.Message}");
        }
        return null;
    }

    /// <summary>
    /// 恢复归档件为该会话的现行会话：先把现行会话(若存在)归档留存，再把归档件改回规范sessionId。
    /// 归档件名非法(含路径分隔符/非.json)、不存在或改名失败返回false。
    /// </summary>
    public bool RestoreArchive(string sessionId, string archiveFileName)
    {
        if (string.IsNullOrEmpty(archiveFileName) ||
            archiveFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !archiveFileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return false;
        var archivePath = Path.Combine(_directory, archiveFileName);
        if (!File.Exists(archivePath))
            return false;
        try
        {
            if (File.Exists(GetPath(sessionId)))
                ArchiveSession(sessionId); //恢复前把现行会话归档留存，防丢
            File.Move(archivePath, GetPath(sessionId));
            TryDelete(GetMetaPath(archivePath)); //归档已恢复，显示名旁路文件不再属于任何归档件
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// 读会话存档并提取聊天历史条目(stateBag.*.messages，MAF官方序列化形态)；只读不回写：
    /// 文件不存在、坏JSON或结构不符均返回空列表(与LoadAsync不同，不删除坏文件——回放不自愈)。
    /// </summary>
    public List<JsonElement> ReadHistory(string sessionId)
    {
        var result = new List<JsonElement>();
        var path = GetPath(sessionId);
        if (!File.Exists(path))
            return result;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (TryGetMessagesArray(doc.RootElement, out var messages))
                result.AddRange(messages.EnumerateArray().Select(e => e.Clone())); //克隆脱离doc生命周期
        }
        catch (JsonException)
        {
            //坏档不回放不删除(留待LoadAsync读取时自愈)
        }
        return result;
    }

    //stateBag的提供者键名可能演进(现为InMemoryChatHistoryProvider)，取第一个含messages数组的提供者对象
    private static bool TryGetMessagesArray(JsonElement root, out JsonElement messages)
    {
        messages = default;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("stateBag", out var stateBag) ||
            stateBag.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var provider in stateBag.EnumerateObject())
        {
            if (provider.Value.ValueKind == JsonValueKind.Object &&
                provider.Value.TryGetProperty("messages", out var candidate) &&
                candidate.ValueKind == JsonValueKind.Array)
            {
                messages = candidate;
                return true;
            }
        }
        return false;
    }

    private string GetPath(string sessionId)
    {
        //会话id约定为task-{guid}、task-{guid}-s{index}、pm-chat-{appId}；防御性替换非法文件名字符
        var invalid = Path.GetInvalidFileNameChars();
        var safe = string.Concat(sessionId.Select(c => invalid.Contains(c) ? "_" : c.ToString()));
        return Path.Combine(_directory, safe + ".json");
    }

    /// <summary>解析并校验归档件路径：必须位于sessions目录、以{sessionId}-开头且文件存在</summary>
    private bool TryGetArchivePath(string sessionId, string archiveFileName, out string path)
    {
        path = "";
        if (string.IsNullOrEmpty(archiveFileName) ||
            archiveFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !archiveFileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return false;
        var basePath = GetPath(sessionId);
        var candidate = Path.GetFullPath(Path.Combine(_directory, archiveFileName));
        var directory = Path.GetFullPath(Path.GetDirectoryName(basePath)!);
        if (!candidate.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return false;
        var baseName = Path.GetFileNameWithoutExtension(basePath);
        if (!Path.GetFileNameWithoutExtension(candidate).StartsWith(baseName + "-", StringComparison.Ordinal))
            return false;
        if (!File.Exists(candidate))
            return false;
        path = candidate;
        return true;
    }

    private static string GetMetaPath(string archivePath) => archivePath + ".meta";

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            //删除失败不影响主流程
        }
    }
}

/// <summary>归档会话条目：文件名(sessions目录内)、归档时间(ArchiveSession命名约定解析)、可选显示名(旁路.meta)与首条用户消息(默认显示名来源)</summary>
internal sealed record ArchivedSession(string FileName, DateTime ArchivedAt, string? Title = null,
    string? FirstUserMessage = null);