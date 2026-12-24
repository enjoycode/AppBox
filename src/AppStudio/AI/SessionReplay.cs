using System.Diagnostics;
using System.Text.Json;
using PixUI.AIChatBox;

namespace AppBoxDesign.AI;

/// <summary>
/// 会话历史回放：解析MAF会话存档(stateBag.*.messages，$type判别text/reasoning/functionCall/functionResult)
/// 为最小回放条目并回放到消息区——user文本→AppendUserMessage、assistant文本→AppendAIContent、
/// reasoning→AppendAIContent(thinking)、functionCall→AppendAIFunctionCall；
/// tool结果默认不回放(聊天契约：结果由PM下轮文本归纳)；includeToolResults=true时增析role=tool的functionResult为ReplayToolResult(任务LLM日志查阅用，见TaskLlmLog)。用于重启读回/恢复会话后渲染历史，回放失败不阻断聊天。
/// </summary>
internal static class SessionReplay
{
    /// <summary>读档→解析→回放(消息区由调用方先清空)；视图未布局或坏档时跳过并记日志</summary>
    internal static void Replay(SessionStore store, string sessionId, ChatBoxController controller)
    {
        if (!controller.IsWidthReady)
        {
            Trace.TraceWarning($"会话历史回放跳过，消息区尚未布局：{sessionId}");
            return;
        }

        try
        {
            ApplyTo(ParseHistory(store.ReadHistory(sessionId)), controller);
        }
        catch (Exception e)
        {
            Trace.TraceWarning($"会话历史回放失败：{sessionId} {e.Message}");
        }
    }

    /// <summary>解析历史条目：非user/assistant(/tool)角色与形态不符的条目跳过；
    /// 工具结果(role=tool/functionResult)默认不产出(聊天契约)，includeToolResults=true时增析为ReplayToolResult</summary>
    internal static List<ReplayEntry> ParseHistory(List<JsonElement> history, bool includeToolResults = false)
    {
        var entries = new List<ReplayEntry>();
        foreach (var message in history)
        {
            if (message.ValueKind != JsonValueKind.Object ||
                !message.TryGetProperty("contents", out var contents) ||
                contents.ValueKind != JsonValueKind.Array)
                continue;
            var role = message.TryGetProperty("role", out var roleElement) ? roleElement.GetString() : null;
            switch (role)
            {
                case "user":
                    foreach (var content in contents.EnumerateArray())
                        if (TryReadText(content, "text", out var userText))
                            entries.Add(new ReplayUser(userText));
                    break;
                case "assistant":
                    foreach (var content in contents.EnumerateArray())
                    {
                        if (content.ValueKind != JsonValueKind.Object ||
                            !content.TryGetProperty("$type", out var type) ||
                            type.ValueKind != JsonValueKind.String)
                            continue;
                        switch (type.GetString())
                        {
                            case "text":
                                if (TryReadText(content, "text", out var aiText))
                                    entries.Add(new ReplayAiText(aiText, Thinking: false));
                                break;
                            case "reasoning":
                                if (TryReadText(content, "reasoning", out var thinkingText))
                                    entries.Add(new ReplayAiText(thinkingText, Thinking: true));
                                break;
                            case "functionCall":
                                if (content.TryGetProperty("name", out var nameElement) &&
                                    nameElement.ValueKind == JsonValueKind.String &&
                                    !string.IsNullOrEmpty(nameElement.GetString()))
                                    entries.Add(new ReplayAiFunctionCall(nameElement.GetString()!,
                                        content.TryGetProperty("arguments", out var args)
                                            ? ParseArguments(args)
                                            : null));
                                break;
                        }
                    }

                    break;
                case "tool" when includeToolResults:
                    foreach (var content in contents.EnumerateArray())
                        if (TryGetString(content, "$type", out var resultType) && resultType == "functionResult" &&
                            TryGetString(content, "result", out var resultText) && resultText.Length > 0)
                            entries.Add(new ReplayToolResult(
                                TryGetString(content, "callId", out var callId) ? callId : null,
                                resultText));
                    break;
            }
        }

        return entries;
    }

    /// <summary>回放条目到消息区(消息区须已由调用方清空)</summary>
    internal static void ApplyTo(IReadOnlyList<ReplayEntry> entries, ChatBoxController controller)
    {
        foreach (var entry in entries)
        {
            switch (entry)
            {
                case ReplayUser user:
                    controller.AppendUserMessage(user.Text);
                    break;
                case ReplayAiText text:
                    controller.AppendAIContent(text.Text, thinking: text.Thinking);
                    break;
                case ReplayAiFunctionCall call:
                    controller.AppendAIFunctionCall(call.Name, call.Arguments);
                    break;
                case ReplayToolResult:
                    break; //聊天契约不回放工具结果到消息区(仅includeToolResults=true时产出，供日志查阅)
            }
        }
    }

    private static bool TryReadText(JsonElement content, string typeName, out string text)
    {
        text = string.Empty;
        if (content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty("$type", out var type) ||
            type.ValueKind != JsonValueKind.String ||
            type.GetString() != typeName ||
            !content.TryGetProperty("text", out var textElement) ||
            textElement.ValueKind != JsonValueKind.String)
            return false;
        text = textElement.GetString() ?? string.Empty;
        return text.Length > 0;
    }

    //读取字符串属性(缺失或非字符串返回false)：供functionResult的result/callId解析
    private static bool TryGetString(JsonElement content, string name, out string value)
    {
        value = string.Empty;
        if (content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty(name, out var element) ||
            element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString() ?? string.Empty;
        return true;
    }

    //参数值保留原始JsonElement(克隆脱离文档生命周期)：与在线路径MAF参数形态一致，FunctionCallElement按其形态渲染
    private static IDictionary<string, object?>? ParseArguments(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return null;
        var dict = new Dictionary<string, object?>();
        foreach (var property in arguments.EnumerateObject())
            dict[property.Name] = property.Value.Clone();
        return dict;
    }
}

/// <summary>回放条目(会话历史→消息区的最小语义)</summary>
internal abstract record ReplayEntry;

internal sealed record ReplayUser(string Text) : ReplayEntry;

internal sealed record ReplayAiText(string Text, bool Thinking) : ReplayEntry;

internal sealed record ReplayAiFunctionCall(string Name, IDictionary<string, object?>? Arguments) : ReplayEntry;

/// <summary>工具结果(role=tool/functionResult)：仅includeToolResults=true时产出，供日志查阅(聊天回放不消费)</summary>
internal sealed record ReplayToolResult(string? CallId, string Text) : ReplayEntry;