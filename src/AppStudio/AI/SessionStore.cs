using System.Diagnostics;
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