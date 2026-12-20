namespace AppBoxDesign.AI;

/// <summary>
/// 卡级流转规则的纯函数提取(UI与无头测试共用同一判定)：
/// 白名单矩阵/DependsOn派工门控/删除守卫。存储是唯一真相，此处只表达“允许与否”，不落库。
/// </summary>
internal static class TaskTransitions
{
    /// <summary>状态机拖拽白名单(六条合法迁移)，其余一律拒绝；Done不可拖出由OnAllowDrag另行禁止</summary>
    public static bool IsAllowedTransition(AITaskStatus from, AITaskStatus to) => (from, to) switch
    {
        (AITaskStatus.Todo, AITaskStatus.Doing) => true,
        (AITaskStatus.Doing, AITaskStatus.Todo) => true,
        (AITaskStatus.WaitingForHuman, AITaskStatus.Doing) => true,
        (AITaskStatus.WaitingForHuman, AITaskStatus.Todo) => true,
        (AITaskStatus.Failed, AITaskStatus.Doing) => true,
        (AITaskStatus.Failed, AITaskStatus.Todo) => true,
        _ => false,
    };

    /// <summary>派工门控：DependsOn全部Done；快照中不存在(已删除)的前序视为满足</summary>
    public static bool DependenciesSatisfied(AITask task, IReadOnlyDictionary<Guid, AITask> snapshot,
        out List<string> missing)
    {
        missing = [];
        foreach (var dep in task.DependsOn)
        {
            if (snapshot.TryGetValue(dep, out var pre) && pre.Status != AITaskStatus.Done)
                missing.Add(pre.Title);
        }
        return missing.Count == 0;
    }

    /// <summary>删除守卫：仅Todo/Done/Failed可删；执行中与待人工须先拖回Todo</summary>
    public static bool CanDelete(AITask task) =>
        task.Status is AITaskStatus.Todo or AITaskStatus.Done or AITaskStatus.Failed;
}
