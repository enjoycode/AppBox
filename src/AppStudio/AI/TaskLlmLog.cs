using System.Text;
using System.Text.Json;

namespace AppBoxDesign.AI;

/// <summary>
/// 任务LLM日志格式化器：把任务的编排主会话与步骤会话(MAF会话存档，SessionStore.ReadHistory只读)
/// 拼为Markdown日志文档，供任务详情对话框二级查看(TaskKanBanView.ShowLlmLog)。
/// 无存档或空历史的会话整章跳过(如待人工卡尚未执行的步骤)；
/// 单条工具调用参数/工具结果超MaxEntryChars截断，防write_doc调用参数(整篇文档)撑爆日志文档。
/// </summary>
internal static class TaskLlmLog
{
    /// <summary>单条工具调用参数/工具结果的截断阈值(字符)</summary>
    internal const int MaxEntryChars = 2000;

    /// <summary>
    /// 生成日志文档：头部(任务/状态/尝试)→编排会话→Plan顺序的步骤会话。
    /// formatRefs归一LLM文本中的裸应用ID(宿主传TaskKanBanView.FormatAppRefs)；sessions为null(存储不可用)仅出头部注记。
    /// </summary>
    internal static string Build(AITask task, SessionStore? sessions, Func<string, string>? formatRefs = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 任务LLM日志");
        sb.AppendLine();
        sb.AppendLine($"- 任务：#{task.Id} {task.Title}");
        sb.AppendLine($"- 状态：{Cn(task.Status)}  尝试：{task.Attempt}/{task.MaxAttempt}");
        sb.AppendLine();
        if (sessions is null)
        {
            sb.AppendLine("(会话存储不可用)");
            return sb.ToString();
        }

        AppendSession(sb, sessions, AITask.MakeSessionId(task.Id), "编排会话(编排专家：规划与收尾)", formatRefs);
        if (task.Plan is { Count: > 0 } plan)
            foreach (var step in plan)
                AppendSession(sb, sessions, AITask.MakeStepSessionId(task.Id, step.Index),
                    $"步骤 {step.Index + 1}/{plan.Count}｜{step.TargetType}｜{string.Join("、", step.TargetModels)}｜{Cn(step.Status)}",
                    formatRefs);
        return sb.ToString();
    }

    /// <summary>追加单个会话章节：includeToolResults解析(日志场景需要工具结果)，无条目整章跳过</summary>
    private static void AppendSession(StringBuilder sb, SessionStore sessions, string sessionId, string title,
        Func<string, string>? formatRefs)
    {
        var entries = SessionReplay.ParseHistory(sessions.ReadHistory(sessionId), includeToolResults: true);
        if (entries.Count == 0)
            return;
        sb.Append("## ").Append(title).AppendLine();
        sb.AppendLine();
        foreach (var entry in entries)
        {
            switch (entry)
            {
                case ReplayUser user:
                    sb.AppendLine("**用户**").AppendLine();
                    sb.AppendLine(Normalize(user.Text, formatRefs)).AppendLine();
                    break;
                case ReplayAiText { Thinking: true } thinking:
                    sb.AppendLine("**AI思考**").AppendLine();
                    sb.AppendLine(Quote(Normalize(thinking.Text, formatRefs))).AppendLine();
                    break;
                case ReplayAiText text:
                    sb.AppendLine("**AI**").AppendLine();
                    sb.AppendLine(Normalize(text.Text, formatRefs)).AppendLine();
                    break;
                case ReplayAiFunctionCall call:
                    AppendPayload(sb, $"工具调用 `{call.Name}`", SerializeArguments(call.Arguments));
                    break;
                case ReplayToolResult result:
                    AppendPayload(sb, "工具结果", result.Text);
                    break;
            }
        }
    }

    /// <summary>工具参数/结果：代码块呈现＋超长截断标注(内容含三反引号时fence扩为四反引号防提前闭合)</summary>
    private static void AppendPayload(StringBuilder sb, string label, string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            sb.AppendLine($"**{label}**(空)").AppendLine();
            return;
        }

        var truncated = payload.Length > MaxEntryChars;
        var fence = payload.Contains("```", StringComparison.Ordinal) ? "````" : "```";
        sb.AppendLine(truncated
            ? $"**{label}**(已截断，共 {payload.Length} 字符)"
            : $"**{label}**").AppendLine();
        sb.AppendLine(fence).AppendLine(truncated ? payload[..MaxEntryChars] : payload).AppendLine(fence).AppendLine();
    }

    //与TaskKanBanView.Cn(AITaskStatus)同映射(枚举冻结扩展只加值，默认分支兜底)
    private static string Cn(AITaskStatus status) => status switch
    {
        AITaskStatus.Todo => "待办",
        AITaskStatus.Doing => "进行中",
        AITaskStatus.WaitingForHuman => "待人工",
        AITaskStatus.Done => "已完成",
        _ => "失败",
    };

    private static string Normalize(string text, Func<string, string>? formatRefs) =>
        formatRefs?.Invoke(text) ?? text;

    /// <summary>思考内容以blockquote与正文区分(逐行加前缀)</summary>
    private static string Quote(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
            lines[i] = "> " + lines[i];
        return string.Join("\n", lines);
    }

    private static string? SerializeArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return null;
        try
        {
            return JsonSerializer.Serialize(arguments);
        }
        catch (JsonException)
        {
            return "(参数序列化失败)";
        }
    }
}