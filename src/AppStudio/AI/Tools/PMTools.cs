using System.ComponentModel;

namespace AppBoxDesign.AI;

/// <summary>
/// PM四任务工具(两写两读)：经闭包绑定ITaskStore与当前应用解析器(调用时刻解析)，随PM单例整体构造、跨应用复用。
/// 写工具仅涉任务内容(建卡/改设计)，不涉状态与执行——卡级派工/取消/恢复/重试一律由人工拖看板卡片完成。
/// </summary>
internal sealed class PMTools(ITaskStore tasks, Func<int?> currentAppProvider)
{
    [Description("创建看板任务卡(Status=Todo入待办列)。Feature的description必须是完整设计文档(目标模型清单含类型/名/新建或修改、实体字段、服务签名、视图绑定与关系，末尾按依赖顺序小结并标注互引模型组)；BugFix的description须含复现步骤/期望行为/疑影响范围。返回新任务id，供后续任务dependsOn引用。v1范围仅枚举/实体/服务/视图四类模型")]
    public async Task<AITask> CreateTask(
        [Description("任务标题")] string title,
        [Description("任务说明(Markdown)，即设计文档本体")] string description,
        [Description("需求性质：Feature=功能需求，BugFix=Bug修复")] AITaskTag tag,
        [Description("前序任务id数组(须全部Done方可派工)；无依赖传null。先建前序拿到id，再在后续任务里引用")] Guid[]? dependsOn = null,
        CancellationToken ct = default)
    {
        var appId = RequireAppId();
        if (dependsOn is { Length: > 0 })
        {
            foreach (var dep in dependsOn)
            {
                if (dep == Guid.Empty)
                    throw new ArgumentException("前序任务id非法：Guid.Empty");
                if (await tasks.GetAsync(dep, ct).ConfigureAwait(false) is null)
                    throw new ArgumentException($"前序任务不存在: {dep}");
                //新卡不可能已成环(尚无人引用它)，此处仅保证引用有效
            }
        }

        var task = new AITask
        {
            Title = title,
            Description = description,
            Tag = tag,
            AppId = appId,
            DependsOn = dependsOn is null ? [] : [.. dependsOn],
        };
        await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
        return task;
    }

    [Description("审计迭代：修改Todo卡的标题与设计描述。仅Todo状态可改——派工后设计冻结，需改动请先请用户把卡拖回Todo。不改变状态、不触发执行")]
    public async Task<AITask> UpdateTaskDesign(
        [Description("任务id")] Guid id,
        [Description("新标题")] string title,
        [Description("新设计文档(Markdown)")] string description,
        CancellationToken ct = default)
    {
        var task = await tasks.GetAsync(id, ct).ConfigureAwait(false)
                   ?? throw new ArgumentException($"任务不存在: {id}");
        if (task.Status != AITaskStatus.Todo)
            throw new InvalidOperationException($"当前状态{task.Status}不可修改设计：仅Todo卡可改，请先请用户将卡拖回Todo");

        task.Title = title;
        task.Description = description;
        await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
        return task;
    }

    [Description("查询当前应用的任务列表(自动按当前应用过滤，可按状态/标签筛选)。汇报进展前先调用取最新状态")]
    public async Task<IList<AITask>> QueryTasks(
        [Description("按状态过滤：Todo/Doing/WaitingForHuman/Done/Failed；null=全部")] AITaskStatus? status = null,
        [Description("按标签过滤：Feature/BugFix；null=全部")] AITaskTag? tag = null,
        CancellationToken ct = default) =>
        await tasks.QueryAsync(status, RequireAppId(), ct).ConfigureAwait(false);

    [Description("获取任务详情(含Plan逐步状态/Reason/Question/Result/Attempt)。可向用户念读并解释Question、给处置建议；回答必须由用户在看板卡片填写，严禁代答")]
    public async Task<AITask?> GetTask(
        [Description("任务id")] Guid id,
        CancellationToken ct = default) =>
        await tasks.GetAsync(id, ct).ConfigureAwait(false);

    private int RequireAppId() => currentAppProvider()
        ?? throw new InvalidOperationException("当前无激活应用：请在AI Designer顶部工具栏选择应用，或打开该应用的模型设计器");
}
