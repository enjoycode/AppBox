using AppBoxCore;

namespace AppBoxDesign.AI;

/// <summary>
/// 看板任务实体：卡片数据载体，含状态机字段与续跑所需的会话绑定(提供者绑定在Agent层，不落任务)。
/// </summary>
internal sealed class AITask
{
    /// <summary>自增整数标识(0=未分配)：由存储在首次Upsert时赋号，全局递增且永不复用(计数器随tasks.json持久化)；聊天中可按@Id指向卡片</summary>
    public int Id { get; set; }

    public string Title { get; set; } = "";

    /// <summary>卡片摘要(纯文本单行，≤200字，生成规则见TaskSummary)：随生命周期由管线更新——
    /// Todo/Doing=目标、WaitingForHuman=问题、Done/Failed=结果，卡片标题下显示；旧任务可为空，视图按状态回退现算</summary>
    public string? Summary { get; set; }

    /// <summary>任务说明(Markdown)：Feature=完整设计文档，BugFix=缺陷复现与期望；Plan即由其解析而来</summary>
    public string? Description { get; set; }

    /// <summary>需求性质：仅供分类过滤与著述规范选择；专家路由由Plan步骤承担</summary>
    public AITaskTag Tag { get; set; }

    /// <summary>所属应用(建卡时取当前应用，看板与查询按此过滤)</summary>
    public int AppId { get; set; }

    public AITaskStatus Status { get; set; } = AITaskStatus.Todo;

    /// <summary>前序任务ID，须全部Done方可派工(卡间拓扑约束)</summary>
    public List<int> DependsOn { get; set; } = [];

    /// <summary>人工回答缓冲：看板回答对话框写入，Runner续跑后清除</summary>
    public string? PendingAnswer { get; set; }

    /// <summary>本任务触达的全部模型(执行期由写脚本确定性注册，供校验与人工审查)</summary>
    public List<ModelId>? TouchedModels { get; set; }

    /// <summary>卡内执行计划(编排专家解析设计生成，简单需求自然一步)：步骤状态即进度与恢复锚点；卡对目标模型的唯一指向即此处</summary>
    public List<TaskStep>? Plan { get; set; }

    /// <summary>主会话(编排专家)id，见<see cref="MakeSessionId"/>；步骤会话见<see cref="MakeStepSessionId"/>，无须入任务字段</summary>
    public string? SessionId { get; set; }

    /// <summary>已执行次数(卡级轮次)，超MaxAttempt置Failed</summary>
    public int Attempt { get; set; }

    public int MaxAttempt { get; set; } = 3;

    /// <summary>待人工原因，进入WaitingForHuman时必填</summary>
    public WaitReason? Reason { get; set; }

    /// <summary>WaitingForHuman时待人工回答的问题</summary>
    public string? Question { get; set; }

    /// <summary>结果摘要</summary>
    public string? Result { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    public static string MakeSessionId(int taskId) => $"task-{taskId}";

    public static string MakeStepSessionId(int taskId, int stepIndex) => $"task-{taskId}-s{stepIndex}";
}

/// <summary>需求性质标签，扩展只加枚举值(如Refactor)；不参与专家路由</summary>
internal enum AITaskTag
{
    Feature,
    BugFix,
}

internal enum AITaskStatus
{
    Todo,
    Doing,
    WaitingForHuman,
    Done,
    Failed,
}

/// <summary>待人工原因：状态名中性，子含义由原因承载，扩展只加枚举值</summary>
internal enum WaitReason
{
    /// <summary>待审核：v1预留(暂无生产者)，随函数审批门演进启用</summary>
    Review,

    /// <summary>待选择：步骤专家ask_human提问等待决策(v1主通道)</summary>
    Choice,

    /// <summary>异常待恢复：执行期未处理异常由管道置入，人工拖卡决定重试或搁置</summary>
    Recovery,
}

/// <summary>卡内执行步骤：编排专家解析设计产出，确定性循环逐步执行</summary>
internal sealed class TaskStep
{
    /// <summary>执行序(拓扑：Entity→Service/Workflow→View)，线性排序即依赖序</summary>
    public int Index { get; set; }

    public ModelType TargetType { get; set; }

    /// <summary>同类目标模型批次(按名定位)——互相引用的模型必须合入同一步(如Order/OrderItem双向引用)</summary>
    public List<string> TargetModels { get; set; } = [];

    /// <summary>true=创建类步骤 false=修改类(批内新建混合修改时按创建计，细节由DesignPoints承载)</summary>
    public bool IsNew { get; set; }

    /// <summary>该步设计要点(从卡设计摘录)</summary>
    public string DesignPoints { get; set; } = "";

    /// <summary>步骤态，续跑从首个非Done开始</summary>
    public AITaskStatus Status { get; set; } = AITaskStatus.Todo;
}