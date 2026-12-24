using System.ComponentModel;
using AppBoxCore;

namespace AppBoxDesign.AI;

/// <summary>
/// PM五工具(两写三读)：经闭包绑定ITaskStore与当前应用解析器(调用时刻解析)，随PM单例整体构造、跨应用复用。
/// 写工具仅涉任务内容(建卡/改设计)，不涉状态与执行——卡级派工/取消/恢复/重试一律由人工拖看板卡片完成。
/// 任务工具一律返回AITaskView：AppId/ModelId裸值不下发，以"名称(ID)"(AppRef/TouchedModels)呈现，PM念读须沿用；
/// ListDataStores为只读工作区事实(数据存储清单)，供PM询问实体映射至哪个数据库时给出备选项。
/// </summary>
internal sealed class PMTools(ITaskStore tasks, Func<int?> currentAppProvider, DesignContext designContext)
{
    [Description(
        "创建看板任务卡(Status=Todo入待办列)。Feature的description必须是完整设计文档(目标模型清单含类型/名/新建或修改、实体字段、服务签名、视图绑定与关系，末尾按依赖顺序小结并标注互引模型组)；BugFix的description须含复现步骤/期望行为/疑影响范围。返回新任务id(自增整数，用户可在聊天中按@id指向该卡)，供后续任务dependsOn引用。v1范围仅枚举/实体/服务/视图四类模型")]
    public async Task<AITaskView> CreateTask(
        [Description("任务标题")] string title,
        [Description("任务说明(Markdown)，即设计文档本体")]
        string description,
        [Description("需求性质：Feature=功能需求，BugFix=Bug修复")]
        AITaskTag tag,
        [Description("前序任务id数组(须全部Done方可派工)；无依赖传null。先建前序拿到id，再在后续任务里引用")]
        int[]? dependsOn = null,
        CancellationToken ct = default)
    {
        var appId = RequireAppId();
        if (dependsOn is { Length: > 0 })
        {
            foreach (var dep in dependsOn)
            {
                if (dep <= 0)
                    throw new ArgumentException($"前序任务id非法(须为正整数)：{dep}");
                if (await tasks.GetAsync(dep, ct).ConfigureAwait(false) is null)
                    throw new ArgumentException($"前序任务不存在: {dep}");
                //新卡不可能已成环(尚无人引用它)，此处仅保证引用有效
            }
        }

        var task = new AITask
        {
            Title = title,
            Description = description,
            Summary = TaskSummary.FromGoal(description),
            Tag = tag,
            AppId = appId,
            DependsOn = dependsOn is null ? [] : [.. dependsOn],
        };
        await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
        return ToView(task);
    }

    [Description("审计迭代：修改Todo卡的标题与设计描述。仅Todo状态可改——派工后设计冻结，需改动请先请用户把卡拖回Todo。设计描述变更后旧Plan作废，重派时经编排专家按新设计重规划。不改变状态、不触发执行")]
    public async Task<AITaskView> UpdateTaskDesign(
        [Description("任务id")] int id,
        [Description("新标题")] string title,
        [Description("新设计文档(Markdown)")] string description,
        CancellationToken ct = default)
    {
        var task = await tasks.GetAsync(id, ct).ConfigureAwait(false)
                   ?? throw new ArgumentException($"任务不存在: {id}");
        if (task.Status != AITaskStatus.Todo)
            throw new InvalidOperationException($"当前状态{task.Status}不可修改设计：仅Todo卡可改，请先请用户将卡拖回Todo");

        var designChanged = !string.Equals(task.Description, description, StringComparison.Ordinal);
        task.Title = title;
        task.Description = description;
        task.Summary = TaskSummary.FromGoal(description);
        if (designChanged)
            task.Plan = null; //设计描述已变更：旧Plan的步骤要点出自旧设计，作废——重派时经编排专家按新设计重规划，防僵尸Plan复用陈旧要点
        await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
        return ToView(task);
    }

    [Description("查询当前应用的任务列表(自动按当前应用过滤，可按状态/标签筛选)。汇报进展前先调用取最新状态；AppRef/TouchedModels为\"名称(ID)\"形式")]
    public async Task<IList<AITaskView>> QueryTasks(
        [Description("按状态过滤：Todo/Doing/WaitingForHuman/Done/Failed；null=全部")]
        AITaskStatus? status = null,
        [Description("按标签过滤：Feature/BugFix；null=全部")]
        AITaskTag? tag = null,
        CancellationToken ct = default)
    {
        var all = await tasks.QueryAsync(status, RequireAppId(), ct).ConfigureAwait(false);
        return all.Select(ToView).ToList();
    }

    [Description(
        "获取任务详情(含Plan逐步状态/Reason/Question/Result/Attempt)。可向用户念读并解释Question、给处置建议；回答必须由用户在看板卡片填写，严禁代答。AppRef/TouchedModels为\"名称(ID)\"形式，念读须沿用")]
    public async Task<AITaskView?> GetTask(
        [Description("任务id")] int id,
        CancellationToken ct = default)
    {
        var task = await tasks.GetAsync(id, ct).ConfigureAwait(false);
        return task is null ? null : ToView(task);
    }

    [Description(
        "列出工作区可用数据存储(名称|类型|缺省标记)。向用户询问实体映射至哪个数据库前调用；备选项必须来自本清单；仅Sql类型存储可在v1绑定数据库")]
    public string ListDataStores()
    {
        var nodes = designContext.DesignTree.GetAllDataStoreNodes();
        if (nodes.Count == 0)
            return "(none)";
        return string.Join(Environment.NewLine, nodes.Select(n =>
            $"{n.Model.Name} | {n.Model.Kind}" +
            (n.Model.Kind == DataStoreKind.Sql && n.Model.Name == "Default" ? " | 缺省" : "")));
    }

    private int RequireAppId() => currentAppProvider()
                                  ?? throw new InvalidOperationException("当前无激活应用：请在AI Designer顶部工具栏选择应用，或打开该应用的模型设计器");

    private AITaskView ToView(AITask task) => new()
    {
        Id = task.Id,
        Title = task.Title,
        Description = task.Description,
        Tag = task.Tag,
        AppRef = AppRefFor(task.AppId),
        Status = task.Status,
        DependsOn = task.DependsOn,
        Attempt = task.Attempt,
        MaxAttempt = task.MaxAttempt,
        Reason = task.Reason,
        Question = task.Question,
        PendingAnswer = task.PendingAnswer,
        Result = task.Result,
        CreatedAt = task.CreatedAt,
        UpdatedAt = task.UpdatedAt,
        TouchedModels = task.TouchedModels?.Select(ModelRefFor).ToList() ?? [],
        Plan = task.Plan,
    };

    /// <summary>应用引用"名称(AppId)"；名称解析不到(应用已删除)退裸AppId</summary>
    private string AppRefFor(int appId)
    {
        var name = designContext.DesignTree.FindApplicationNode(appId)?.Model.Name;
        return string.IsNullOrWhiteSpace(name) ? appId.ToString() : $"{name}({appId})";
    }

    /// <summary>模型引用"名称(ID)"；解析不到(模型已删除)兜底"ID(模型已删除)"</summary>
    private string ModelRefFor(ModelId id)
    {
        var name = designContext.DesignTree.FindModelNode(id)?.Model.Name;
        return name is null ? $"{id.Value}(模型已删除)" : $"{name}({id.Value})";
    }
}

/// <summary>PM工具面向LLM的任务视图：AppId/ModelId裸值不下发，替换为"名称(ID)"可读形式(AppRef/TouchedModels)——
/// PM除只读数据存储清单(ListDataStores)外无模型读取工具，任务工具结果即其工作区事实来源；其余字段与AITask对齐供念读解释。SessionId等会话管线字段不下发</summary>
internal sealed class AITaskView
{
    public int Id { get; init; }
    public string Title { get; init; } = "";
    public string? Description { get; init; }
    public AITaskTag Tag { get; init; }

    /// <summary>"应用名称(AppId)"；名称解析不到退裸AppId</summary>
    public string AppRef { get; init; } = "";

    public AITaskStatus Status { get; init; }
    public List<int> DependsOn { get; init; } = [];
    public int Attempt { get; init; }
    public int MaxAttempt { get; init; }
    public WaitReason? Reason { get; init; }
    public string? Question { get; init; }
    public string? PendingAnswer { get; init; }
    public string? Result { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }

    /// <summary>触达模型以"名称(ID)"呈现(已删除模型兜底"ID(模型已删除)")</summary>
    public List<string> TouchedModels { get; init; } = [];

    public List<TaskStep>? Plan { get; init; }
}