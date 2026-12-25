using Microsoft.Agents.AI.Compaction;

#pragma warning disable MAAI001 // Compaction系API为[Experimental](AgentsAIExperiments)：与LlmProviderRegistry同口径处理，行为由Tests/AI/SessionCompactionTest.cs钉住

namespace AppBoxDesign.AI;

/// <summary>
/// 专家Agent会话膨胀治理：上下文压缩提供者(CompactionProvider，in-run压缩——仅压缩后的消息转发给模型)的工厂。
/// 挂载必须走builder级(chatClient.AsBuilder().UseAIContextProviders(...)，包裹内层chat client、每次内层调用前执行)：
/// agent级ChatClientAgentOptions.AIContextProviders每次RunAsync仅执行一次(工具循环开始前)，管不住运行内工具循环的增长。
/// 某次请求超出System.ClientModel网络超时且重试全败后整步异常转入待人工(Recovery)。
/// NetworkTimeout放宽只买余量，本管线治本——按温和到剧烈排序：
/// 1)ToolResult折叠：消息数越阈后把旧工具调用组折叠为[Tool Calls]摘要消息
/// (去除整体写回的大头参数、保留工具名与结果记录；硬地板不动最近16组)；
/// 2)Truncation兜底：令牌数超预算后移除最旧非系统组(硬地板保留最近12组；
/// 极端情况下最旧步骤指令可能丢失，恢复路径会经BuildStepPrompt重发步骤提示词，无损任务语义)。
/// 提供者状态按会话存入StateBag(键=PipelineCompactionStrategy)；新增条目不干扰SessionReplay解析(L0已钉)。
/// 仅压缩转发列表，不改写InMemoryChatHistoryProvider的存档历史——LLM日志仍见全量过程。
/// </summary>
internal static class ExpertCompaction
{
    /// <summary>ToolResult折叠触发阈值：纳入消息数超过该值开始折叠旧工具调用组(生产值，L0钉死)</summary>
    internal const int ToolResultTriggerMessages = 24;

    /// <summary>ToolResult硬地板：最近16个非系统组绝不触碰(SDK默认值，显式钉住)</summary>
    internal const int ToolResultMinimumPreservedGroups = 16;

    /// <summary>Truncation兜底触发阈值：纳入令牌数(SDK内部tokenizer计)超过该预算开始移除最旧非系统组</summary>
    internal const int TruncationTokenBudget = 96_000;

    /// <summary>Truncation硬地板：保留最近12个非系统组(SDK默认32对典型步骤会话过大而永不触发，显式收窄)</summary>
    internal const int TruncationMinimumPreservedGroups = 12;

    /// <summary>构建生产压缩管线(ToolResult折叠在前、Truncation兜底在后)</summary>
    internal static PipelineCompactionStrategy CreatePipeline() => new(new CompactionStrategy[]
    {
        new ToolResultCompactionStrategy(
            CompactionTriggers.MessagesExceed(ToolResultTriggerMessages),
            ToolResultMinimumPreservedGroups),
        new TruncationCompactionStrategy(
            CompactionTriggers.TokensExceed(TruncationTokenBudget),
            TruncationMinimumPreservedGroups),
    });

    /// <summary>构建会话压缩提供者(经builder级UseAIContextProviders挂载——见类 remarks；状态按键存会话StateBag)</summary>
    internal static CompactionProvider CreateProvider() => new(CreatePipeline());
}

#pragma warning restore MAAI001