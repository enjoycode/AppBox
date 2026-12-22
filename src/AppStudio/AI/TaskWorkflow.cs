using System.Text.Json;
using AppBoxCore;
using Microsoft.Agents.AI;

namespace AppBoxDesign.AI;

/// <summary>ask_human脚本登记的暂停请求(每轮运行经BeginRun隔离)</summary>
internal sealed class PauseRequest
{
    public bool Has { get; private set; }
    public WaitReason Reason { get; private set; }
    public string Question { get; private set; } = "";

    public void Set(WaitReason reason, string question)
    {
        if (Has)
            return; //一次运行只取第一个提问
        Has = true;
        Reason = reason;
        Question = question;
    }
}

/// <summary>运行域门(AsyncLocal)：ask_human暂停请求汇聚 + 写脚本的TouchedModels确定性登记；单worker串行下每轮BeginRun隔离</summary>
internal static class AgentRunGates
{
    private static readonly AsyncLocal<PauseRequest?> Pause = new();
    private static readonly AsyncLocal<Action<ModelId>?> ModelSink = new();

    public static IDisposable BeginRun(PauseRequest pause, Action<ModelId> registerModel)
    {
        var oldPause = Pause.Value;
        var oldSink = ModelSink.Value;
        Pause.Value = pause;
        ModelSink.Value = registerModel;
        return new Scope(() =>
        {
            Pause.Value = oldPause;
            ModelSink.Value = oldSink;
        });
    }

    public static void ReportPause(WaitReason reason, string question) => Pause.Value?.Set(reason, question);

    public static void RecordModel(ModelId id) => ModelSink.Value?.Invoke(id);

    private sealed class Scope(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}

/// <summary>TaskWorkflow检测到暂停请求后抛出，转WaitingForHuman(Reason/Question)</summary>
internal sealed class TaskPausedException(WaitReason reason, string question) : Exception(question)
{
    public WaitReason Reason { get; } = reason;
    public string Question { get; } = question;
}

/// <summary>
/// 单卡两级编排：规划(编排专家出Plan，确定性校验不过重发限2次)→确定循环自首个非Done步骤路由对口专家
/// (技能库脚本落地编辑)→分步校验闭环(Roslyn诊断回喂限3轮)→编排专家收尾。ask_human经AgentRunGates登记、
/// 本轮结束即转WaitingForHuman(进度冻结于当前步)；ResumeAsync续跑当前步骤会话，步毕自动推进后续骤；
/// 未处理异常→WaitingForHuman(Recovery)，预期失败→Failed。TouchedModels由写脚本经门登记后回填。
/// 说明：JsonTaskStore共享活实例，取消(UI拖卡)直接反映在实例上——取消路径不回写状态。
/// </summary>
internal sealed class TaskWorkflow(
    ITaskStore tasks,
    ExpertAgentFactory factory,
    SessionStore sessions,
    DesignContext? verifyContext = null)
{
    private const int RepairRounds = 3; // 每步诊断回喂修复上限
    private const int PlanRegenerate = 2; // Plan校验不过重发上限

    /// <summary>(任务, 日志)供看板/聊天面板展示</summary>
    public event Action<AITask, string>? Progress;

    /// <summary>执行一个Doing任务，返回终态(Done/Failed/WaitingForHuman)</summary>
    public Task<AITaskStatus> RunAsync(AITask task, CancellationToken ct) =>
        GuardAsync(task, countAttempt: true, resumeAnswer: null, ct);

    /// <summary>待人工处置后恢复：人工回答作为用户消息续跑当前步骤会话，步毕回编排循环(不计新一轮Attempt)</summary>
    public Task<AITaskStatus> ResumeAsync(AITask task, string humanAnswer, CancellationToken ct) =>
        GuardAsync(task, countAttempt: false, humanAnswer, ct);

    private async Task<AITaskStatus> GuardAsync(AITask task, bool countAttempt, string? resumeAnswer,
        CancellationToken ct)
    {
        var pause = new PauseRequest();
        var touched = new HashSet<ModelId>(task.TouchedModels ?? []);
        using (AgentRunGates.BeginRun(pause, m => { touched.Add(m); }))
        {
            try
            {
                var status = await ExecuteAsync(task, countAttempt, resumeAnswer, pause, touched, ct)
                    .ConfigureAwait(false);
                if (pause.Has)
                    throw new TaskPausedException(pause.Reason, pause.Question);
                return status;
            }
            catch (TaskPausedException paused)
            {
                task.Status = AITaskStatus.WaitingForHuman;
                task.Reason = paused.Reason;
                task.Question = paused.Question;
                task.Summary = TaskSummary.FromText(paused.Question);
                task.TouchedModels = [.. touched];
                await tasks.UpsertAsync(task, CancellationToken.None).ConfigureAwait(false);
                Report(task, $"待人工[{paused.Reason}]：{paused.Question}");
                return task.Status;
            }
            catch (OperationCanceledException)
            {
                //被拖离Doing或应用切换：不回写状态(卡片保持看板侧状态)，切回/派回后续跑
                Report(task, "本轮已取消");
                return task.Status;
            }
            catch (Exception e)
            {
                task.Status = AITaskStatus.WaitingForHuman;
                task.Reason = WaitReason.Recovery;
                task.Question = "执行期未处理异常：" + e.Message;
                task.Summary = TaskSummary.FromText(task.Question);
                task.TouchedModels = [.. touched];
                await tasks.UpsertAsync(task, CancellationToken.None).ConfigureAwait(false);
                Report(task, "异常待恢复：" + e.Message);
                return task.Status;
            }
        }
    }

    private async Task<AITaskStatus> ExecuteAsync(AITask task, bool countAttempt, string? resumeAnswer,
        PauseRequest pause, HashSet<ModelId> touched, CancellationToken ct)
    {
        //共享实例可能已被拖回Todo/删除：入口复查，防旧快照复活
        if (task.Status != AITaskStatus.Doing)
            return task.Status;

        async Task SaveAsync()
        {
            task.TouchedModels = [.. touched];
            await tasks.UpsertAsync(task, ct).ConfigureAwait(false);
        }

        if (countAttempt)
        {
            task.Attempt++;
            if (task.Attempt > task.MaxAttempt)
            {
                task.Status = AITaskStatus.Failed;
                task.Result = "重试次数耗尽";
                task.Summary = TaskSummary.FromText(task.Result);
                await SaveAsync().ConfigureAwait(false);
                return task.Status;
            }
        }

        task.Status = AITaskStatus.Doing;
        task.PendingAnswer = null; //回答已消费
        task.Summary = TaskSummary.FromGoal(task.Description); //派工/重试/恢复统一入口：摘要回到目标，清陈旧的问题/结果摘要
        await SaveAsync().ConfigureAwait(false);

        //1) 规划：一律经编排专家，无旁路；简单需求自然一步
        if (task.Plan is null or { Count: 0 })
        {
            task.Plan = await GeneratePlanAsync(task, ct).ConfigureAwait(false);
            if (task.Plan is null)
            {
                task.Status = AITaskStatus.Failed;
                task.Result = "Plan校验未通过(重发已尽)，请补充设计细节后重试";
                task.Summary = TaskSummary.FromText(task.Result);
                await SaveAsync().ConfigureAwait(false);
                return task.Status;
            }

            await SaveAsync().ConfigureAwait(false);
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
            await SaveAsync().ConfigureAwait(false);
            Report(task,
                $"步骤{step.Index + 1}/{task.Plan.Count}：{step.TargetType} {string.Join(", ", step.TargetModels)}");

            var message = resumePending ? resumeAnswer! : BuildStepPrompt(task, step);
            resumePending = false;
            await agent.RunAsync(message, session, cancellationToken: ct).ConfigureAwait(false);
            await sessions.SaveAsync(agent, sessionId, session, ct).ConfigureAwait(false);
            if (pause.Has)
                throw new TaskPausedException(pause.Reason, pause.Question);

            //分步校验闭环：整批写完后诊断，错误回喂本步专家修复(限3轮)
            if (await VerifyStepAsync(task, step, agent, session, sessionId, pause, ct).ConfigureAwait(false))
            {
                task.Status = AITaskStatus.Failed;
                task.Result = $"步骤{step.Index + 1}({string.Join(", ", step.TargetModels)})校验未过，中止";
                task.Summary = TaskSummary.FromText(task.Result);
                await SaveAsync().ConfigureAwait(false);
                return task.Status;
            }

            step.Status = AITaskStatus.Done;
            await SaveAsync().ConfigureAwait(false);
        }

        //3) 收尾：编排专家在主会话产出Result摘要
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
        task.Summary = TaskSummary.FromText(closing.Text);
        await SaveAsync().ConfigureAwait(false);
        Report(task, "任务完成");
        return task.Status;
    }

    /// <summary>返回true=本步最终失败</summary>
    private async Task<bool> VerifyStepAsync(AITask task, TaskStep step, Microsoft.Agents.AI.AIAgent agent,
        AgentSession session, string sessionId, PauseRequest pause, CancellationToken ct)
    {
        if (verifyContext is null)
            return false; //未接校验上下文则放行

        for (var round = 0; round < RepairRounds; round++)
        {
            var problems = await ProblemsAsync(task, step).ConfigureAwait(false);
            if (problems.Length == 0)
                return false;
            if (round == RepairRounds - 1)
                break;

            Report(task, $"步骤{step.Index + 1}阻塞诊断{problems.Length}条，回喂修复(第{round + 1}轮)");
            await agent.RunAsync(
                "本步骤存在以下校验诊断，请在同一会话内修复(整体写回纪律)：\n" + string.Join("\n", problems),
                session, cancellationToken: ct).ConfigureAwait(false);
            await sessions.SaveAsync(agent, sessionId, session, ct).ConfigureAwait(false);
            if (pause.Has)
                throw new TaskPausedException(pause.Reason, pause.Question);
        }

        step.Status = AITaskStatus.Failed;
        return true;
    }

    private async Task<string[]> ProblemsAsync(AITask task, TaskStep step)
    {
        var list = new List<string>();
        var ctx = verifyContext!;
        foreach (var name in step.TargetModels)
        {
            var node = ModelLookup.Find(ctx, task.AppId, step.TargetType, name);
            if (node is null)
            {
                list.Add($"{name}: MODEL_NOT_FOUND");
                continue;
            }

            var problems = await GetProblems.Execute(ctx, node);
            //门槛只认阻塞项：ERROR与MODEL_NOT_FOUND；WARN(生成代码冗余等产物)不阻塞步骤完成，专家经get_model_problems工具结果仍可见
            foreach (var p in problems.Where(p => p.IsError))
                list.Add($"{name}: ERROR {p.Message} @ {p.Position}");
        }

        return [.. list];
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

    /// <summary>确定性校验：连续编号、拓扑有序(Enum→Entity→Service→View)、每步批次非空、targetType限于v1编辑域</summary>
    private static bool ValidatePlan(List<TaskStep> plan)
    {
        var lastRank = -1;
        for (var i = 0; i < plan.Count; i++)
        {
            if (plan[i].Index != i)
                return false;
            // v1编辑域：枚举/实体/服务/视图；工作流与报表等域外类型直接拒绝
            if (plan[i].TargetType is not (ModelType.Enum or ModelType.Entity or ModelType.Service or ModelType.View))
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
        ModelType.Entity => 1,
        ModelType.Service => 2,
        ModelType.Enum => 0,
        ModelType.View => 3,
        _ => 3,
    };

    /// <summary>三处提示词共用的应用引用句：能解析名称时以"名称(AppId)"呈现并要求模型面向人文本沿用该形式(技能脚本appId参数仍用括号内原值)；解析不到名称(如未注入verifyContext)退裸ID旧句式</summary>
    private string AppRefSentence(AITask task)
    {
        var name = verifyContext?.DesignTree.FindApplicationNode(task.AppId)?.Model.Name;
        return string.IsNullOrWhiteSpace(name)
            ? $"目标应用ID：{task.AppId}——所有技能脚本的appId参数一律用此值，禁止猜测。"
            : $"目标应用：{name}({task.AppId})——技能脚本的appId参数一律用括号内原值{task.AppId}，禁止猜测；面向人的文本(结果摘要/验收步骤/提问)提及应用时一律写作\"{name}({task.AppId})\"，不得写裸ID。";
    }

    private string BuildPlanPrompt(AITask task, int attempt) =>
        $"{AppRefSentence(task)}\n\n请为任务[{task.Title}](标签{task.Tag})产出执行计划JSON数组。\n\n## 设计文档\n{task.Description}" +
        (attempt == 0
            ? ""
            : "\n\n上一次Plan未通过确定性校验(要求：targetType仅限Enum/Entity/Service/View、连续编号、Enum→Entity→Service→View拓扑有序、每步targetModels非空)，工作流/报表等域外模型请剔除并说明，然后严格按规则重出。");

    private string BuildStepPrompt(AITask task, TaskStep step)
    {
        var done = string.Join("；", task.Plan!
            .Where(s => s.Status == AITaskStatus.Done && s.Index != step.Index)
            .SelectMany(s => s.TargetModels));
        return $"完成本步骤：{step.TargetType} {string.Join(", ", step.TargetModels)}({(step.IsNew ? "新建" : "修改")})。" +
               $"\n\n{AppRefSentence(task)}" +
               $"\n\n## 总体设计\n{task.Description}" +
               $"\n\n## 本步要点\n{step.DesignPoints}" +
               $"\n\n## 已完成产物\n{(done.Length == 0 ? "(无，本步为首步)" : done)}";
    }

    private string BuildClosingPrompt(AITask task)
    {
        var done = string.Join("；", task.Plan!.SelectMany(s => s.TargetModels));
        return
            $"任务[{task.Title}]全部步骤已完成(产物：{done})。{AppRefSentence(task)}请按规范产出收尾摘要：Feature列产物清单与各步结果；BugFix对照期望行为复核并写明人工验收步骤。";
    }

    private void Report(AITask task, string message) => Progress?.Invoke(task, message);
}