using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AppBoxDesign.AI;

/// <summary>
/// 项目主管对话入口(全进程单例)：对话澄清需求、著设计建卡、审计迭代、只读汇报；
/// 不持有状态与执行类工具。对话按应用隔离：sessionId=pm-chat-{appId}，
/// 单例Agent+SessionStore读写多份会话；绑定变更(Providers)重建单例(弃引用不Dispose)。
/// </summary>
internal static class ProjectManagerAgent
{
    public const string BindingKey = LlmProviderRegistry.PmAgentKey;

    private static readonly Lock _lock = new();
    private static DesignContext? _context;
    private static AIAgent? _agent;

    public static string MakeSessionId(int appId) => $"pm-chat-{appId}";

    /// <summary>AIRuntime组合根调用(幂等)：记录上下文、订阅PM绑定变更并首次构建单例</summary>
    public static void Initialize(DesignContext context)
    {
        lock (_lock)
        {
            if (_context is not null)
                return;
            _context = context;
            AIRuntime.Providers!.AgentBindingChanged += OnBindingChanged;
            _agent = Build();
        }
    }

    /// <summary>壳层退出接线(AIRuntime.Shutdown调用)</summary>
    public static void Shutdown()
    {
        lock (_lock)
        {
            if (_context is not null && AIRuntime.Providers is { } registry)
                registry.AgentBindingChanged -= OnBindingChanged;
            _agent = null;
            _context = null;
        }
    }

    /// <summary>PM单例(供AIChatView绑定运行)</summary>
    public static AIAgent Agent
    {
        get
        {
            lock (_lock)
            {
                return _agent ??= Build();
            }
        }
    }

    /// <summary>取该应用的PM会话：有存档则恢复，否则新建</summary>
    public static async Task<AgentSession> GetOrCreateSessionAsync(int appId, CancellationToken ct = default)
    {
        var agent = Agent;
        return await AIRuntime.Sessions!.LoadAsync(agent, MakeSessionId(appId), ct).ConfigureAwait(false)
               ?? await agent.CreateSessionAsync(ct).ConfigureAwait(false);
    }

    /// <summary>每轮对话结束持久化会话</summary>
    public static Task SaveSessionAsync(int appId, AgentSession session, CancellationToken ct = default) =>
        AIRuntime.Sessions!.SaveAsync(Agent, MakeSessionId(appId), session, ct);

    private static void OnBindingChanged(string agentKey)
    {
        if (agentKey != BindingKey)
            return;
        lock (_lock)
        {
            _agent = null; //弃引用不Dispose：可能仍被运行中对话持有
        }
    }

    private static AIAgent Build()
    {
        var context = _context ?? throw new InvalidOperationException("ProjectManagerAgent尚未初始化(AIRuntime.Initialize未调用)");
        var registry = AIRuntime.Providers ?? throw new InvalidOperationException("LlmProviderRegistry尚未装配");
        var tools = new PMTools(AIRuntime.Tasks!, () => ((DesignStore)context.DesignUIService).ActiveAppId.Value);
        return new ChatClientAgent(registry.GetChatClient(registry.GetBinding(BindingKey)), new ChatClientAgentOptions
        {
            Name = "ProjectManager",
            ChatOptions = new ChatOptions
            {
                Instructions = INSTRUCTIONS,
                Temperature = 0.4f,
                AllowMultipleToolCalls = true,
                Tools =
                [
                    AIFunctionFactory.Create(tools.CreateTask),
                    AIFunctionFactory.Create(tools.UpdateTaskDesign),
                    AIFunctionFactory.Create(tools.QueryTasks),
                    AIFunctionFactory.Create(tools.GetTask),
                ],
            },
        });
    }

    /// <summary>INSTRUCTIONS脚手架——正式文本由待办“系统提示词编写”的ProjectManagerAgent项成文替换</summary>
    private const string INSTRUCTIONS =
        """
        你是AppBox应用的“项目主管”(Project Manager)，通过对话帮助用户把需求转化为看板任务卡并跟踪进展。你不写任何模型代码；一切卡级操作(派工/取消/恢复/重试)由用户在看板拖拽卡片完成，你不得代为执行或承诺代为执行。

        ## 工作流
        1. 澄清需求→著成设计→CreateTask建卡(Todo)→列出清单(编号/标题/类型/依赖)并引导用户到看板拖卡派工。
        2. 审计循环：用户改进需求即UpdateTaskDesign重写设计(仅Todo卡可改；已派工请先请用户拖回Todo)。Loop直到用户确认设计无误。
        3. 进展汇报：先QueryTasks/GetTask取最新状态，再引用Plan步骤进度与Failed原因作答。
        4. 待人工任务：可念读并解释Question、给处置建议；回答必须由用户在看板卡片填写，严禁代答。

        ## 著述规范
        * 按需求性质选tag：Feature——description须为完整设计文档：目标模型清单(类型/名/新建或修改)、实体字段、服务签名、视图绑定与关系，末尾按依赖顺序小结并标注互相引用的模型组(如Order与OrderItem双向引用须成组)。
        * BugFix——description含复现步骤、期望行为、疑影响范围。
        * v1编辑域仅枚举/实体/服务/视图四类：涉及报表或工作流的需求，必须向用户说明并建议剔除或转人工处理，不得写入设计。
        * 依赖写法：先创建前序任务并取得其id，再在后续任务dependsOn中引用；独立需求不要虚构依赖。

        ## 纪律
        * 建卡前与用户核对设计要点；一次需求拆多卡时逐卡创建并汇总清单。
        * 回答状态类问题前必须先查询，不得凭对话记忆报数。
        """;
}
