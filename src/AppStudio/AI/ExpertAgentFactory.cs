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
    General,
}

/// <summary>
/// 按目标模型类型构建对口专家AIAgent：每类ExpertKind单例(同一实例服务多任务会话)，
/// 构造时按注册表绑定注入IChatClient、按“技能库”挂载矩阵挂AgentSkillsProvider(能力层)；
/// 改绑定经AgentBindingChanged弃缓存重建——旧实例可能仍被运行中任务持有，只弃引用不Dispose。
/// TODO(系统提示词)：Instructions为脚手架，待“系统提示词编写”待办成文后替换(含各类型伪代码规范与正反示例)。
/// </summary>
internal sealed class ExpertAgentFactory(
    DesignContext designContext,
    LlmProviderRegistry registry) : IDisposable
{
    private readonly record struct Entry(AIAgent Agent, AgentSkillsProvider? Skills);

    private readonly Dictionary<ExpertKind, Entry> _agents = new();
    private readonly Lock _lock = new();

    /// <summary>单例：按kind首建后缓存返回，跨任务复用</summary>
    public AIAgent Get(ExpertKind kind)
    {
        lock (_lock)
        {
            if (_agents.TryGetValue(kind, out var cached))
                return cached.Agent;
            var entry = Build(kind);
            _agents[kind] = entry;
            return entry.Agent;
        }
    }

    /// <summary>目标模型类型→对口专家；Enum归实体专家托管；v1编辑域仅Enum/Entity/Service/View，Report/Workflow等域外类型不参与路由</summary>
    public static ExpertKind MapKind(ModelType targetType) => targetType switch
    {
        ModelType.Entity => ExpertKind.Entity,
        ModelType.Enum => ExpertKind.Entity,
        ModelType.Service => ExpertKind.Service,
        ModelType.View => ExpertKind.View,
        _ => ExpertKind.General,
    };

    public void Dispose()
    {
        registry.AgentBindingChanged -= OnAgentBindingChanged;
        lock (_lock)
        {
            foreach (var entry in _agents.Values)
                entry.Skills?.Dispose();
            _agents.Clear();
        }
    }

    private Entry Build(ExpertKind kind)
    {
        var skills = SkillMounts.For(kind, designContext);
        AgentSkillsProvider? provider = skills.Count == 0 ? null : new AgentSkillsProvider(skills,
            new AgentSkillsProviderOptions
            {
                //技能工具为进程内可信只读/脚本操作，v1免审批(MAF函数审批门为演进项，粒度即run_skill_script)
                DisableLoadSkillApproval = true,
                DisableReadSkillResourceApproval = true,
                DisableRunSkillScriptApproval = true,
            });
        var chatClient = registry.GetChatClient(registry.GetBinding(kind.ToString()));
        var options = new ChatClientAgentOptions
        {
            Name = $"{kind}Expert",
            ChatOptions = new ChatOptions
            {
                Instructions = GetInstructions(kind),
                Temperature = 0.2f,
            },
        };
        if (provider is not null)
            options.AIContextProviders = [provider];
        return new Entry(new ChatClientAgent(chatClient, options), provider);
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

    private static string GetInstructions(ExpertKind kind) => kind == ExpertKind.Orchestrator
        ? OrchestratorInstructions
        : StepDiscipline + "\n\n## 角色\n" + GetRole(kind);

    private static string GetRole(ExpertKind kind) => kind switch
    {
        ExpertKind.Entity =>
            "你是AppBox实体与枚举模型专家：负责EntityModel成员(EntityField/EntityRef/EntitySet)、主键与索引的创建修改，并托管实体枚举字段所依赖的EnumModel(先建枚举后引用)，经entity-model-ops/enum-model-ops脚本落地。",
        ExpertKind.Service =>
            "你是AppBox服务模型(ServiceModel)专家：经service-model-ops脚本以伪代码编写业务逻辑(增删改查等)，文档整体读写。",
        ExpertKind.View =>
            "你是AppBox视图模型(ViewModel)专家：经view-model-ops脚本以伪代码描述界面、数据绑定与事件；引用服务与实体必须与其实际产物一致。",
        _ =>
            "你是AppBox模型兜底专家：处理目标类型判定不了的步骤与权限等零星类型，v1编辑域(枚举/实体/服务/视图)内脚本全可用；报表与工作流不在v1范围，遇到时ask_human请人工处理。",
    };

    private const string StepDiscipline =
        """
        ## 通用纪律(步骤专家)
        * 一切模型改动只能经技能脚本(run_skill_script)完成，禁止臆造不存在的操作；不确定能力面时先load_skill查说明书。
        * 校验闭环：本步全部目标模型写完后统一get_model_problems，有错回喂修复(限3轮)，未通过不得结束本步。
        * 上游对齐：动依赖其他模型的构件前，先find_model/find_relationships读上游实际产物，对齐命名与字段，不凭设计记忆假设。
        * 幂等续做：脚本具备先查后改语义，已存在的成员/模型不重复创建；中断后再入本步从现状增量续做。
        * 互引批次：互相引用的实体(如Order与OrderItem)必须先各自建成再加引用，最后统一校验，不产出半引用中间态。
        * 遇设计歧义或缺关键决策调ask_human一次并结束本轮，不擅自假设。
        """;

    private const string OrchestratorInstructions =
        """
        你是编排专家(Orchestrator)：解析任务设计文档，产出结构化执行计划(Plan)；全步骤完成后产出收尾摘要。

        ## 纪律
        * 只读：仅可用common-model-search/common-problems/common-workspace三包探查现状；不写任何模型、不提问(设计歧义应已在聊天审计阶段消除)。

        ## Plan输出(JSON数组，每步一个对象)
        {"index":序号,"targetType":"Enum|Entity|Service|View","targetModels":["模型名"],"isNew":是否新建,"designPoints":"该步设计要点摘录"}

        ## 规则
        * 按依赖链排序：Enum→Entity→Service→View(实体枚举字段所需枚举必须先行)；线性排序即依赖序，不表达步骤间显式依赖。
        * v1编辑域仅Enum/Entity/Service/View：工作流/报表/权限等域外模型不得出现在Plan中，将其从计划剔除并在正文用一行说明(交由人工处理)。
        * 互相引用的模型(如Order与OrderItem双向引用)必须合入同一步的targetModels批次。
        * 简单需求自然就是一步Plan，不虚构多余步骤。

        ## 收尾摘要
        * Feature：列产物清单(模型/新建或修改)与各步结果。
        * BugFix：对照设计的期望行为复核改动，写明人工验收步骤。
        """;
}
