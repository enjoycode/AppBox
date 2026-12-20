using System.Text.Json;
using AppBoxCore;
using Microsoft.Agents.AI;

namespace AppBoxDesign.AI;

/// <summary>步骤专家ask_human技能(技能库AskHumanSkill)请求人工输入时抛出，管道侧转WaitingForHuman</summary>
internal sealed class TaskPausedException(WaitReason reason, string question) : Exception(question)
{
    public WaitReason Reason { get; } = reason;
    public string Question { get; } = question;
}

/// <summary>
/// 单卡两级编排：规划(编排专家解析设计生成Plan，确定性校验不过重发限2次)→确定循环自首个非Done步骤
/// 路由对口专家执行+分步校验闭环；ask_human暂停→WaitingForHuman(进度冻结于当前步)，ResumeAsync续跑
/// 当前步骤会话、步毕回到循环；未处理异常→WaitingForHuman(Recovery)，预期失败→Failed。
/// 说明：JsonTaskStore返回共享活实例，看板拖卡直接反映在实例状态上；本管道只在合法节点写回，取消时不覆写。
/// TODO(技能库)：TouchedModels由写脚本确定性注册、整批校验经StepVerifier钩子接入，当前无工具时校验放行。
/// </summary>
internal sealed class TaskWorkflow(
    ITaskStore tasks,
    ExpertAgentFactory factory,
    SessionStore sessions)
{
    private const int RepairRounds = 3;    // 每步诊断回喂修复上限
    private const int PlanRegenerate = 2;  // Plan校验不过重发上限

    /// <summary>(任务, 日志)供看板/聊天面板展示</summary>
    public event Action<AITask, string>? Progress;

    /// <summary>
    /// 分步校验闭环钩子：技能库就绪后注入CommonProblems整批get_model_problems(返回诊断数组，空=通过)。
    /// null=校验放行(暂无编辑工具时模型无产物可校验)。
    /// </summary>
    public Func<TaskStep, Task<string[]>>? StepVerifier { get; init; }

    /// <summary>执行一个Doing任务，返回终态(Done/Failed/WaitingForHuman)</summary>
    public Task<AITaskStatus> RunAsync(AITask task, CancellationToken ct) =>
        GuardAsync(task, countAttempt: true, resumeAnswer: null, ct);

    /// <summary>待人工处置后恢复：把人工回答作为用户消息续跑当前步骤会话，步毕回到编排循环(不计新一轮Attempt)</summary>
    public Task<AITaskStatus> ResumeAsync(AITask task, string humanAnswer, CancellationToken ct) =>
        GuardAsync(task, countAttempt: false, humanAnswer, ct);

    private async Task<AITaskStatus> GuardAsync(AITask task, bool countAttempt, string? resumeAnswer, CancellationToken ct)
    {
        try
        {
            return await ExecuteAsync(task, countAttempt, resumeAnswer, ct).ConfigureAwait(false);
        }
        catch (TaskPausedException paused)
        {
            task.Status = AITaskStatus.WaitingForHuman;
            task.Reason = paused.Reason;
            task.Question = paused.Question;
            await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
            Report(task, $"待人工[{paused.Reason}]：{paused.Question}");
            return task.Status;
        }
        catch (OperationCanceledException)
        {
            //被拖离Doing或应用切换：不回写状态，卡片保持看板侧状态，派回/切回后续跑
            Report(task, "本轮已取消");
            return task.Status;
        }
        catch (Exception e)
        {
            task.Status = AITaskStatus.WaitingForHuman;
            task.Reason = WaitReason.Recovery;
            task.Question = $"执行期未处理异常：{e.Message}";
            await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
            Report(task, $"异常待恢复：{e.Message}");
            return task.Status;
        }
    }

    private async Task<AITaskStatus> ExecuteAsync(AITask task, bool countAttempt, string? resumeAnswer, CancellationToken ct)
    {
        //共享实例可能已被拖回Todo/被删除：入口复查，防旧快照复活
        if (task.Status != AITaskStatus.Doing)
            return task.Status;

        if (countAttempt)
        {
            task.Attempt++;
            if (task.Attempt > task.MaxAttempt)
            {
                task.Status = AITaskStatus.Failed;
                task.Result = "重试次数耗尽";
                await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
                return task.Status;
            }
        }

        task.Status = AITaskStatus.Doing;
        task.PendingAnswer = null; //回答已消费
        await tasks.UpsertAsync(task, ct).ConfigureAwait(false);

        //1) 规划：一律经编排专家，无旁路；简单需求自然一步
        if (task.Plan is null or { Count: 0 })
        {
            task.Plan = await GeneratePlanAsync(task, ct).ConfigureAwait(false);
            if (task.Plan is null)
            {
                task.Status = AITaskStatus.Failed;
                task.Result = "Plan校验未通过(重发已尽)，请补充设计细节后重试";
                await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
                return task.Status;
            }
            await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
            Report(task, $"Plan已生成：{task.Plan.Count}步");
        }

        //2) 步骤循环：自首个非Done步骤；resume模式把人工回答先喂当前步
        var resumePending = resumeAnswer is not null;
        foreach (var step in task.Plan)
        {
            ct.ThrowIfCancellationRequested();
            if (step.Status == AITaskStatus.Done)
                continue;

            var agent = factory.Get(ExpertAgentFactory.MapKind(step.TargetType));
            var sessionId = AITask.MakeStepSessionId(task.Id, step.Index);
            var session = await sessions.LoadAsync(agent, sessionId, ct).ConfigureAwait(false)
                          ?? await agent.CreateSessionAsync(ct).ConfigureAwait(false);

            step.Status = AITaskStatus.Doing;
            await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
            Report(task, $"步骤{step.Index + 1}/{task.Plan.Count}：{step.TargetType} {string.Join(", ", step.TargetModels)}");

            var message = resumePending ? resumeAnswer! : BuildStepPrompt(task, step);
            resumePending = false;
            await agent.RunAsync(message, session, cancellationToken: ct).ConfigureAwait(false);
            await sessions.SaveAsync(agent, sessionId, session, ct).ConfigureAwait(false);

            //分步校验闭环：错误回喂本步专家修复(限3轮)，仍不过→步骤Failed、任务Failed中止
            if (await VerifyStepAsync(step, agent, session, sessionId, ct).ConfigureAwait(false))
            {
                task.Status = AITaskStatus.Failed;
                task.Result = $"步骤{step.Index + 1}({string.Join(", ", step.TargetModels)})校验未过，中止";
                await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
                return task.Status;
            }

            step.Status = AITaskStatus.Done;
            await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
        }

        //3) 收尾：编排专家在主会话产出Result摘要(终检经StepVerifier钩子，同技能库接线)
        var orchestrator = factory.Get(ExpertKind.Orchestrator);
        var mainSessionId = AITask.MakeSessionId(task.Id);
        var mainSession = await sessions.LoadAsync(orchestrator, mainSessionId, ct).ConfigureAwait(false)
                          ?? await orchestrator.CreateSessionAsync(ct).ConfigureAwait(false);
        var closing = await orchestrator.RunAsync(BuildClosingPrompt(task), mainSession,
            cancellationToken: ct).ConfigureAwait(false);
        await sessions.SaveAsync(orchestrator, mainSessionId, mainSession, ct).ConfigureAwait(false);

        task.Status = AITaskStatus.Done;
        task.Result = closing.Text;
        task.Reason = null;
        task.Question = null;
        await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
        Report(task, "任务完成");
        return task.Status;
    }

    private async Task<bool> VerifyStepAsync(TaskStep step, Microsoft.Agents.AI.AIAgent agent, AgentSession session,
        string sessionId, CancellationToken ct)
    {
        if (StepVerifier is null)
            return false; //校验随技能库接线，当前放行

        for (var round = 0; round < RepairRounds; round++)
        {
            var problems = await StepVerifier(step).ConfigureAwait(false);
            if (problems.Length == 0)
                return false;
            if (round == RepairRounds - 1)
                break;

            Report(step, agent, $"诊断{problems.Length}条，回喂修复(第{round + 1}轮)");
            await agent.RunAsync(
                "本步骤存在以下校验诊断，请在同一会话内修复(整体写回纪律)：\n" + string.Join("\n", problems),
                session, cancellationToken: ct).ConfigureAwait(false);
            await sessions.SaveAsync(agent, sessionId, session, ct).ConfigureAwait(false);
        }

        step.Status = AITaskStatus.Failed;
        return true;
    }

    private async Task<List<TaskStep>?> GeneratePlanAsync(AITask task, CancellationToken ct)
    {
        var agent = factory.Get(ExpertKind.Orchestrator);
        var sessionId = AITask.MakeSessionId(task.Id);
        var session = await sessions.LoadAsync(agent, sessionId, ct).ConfigureAwait(false)
                      ?? await agent.CreateSessionAsync(ct).ConfigureAwait(false);

        for (var attempt = 0; attempt <= PlanRegenerate; attempt++)
        {
            var resp = await agent.RunAsync(BuildPlanPrompt(task, attempt), session,
                cancellationToken: ct).ConfigureAwait(false);
            await sessions.SaveAsync(agent, sessionId, session, ct).ConfigureAwait(false);
            if (TryParsePlan(resp.Text, out var plan) && ValidatePlan(plan))
                return plan;
            Report(task, $"Plan校验未过，重发{attempt + 1}/{PlanRegenerate}");
        }
        return null;
    }

    private static bool TryParsePlan(string text, out List<TaskStep> plan)
    {
        plan = [];
        var start = text.IndexOf("[", StringComparison.Ordinal);
        var end = text.LastIndexOf("]", StringComparison.Ordinal);
        if (start < 0 || end <= start)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return false;
            var steps = new List<TaskStep>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var typeText = item.TryGetProperty("targetType", out var t) ? t.GetString() : null;
                if (string.IsNullOrWhiteSpace(typeText) || !Enum.TryParse<ModelType>(typeText, true, out var type))
                    return false;
                if (!item.TryGetProperty("targetModels", out var models) || models.ValueKind != JsonValueKind.Array)
                    return false;
                var step = new TaskStep
                {
                    Index = steps.Count,
                    TargetType = type,
                    IsNew = item.TryGetProperty("isNew", out var n) && n.ValueKind == JsonValueKind.True,
                    DesignPoints = item.TryGetProperty("designPoints", out var d) ? d.GetString() ?? "" : "",
                };
                foreach (var m in models.EnumerateArray())
                {
                    if (m.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(m.GetString()))
                        step.TargetModels.Add(m.GetString()!);
                }
                if (step.TargetModels.Count == 0)
                    return false;
                steps.Add(step);
            }
            plan = steps;
            return steps.Count > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>确定性校验：连续编号、拓扑有序(Entity→Service/Workflow→View)、每步批次非空</summary>
    private static bool ValidatePlan(List<TaskStep> plan)
    {
        var lastRank = -1;
        for (var i = 0; i < plan.Count; i++)
        {
            if (plan[i].Index != i)
                return false;
            var rank = TypeRank(plan[i].TargetType);
            if (rank < lastRank)
                return false;
            lastRank = rank;
        }
        return true;
    }

    private static int TypeRank(ModelType type) => type switch
    {
        ModelType.Entity => 0,
        ModelType.Service => 1,
        ModelType.Workflow => 1,
        ModelType.View => 2,
        _ => 1, //Enum/Report/Permission等归中间层
    };

    private static string BuildPlanPrompt(AITask task, int attempt) =>
        $"请为任务[{task.Title}](标签{task.Tag})产出执行计划JSON数组。\n\n## 设计文档\n{task.Description}" +
        (attempt == 0 ? "" :
            "\n\n上一次Plan未通过确定性校验(要求：连续编号、Entity→Service/Workflow→View拓扑有序、互引模型同批、每步targetModels非空)，请严格按规则重出。");

    private static string BuildStepPrompt(AITask task, TaskStep step)
    {
        var done = string.Join("；", task.Plan!
            .Where(s => s.Status == AITaskStatus.Done && s.Index != step.Index)
            .SelectMany(s => s.TargetModels));
        return $"完成本步骤：{step.TargetType} {string.Join(", ", step.TargetModels)}({(step.IsNew ? "新建" : "修改")})。" +
               $"\n\n## 总体设计\n{task.Description}" +
               $"\n\n## 本步要点\n{step.DesignPoints}" +
               $"\n\n## 已完成产物\n{(done.Length == 0 ? "(无，本步为首步)" : done)}";
    }

    private static string BuildClosingPrompt(AITask task)
    {
        var done = string.Join("；", task.Plan!.SelectMany(s => s.TargetModels));
        return $"任务[{task.Title}]全部步骤已完成(产物：{done})。请按规范产出收尾摘要：Feature列产物清单与各步结果；BugFix对照期望行为复核并写明人工验收步骤。";
    }

    private void Report(AITask task, string message) => Progress?.Invoke(task, message);

    private void Report(TaskStep step, object agent, string message)
    {
        _ = step;
        _ = agent;
    } //TODO(技能库)：步骤级细节日志随工具接入补充
}
