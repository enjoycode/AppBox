using AppBoxCore;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AppBoxDesign.AI;

/// <summary>专家类别：Orchestrator编排专家 + 各模型类型对口专家 + General兜底</summary>
internal enum ExpertKind
{
    Orchestrator,
    Entity,
    Service,
    View,
    Workflow,
    General,
}

/// <summary>
/// 按目标模型类型构建对口专家AIAgent：每类ExpertKind单例(同一实例服务多任务会话)，
/// 构造时按注册表绑定注入IChatClient；改绑定经AgentBindingChanged弃缓存重建
/// (旧实例仅弃引用不Dispose，可能仍被运行中任务持有)。不存在按任务或按轮指定提供者。
/// TODO(技能库)：AgentSkillsProvider按挂载矩阵接入后在<see cref="BuildTools"/>处挂能力脚本包，当前为空工具。
/// TODO(系统提示词)：Instructions当前为脚手架，待“系统提示词编写”待办成文后替换(含各类型伪代码规范与正反示例)。
/// </summary>
internal sealed class ExpertAgentFactory : IDisposable
{
    private readonly DesignContext _designContext;
    private readonly LlmProviderRegistry _registry;
    private readonly SessionStore _sessionStore;
    private readonly Dictionary<ExpertKind, AIAgent> _agents = new();
    private readonly Lock _lock = new();

    public ExpertAgentFactory(DesignContext designContext, LlmProviderRegistry registry, SessionStore sessionStore)
    {
        _designContext = designContext;
        _registry = registry;
        _sessionStore = sessionStore;
        _registry.AgentBindingChanged += OnAgentBindingChanged;
    }

    /// <summary>单例：按kind首建后缓存返回，跨任务复用</summary>
    public AIAgent Get(ExpertKind kind)
    {
        lock (_lock)
        {
            if (_agents.TryGetValue(kind, out var cached))
                return cached;
            var agent = Build(kind);
            _agents[kind] = agent;
            return agent;
        }
    }

    /// <summary>目标模型类型→对口专家；Enum/Report/Permission与判定不了的落General兜底</summary>
    public static ExpertKind MapKind(ModelType targetType) => targetType switch
    {
        ModelType.Entity => ExpertKind.Entity,
        ModelType.Service => ExpertKind.Service,
        ModelType.View => ExpertKind.View,
        ModelType.Workflow => ExpertKind.Workflow,
        _ => ExpertKind.General,
    };

    public void Dispose() => _registry.AgentBindingChanged -= OnAgentBindingChanged;

    private AIAgent Build(ExpertKind kind)
    {
        var chatClient = _registry.GetChatClient(_registry.GetBinding(kind.ToString()));
        return new ChatClientAgent(chatClient, new ChatClientAgentOptions
        {
            Name = $"{kind}Expert",
            ChatOptions = new ChatOptions
            {
                Instructions = GetInstructions(kind),
                Tools = BuildTools(kind),
                Temperature = 0.2f,
            },
        });
    }

    private void OnAgentBindingChanged(string agentKey)
    {
        if (!Enum.TryParse<ExpertKind>(agentKey, out var kind))
            return; //如"PM"键，与本工厂无关
        lock (_lock)
        {
            _agents.Remove(kind); //弃引用不Dispose：旧实例可能仍被运行中任务持有
        }
    }

    private IList<AITool> BuildTools(ExpertKind kind)
    {
        // TODO(技能库)：按“技能库”挂载矩阵接入——Orchestrator仅只读三包(CommonModelSearch/CommonProblems/
        //  CommonWorkspace)，步骤专家加对口操作包(EntityModelOps等)+AskHumanSkill；技能脚本类将绑定_designContext，
        //  会话持久化协作见_sessionStore。当前为空工具(待技能库待办实现)。
        _ = kind;
        return [];
    }

    private static string GetInstructions(ExpertKind kind) => kind == ExpertKind.Orchestrator
        ? OrchestratorInstructions
        : StepDiscipline + "\n\n## 角色\n" + GetRole(kind);

    private static string GetRole(ExpertKind kind) => kind switch
    {
        ExpertKind.Entity =>
            "你是AppBox实体模型(EntityModel)专家：负责实体及成员(EntityField/EntityRef/EntitySet)、主键与索引的创建与修改。",
        ExpertKind.Service =>
            "你是AppBox服务模型(ServiceModel)专家：以伪代码编写业务逻辑(增删改查等)；文档型模型整体写回优先，不做碎片补丁。",
        ExpertKind.View =>
            "你是AppBox视图模型(ViewModel)专家：以伪代码描述界面、数据绑定与事件；引用服务与实体必须与其实际产物一致。",
        ExpertKind.Workflow =>
            "你是AppBox工作流模型(WorkflowModel)专家：节点(Start/Automation/Decision/Fork/Join/Human)与流程参数编排，保持IsValid有效。",
        _ =>
            "你是AppBox模型兜底专家：处理枚举(EnumModel)/报表(ReportModel)/权限(PermissionModel)等类型及目标类型判定不了的步骤。",
    };

    private const string StepDiscipline =
        """
        ## 通用纪律(步骤专家)
        * 校验闭环：每次改动后检查诊断并修复，未通过校验不得视为完成；同一问题修复限3轮。
        * 上游对齐：动依赖其他模型的构件前，先读取上游模型的实际产物，对齐命名与字段，不凭设计记忆假设。
        * 幂等续做：先查后改，已存在的成员不重复创建；中断后再入本步从现状增量续做。
        * 互引批次：互相引用的模型必须同批全部写完后再统一校验，不产出半引用中间态。
        * 遇设计歧义或缺关键决策时提问(ask_human)，不擅自假设。
        """;

    private const string OrchestratorInstructions =
        """
        你是编排专家(Orchestrator)：解析任务设计文档，产出结构化执行计划(Plan)；全步骤完成后产出收尾摘要。

        ## 纪律
        * 只读：不写任何模型、不提问(设计歧义应已在聊天审计阶段消除)；判新建还是修改以工作区现状为准。

        ## Plan输出(JSON数组，每步一个对象)
        {"index":序号,"targetType":"Entity|Service|View|Workflow|Enum|Report|Permission","targetModels":["模型名"],"isNew":是否新建,"designPoints":"该步设计要点摘录"}

        ## 规则
        * 按依赖链排序：Entity→Service/Workflow→View；线性排序即依赖序，不表达步骤间显式依赖。
        * 互相引用的模型(如Order与OrderItem双向引用)必须合入同一步的targetModels批次。
        * 简单需求自然就是一步Plan，不虚构多余步骤。

        ## 收尾摘要
        * Feature：列产物清单(模型/新建或修改)与各步结果。
        * BugFix：对照设计的期望行为复核改动，写明人工验收步骤。
        """;
}
