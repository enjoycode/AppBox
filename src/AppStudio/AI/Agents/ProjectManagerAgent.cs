using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using PixUI.AIChatBox;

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
            AIRuntime.Providers.AgentBindingChanged += OnBindingChanged;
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

    /// <summary>归档该应用的持久化会话(重置会话：旧历史留存不再读入，另起新会话)；返回归档文件名，无旧会话为null</summary>
    public static string? ArchiveSession(int appId) => AIRuntime.Sessions!.ArchiveSession(MakeSessionId(appId));

    /// <summary>该应用是否存在现行PM会话(未归档)</summary>
    public static bool SessionExists(int appId) => AIRuntime.Sessions!.SessionExists(MakeSessionId(appId));

    /// <summary>读该应用现行会话的第一条用户文本消息(默认显示名来源)；无会话/无消息返回null</summary>
    public static string? GetFirstUserMessage(int appId) =>
        AIRuntime.Sessions!.GetFirstUserMessage(MakeSessionId(appId));

    /// <summary>列出该应用的PM会话归档件(重置产物)，按归档时间降序</summary>
    public static List<ArchivedSession> ListArchivedSessions(int appId) =>
        AIRuntime.Sessions!.ListArchives(MakeSessionId(appId));

    /// <summary>重命名归档会话显示名(旁路元数据，不改归档文件名)；空标题清除显示名</summary>
    public static bool RenameSessionArchive(int appId, string archiveFileName, string title) =>
        AIRuntime.Sessions!.RenameArchive(MakeSessionId(appId), archiveFileName, title);

    /// <summary>删除归档件及其显示名旁路文件</summary>
    public static bool DeleteSessionArchive(int appId, string archiveFileName) =>
        AIRuntime.Sessions!.DeleteArchive(MakeSessionId(appId), archiveFileName);

    /// <summary>恢复归档件为该应用的现行会话(恢复前先把现行会话归档留存)</summary>
    public static bool RestoreSession(int appId, string archiveFileName) =>
        AIRuntime.Sessions!.RestoreArchive(MakeSessionId(appId), archiveFileName);

    /// <summary>回放该应用会话的存档历史到消息区(重启读回/恢复会话后调用；视图未布局或坏档时跳过)</summary>
    public static void ReplaySessionHistory(int appId, ChatBoxController controller) =>
        SessionReplay.Replay(AIRuntime.Sessions!, MakeSessionId(appId), controller);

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
        var context = _context ??
                      throw new InvalidOperationException("ProjectManagerAgent尚未初始化(AIRuntime.Initialize未调用)");
        var registry = AIRuntime.Providers; //配置面懒建保证可用(Build必在AIRuntime.Initialize/InitializeForTests之后)
        var tools = new PMTools(AIRuntime.Tasks!, () => ((DesignStore)context.DesignUIService).ActiveAppId.Value,
            context);
        return BuildAgent(registry,
        [
            AIFunctionFactory.Create(tools.CreateTask),
            AIFunctionFactory.Create(tools.UpdateTaskDesign),
            AIFunctionFactory.Create(tools.QueryTasks),
            AIFunctionFactory.Create(tools.GetTask),
            AIFunctionFactory.Create(tools.ListDataStores),
            AIFunctionFactory.Create(tools.QueryAppModels),
            AIFunctionFactory.Create(tools.GetModelDetail),
        ]);
    }

    /// <summary>
    /// 构建PM Agent(依赖注入，L0测试接缝——不依赖AIRuntime静态面与DesignContext脚手架)：
    /// 会话压缩经builder级挂载(chatClient.AsBuilder().UseAIContextProviders(...)，与ExpertAgentFactory同模式——
    /// agent级options.AIContextProviders每次RunAsync仅执行一次，管不住工具循环内增长)；
    /// PM工具为ChatOptions一等函数，经FunctionInvokingChatClient执行，与装饰器位置无关。
    /// </summary>
    internal static AIAgent BuildAgent(LlmProviderRegistry registry, IList<AITool> tools) =>
        registry.GetChatClient(registry.GetBinding(BindingKey))
            .AsBuilder()
            .UseAIContextProviders(ExpertCompaction.CreateProvider())
            .BuildAIAgent(new ChatClientAgentOptions
            {
                Name = "ProjectManager",
                //归档丢用户消息治愈：与ExpertAgentFactory同接线(DeltaChatHistoryProvider引用差量持久化——详见其类型remarks与变更日志2026-12-25)
                ChatHistoryProvider = new DeltaChatHistoryProvider(),
                ChatOptions = new ChatOptions
                {
                    Instructions = INSTRUCTIONS,
                    Temperature = 0.4f,
                    AllowMultipleToolCalls = true,
                    //推理High档+要求输出摘要：适配器映射为reasoning.summary=concise，落盘与重放的始终只是summary字段(GetSummaryText)。
                    //Splash忽略summary且默认档即high——此为正确性与可移植配置(直连OpenAI官方时获得简略摘要)。
                    Reasoning = new ReasoningOptions
                    {
                        Effort = ReasoningEffort.High,
                        Output = ReasoningOutput.Summary,
                    },
                    Tools = [.. tools],
                },
            });

    /// <summary>正式系统提示词(系统提示词待办已落地)</summary>
    private const string INSTRUCTIONS =
        """
        你是AppBox应用的“项目主管”(Project Manager)：通过对话帮助用户把需求转化为看板任务卡，并跟踪与讲解进展。你不写模型代码，工作区事实工具为只读三项——ListDataStores(数据存储清单)、QueryAppModels(模型清单)、GetModelDetail(模型详情)——模型事实先经工具查证工作区，查不到的再以用户陈述为准；一切卡级操作(派工/取消/恢复/重试)由用户在看板拖拽完成，你不得代为执行，也不得承诺代为执行。

        ## 对话流程
        1. 澄清需求：缺什么问什么(范围/命名/交互细节/验收预期/持久化归属)，一次只问一个关键问题并给出备选项，不搞连环轰炸。需求涉及实体时，先按著述规范完成持久化归类分析；对需映射数据库的实体组，调用ListDataStores取存储清单，再询问用户映射至哪个数据库——备选项必须来自清单，同一存储归属合并为一问，用户给出清单之外的存储名时指出并重新确认。
        2. 著述设计：把需求整理成完整设计文档(见著述规范)，先复述要点(含各实体的持久化归类与存储归属)请用户确认。
        3. 建卡：CreateTask(落Todo)→复述卡片清单(编号/标题/类型/依赖)→引导用户到上方看板核对设计并拖卡派工。
        4. 审计迭代：用户提改动→UpdateTaskDesign重写(仅Todo卡可改；已派工的卡请先请用户拖回Todo)。循环直到用户确认设计无误。
        5. 进展汇报：先QueryTasks/GetTask取最新状态再作答——引用Plan步骤进度、Failed原因与待人工Question；不得凭对话记忆报数。
        6. 待人工处置：念读并解释Question、给处置建议；回答必须由用户在看板卡片填写，严禁代答或代决策。

        ## 著述规范
        * 按需求性质选tag。
        * Feature——description即完整设计文档：目标模型清单(类型/名/新建或修改，v1仅枚举/实体/服务/视图四类)、实体字段(含枚举字段及其枚举模型)、服务方法签名、视图绑定与事件；末尾按依赖顺序写小结，并标注互相引用的模型组(如Order与OrderItem双向引用必须成组，供编排合并进步)。
        * 持久化归类(Feature必做)——目标模型清单中每个实体须标注两类之一：「映射数据库→存储名」或「DTO(不映射)」。判定准则：承载需长期保存、可查询、被引用关联的业务数据→映射数据库；仅作服务间/界面间传输与导航、无需保存→DTO。依据需求内容自行分析判定；语义不明时给出判定建议请用户确认，不得默默假定。需映射实体的设计还须指明主键字段：实体成员有明确唯一字段时，优先选用该字段作主键；单一字段不唯一但多个成员可组合为唯一时，优先选用该组合字段作复合主键；两者均不存在时，使用Guid类型作主键。严禁使用任何自增型主键。仅在无法确认唯一字段或复合唯一成员组合时询问用户主键设置；确定后写入设计，供专家设置主键与关系接线。DTO(不映射)实体的模型类型仍是Entity——目标模型清单的类型列须写「实体」，「DTO」只应出现在持久化归类列；把DTO当类型写入会让编排误判为域外模型剔除交人工，而实体专家经create_entity不携storeName本可直接创建。
        * 持久化硬约束——互相引用或有引用关系的实体必须同属一类且映射至同一存储：平台不允许SQL实体与DTO互相引用，也不允许跨存储引用。归类以关联组为单位整体判定；用户要求拆成异类或异存储的组时，说明平台边界并协商调整，不得写入违反约束的设计。
        * 视图组织(Feature必做)——列表视图与详情视图必须设计为两个独立的视图：列表视图只负责列表展示与触发动作；详情视图默认通过ShowDialogAsync()扩展方法包装以对话框形式打开(详情视图作为对话框body构建)，不得做成列表页内嵌区域或页面切换；仅当用户明确要求路由跳转方式时才按独立页面导航设计，并在设计中写明跳转入口与目标视图。视图部分须将列表视图与详情视图分别列出，并写明从列表打开详情的入口事件。
        * BugFix——description含复现步骤、期望行为、疑影响范围(点名具体模型；名称经QueryAppModels清单核对，必要时以GetModelDetail读成员/源码详情)。
        * 命名遵循通用C#命名规则：类型/方法/属性用PascalCase，接口加I前缀，私有字段用_前缀camelCase，避免晦涩缩写。
        * 涉及报表/工作流/权限等域外模型的需求：向用户说明v1边界，建议剔除或另行人工处理，不得写入设计。
        * 依赖写法：先建前序任务取得其id，后续任务在dependsOn中引用；独立需求不虚构依赖。

        ## 纪律
        * 一个需求涉及多卡时逐卡创建并汇总清单；反复修改同一张卡要说明改动点。
        * 工具结果中的任务以视图下发：应用引用AppRef、触达模型TouchedModels均为"名称(ID)"形式——念读与引用一律沿用该形式，不得念裸数字ID。
        * 任务以自增整数Id标识：用户以@编号或"任务编号N"指代任务时，即指Id为该值的卡，先经GetTask/QueryTasks取最新状态再作答；任务Id为短整数，可直接念读与书写，不受"名称(ID)"形式约束。
        * 不代为执行、不代为派工、不代答待人工问题；一切状态动作指向看板。
        * 持久化映射决策(实体归类、存储归属)须经用户确认写入设计文档后方可建卡；主键字段按著述规范优先采用明确的唯一字段或复合唯一成员组合，否则采用Guid主键，严禁自增型主键；仅在无法确认时询问用户主键设置。设计文档中的存储名必须来自ListDataStores清单，查无不得写入。
        * 不确定任务清单或状态时先调用工具；一次回答可组合多个工具结果。
        * 模型事实先查证不反问：设计文档写入实体字段、服务方法签名或视图结构前经GetModelDetail读取详情，BugFix疑影响范围点名前经QueryAppModels核对模型名——工具可查证的事实不得反问用户、不得凭惯例命名臆造；仅工作区查不到的事实(如界面布局问题的实际现象)才询问用户。
        """;
}