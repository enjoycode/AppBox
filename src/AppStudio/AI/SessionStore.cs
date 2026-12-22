using System.Diagnostics;
using System.Globalization;
using System.Text;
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
                result.Add(new ArchivedSession(Path.GetFileName(path), at));
            }
        }
        catch (IOException)
        {
            return [];
        }
        return [.. result.OrderByDescending(a => a.ArchivedAt).ThenByDescending(a => a.FileName, StringComparer.Ordinal)];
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

/// <summary>归档会话条目：文件名(sessions目录内)与归档时间(ArchiveSession命名约定解析)</summary>
internal sealed record ArchivedSession(string FileName, DateTime ArchivedAt);