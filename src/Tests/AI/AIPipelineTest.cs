using System.Runtime.CompilerServices;
using AppBoxCore;
using AppBoxDesign.AI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using NUnit.Framework;

namespace Tests.AI;

/// <summary>
/// L0无头单元测试(真LLM不参与)：经LlmProviderRegistry.ChatClientFactory接缝注入脚本化IChatClient，
/// 覆盖TaskTransitions纯函数(白名单/依赖门控/删除守卫)、JsonTaskStore(持久化/过滤/事件)、
/// TaskWorkflow两级管道(Plan生成与重试/域外拒绝/步骤推进/断点续跑/Recovery/重试耗尽)。
/// </summary>
[TestFixture]
internal class AIPipelineTest
{
    private string _dir = "";
    private LlmProviderRegistry _registry = null!;
    private SessionStore _sessions = null!;
    private JsonTaskStore _tasks = null!;
    private ExpertAgentFactory _factory = null!;
    private TaskWorkflow _workflow = null!;
    private Func<string, string> _script = null!;
    private int _calls;

    [SetUp]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "AppBoxAITest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _calls = 0;
        _script = _ => "STEP_OK";
        var client = new ScriptedChatClient(p =>
        {
            _calls++;
            return _script(p);
        });
        _registry = new LlmProviderRegistry(Path.Combine(_dir, "providers.json"))
        {
            ChatClientFactory = _ => client,
        };
        _registry.Register(new LlmProviderConfig
        {
            Name = "default", Url = "http://localhost/test", ApiKey = "local", Model = "test-model",
        });
        _sessions = new SessionStore(Path.Combine(_dir, "sessions"));
        _tasks = new JsonTaskStore(Path.Combine(_dir, "tasks.json"));
        _factory = new ExpertAgentFactory(null!, _registry);
        _workflow = new TaskWorkflow(_tasks, _factory, _sessions);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            //忽略临时目录清理失败
        }
    }

    #region ====TaskTransitions纯函数====

    [TestCase(AITaskStatus.Todo, AITaskStatus.Doing, true)]
    [TestCase(AITaskStatus.Doing, AITaskStatus.Todo, true)]
    [TestCase(AITaskStatus.WaitingForHuman, AITaskStatus.Doing, true)]
    [TestCase(AITaskStatus.WaitingForHuman, AITaskStatus.Todo, true)]
    [TestCase(AITaskStatus.Failed, AITaskStatus.Doing, true)]
    [TestCase(AITaskStatus.Failed, AITaskStatus.Todo, true)]
    [TestCase(AITaskStatus.Todo, AITaskStatus.Todo, false)]
    [TestCase(AITaskStatus.Todo, AITaskStatus.WaitingForHuman, false)]
    [TestCase(AITaskStatus.Todo, AITaskStatus.Done, false)]
    [TestCase(AITaskStatus.Todo, AITaskStatus.Failed, false)]
    [TestCase(AITaskStatus.Doing, AITaskStatus.WaitingForHuman, false)]
    [TestCase(AITaskStatus.Doing, AITaskStatus.Done, false)]
    [TestCase(AITaskStatus.Doing, AITaskStatus.Failed, false)]
    [TestCase(AITaskStatus.WaitingForHuman, AITaskStatus.Failed, false)]
    [TestCase(AITaskStatus.WaitingForHuman, AITaskStatus.WaitingForHuman, false)]
    [TestCase(AITaskStatus.Done, AITaskStatus.Todo, false)]
    [TestCase(AITaskStatus.Done, AITaskStatus.Doing, false)]
    [TestCase(AITaskStatus.Failed, AITaskStatus.WaitingForHuman, false)]
    public void Transitions_WhitelistMatrix(AITaskStatus from, AITaskStatus to, bool allowed) =>
        Assert.That(TaskTransitions.IsAllowedTransition(from, to), Is.EqualTo(allowed));

    [Test]
    public void Transitions_DependenciesGate()
    {
        var preDone = new AITask { Title = "前置已毕", Status = AITaskStatus.Done };
        var preBusy = new AITask { Title = "前置未完", Status = AITaskStatus.Doing };
        var snapshot = new Dictionary<Guid, AITask> { [preDone.Id] = preDone, [preBusy.Id] = preBusy };

        var task = new AITask { Title = "T" };
        Assert.That(TaskTransitions.DependenciesSatisfied(task, snapshot, out _), Is.True, "无依赖直接放行");

        task.DependsOn.Add(preDone.Id);
        Assert.That(TaskTransitions.DependenciesSatisfied(task, snapshot, out _), Is.True, "Done前序放行");

        task.DependsOn.Add(preBusy.Id);
        Assert.That(TaskTransitions.DependenciesSatisfied(task, snapshot, out var missing), Is.False);
        Assert.That(missing, Is.EquivalentTo(new[] { "前置未完" }), "仅列出未满足前序");

        task.DependsOn.Add(Guid.NewGuid());
        Assert.That(TaskTransitions.DependenciesSatisfied(task, snapshot, out _), Is.False, "已删除前序视为满足，但busy仍拦截");
    }

    [TestCase(AITaskStatus.Todo, true)]
    [TestCase(AITaskStatus.Done, true)]
    [TestCase(AITaskStatus.Failed, true)]
    [TestCase(AITaskStatus.Doing, false)]
    [TestCase(AITaskStatus.WaitingForHuman, false)]
    public void Transitions_DeleteGuard(AITaskStatus status, bool allowed) =>
        Assert.That(TaskTransitions.CanDelete(new AITask { Status = status }), Is.EqualTo(allowed));

    #endregion

    #region ====JsonTaskStore====

    [Test]
    public async Task Store_Persist_Filter_AndEvents()
    {
        var eventCount = 0;
        _tasks.Changed += _ => eventCount++;

        var a = new AITask { Title = "A", AppId = 7 };
        var b = new AITask { Title = "B", AppId = 8 };
        await _tasks.UpsertAsync(a);
        await _tasks.UpsertAsync(b);

        var app7 = await _tasks.QueryAsync(null, 7);
        Assert.That(app7.Select(t => t.Title), Is.EquivalentTo(new[] { "A" }));
        Assert.That((await _tasks.QueryAsync(AITaskStatus.Todo, 8)), Has.Count.EqualTo(1));
        Assert.That(await _tasks.GetAsync(a.Id), Is.Not.Null);
        Assert.That(eventCount, Is.EqualTo(2));

        Assert.That(await _tasks.DeleteAsync(b.Id), Is.True);
        Assert.That(await _tasks.DeleteAsync(Guid.NewGuid()), Is.False);
        Assert.That(eventCount, Is.EqualTo(3), "删除也触发Changed");

        //重开实例模拟进程重启：数据来自tasks.json
        var reopened = new JsonTaskStore(Path.Combine(_dir, "tasks.json"));
        var all = await reopened.QueryAsync();
        Assert.That(all, Has.Count.EqualTo(1));
        Assert.That(all[0].Title, Is.EqualTo("A"));
        Assert.That(all[0].UpdatedAt, Is.GreaterThanOrEqualTo(all[0].CreatedAt));
    }

    [Test]
    public async Task Store_ModelIdAndGuidRoundTrip()
    {
        var dep = Guid.NewGuid();
        var task = new AITask { Title = "T", AppId = 1 };
        task.DependsOn.Add(dep);
        task.TouchedModels = [(ModelId)42L];
        await _tasks.UpsertAsync(task);

        var reopened = new JsonTaskStore(Path.Combine(_dir, "tasks.json"));
        var loaded = await reopened.GetAsync(task.Id);
        Assert.That(loaded, Is.Not.Null);
        Assert.That(loaded!.DependsOn, Is.EquivalentTo(new[] { dep }));
        Assert.That(loaded.TouchedModels!.Select(t => (long)t), Is.EquivalentTo(new long[] { 42 }));
    }

    #endregion

    #region ====TaskWorkflow状态机(脚本化ChatClient)====

    private static AITask NewDoingTask() =>
        new()
        {
            Title = "实现订单模块", Description = "设计文档", Tag = AITaskTag.Feature, AppId = 7, Status = AITaskStatus.Doing
        };

    private const string TwoStepPlan =
        "[{\"index\":0,\"targetType\":\"Enum\",\"targetModels\":[\"Gender\"],\"isNew\":true,\"designPoints\":\"枚举先行\"}," +
        "{\"index\":1,\"targetType\":\"Entity\",\"targetModels\":[\"Person\"],\"isNew\":true,\"designPoints\":\"字段引用Gender\"}]";

    [Test]
    public async Task Workflow_PlanThenSteps_AllDone()
    {
        _script = p => p.Contains("执行计划JSON数组") ? TwoStepPlan
            : p.Contains("收尾摘要") ? "SUMMARY"
            : "STEP_OK";
        var task = NewDoingTask();
        await _tasks.UpsertAsync(task);

        var status = await _workflow.RunAsync(task, default);
        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(AITaskStatus.Done));
            Assert.That(task.Status, Is.EqualTo(AITaskStatus.Done));
            Assert.That(task.Plan, Has.Count.EqualTo(2));
            Assert.That(task.Plan!.All(s => s.Status == AITaskStatus.Done), Is.True);
            Assert.That(task.Result, Is.EqualTo("SUMMARY"));
            Assert.That(_calls, Is.EqualTo(4), "plan1+步骤2+收尾1");
        });
        var reloaded = await _tasks.GetAsync(task.Id);
        Assert.That(reloaded!.Plan, Has.Count.EqualTo(2), "Plan随步骤推进持久化");
        Assert.That(Directory.GetFiles(Path.Combine(_dir, "sessions")), Has.Length.EqualTo(3), "主会话+两个步骤会话");
    }

    [Test]
    public async Task Workflow_PlanInvalidRetryThenValid()
    {
        var planTurns = 0;
        _script = p =>
        {
            if (p.Contains("执行计划JSON数组"))
                return ++planTurns == 1 ? "这不是JSON" : TwoStepPlan;
            return p.Contains("收尾摘要") ? "SUMMARY" : "STEP_OK";
        };
        var task = NewDoingTask();
        await _tasks.UpsertAsync(task);

        Assert.That(await _workflow.RunAsync(task, default), Is.EqualTo(AITaskStatus.Done));
        Assert.That(planTurns, Is.EqualTo(2), "校验不过重发一次后成功");
    }

    [Test]
    public async Task Workflow_PlanAlwaysInvalid_Failed()
    {
        _script = _ => "始终不是JSON";
        var task = NewDoingTask();
        await _tasks.UpsertAsync(task);

        Assert.That(await _workflow.RunAsync(task, default), Is.EqualTo(AITaskStatus.Failed));
        Assert.That(task.Result, Does.Contain("Plan校验未通过"));
        Assert.That(_calls, Is.EqualTo(3), "首发+重发2次");
    }

    [Test]
    public async Task Workflow_OutOfDomainPlan_Rejected()
    {
        var bad =
            "[{\"index\":0,\"targetType\":\"Workflow\",\"targetModels\":[\"Flow1\"],\"isNew\":true,\"designPoints\":\"域外\"}]";
        _script = _ => bad;
        var task = NewDoingTask();
        await _tasks.UpsertAsync(task);

        Assert.That(await _workflow.RunAsync(task, default), Is.EqualTo(AITaskStatus.Failed));
        Assert.That(task.Result, Does.Contain("Plan校验未通过"));
    }

    [Test]
    public async Task Workflow_AttemptExhausted_FailedWithoutLlmCall()
    {
        var task = NewDoingTask();
        task.Attempt = task.MaxAttempt;
        await _tasks.UpsertAsync(task);

        Assert.That(await _workflow.RunAsync(task, default), Is.EqualTo(AITaskStatus.Failed));
        Assert.That(task.Result, Does.Contain("重试次数耗尽"));
        Assert.That(_calls, Is.EqualTo(0));
    }

    [Test]
    public async Task Workflow_UnhandledException_RecoveryWaiting()
    {
        _script = _ => throw new InvalidOperationException("boom");
        var task = NewDoingTask();
        await _tasks.UpsertAsync(task);

        Assert.That(await _workflow.RunAsync(task, default), Is.EqualTo(AITaskStatus.WaitingForHuman));
        Assert.That(task.Reason, Is.EqualTo(WaitReason.Recovery));
        Assert.That(task.Question, Does.Contain("boom"));
    }

    [Test]
    public async Task Workflow_ResumeFromPausedStep_ConsumesAnswer()
    {
        _script = p => p.Contains("收尾摘要") ? "SUMMARY" : "ACK";
        var task = NewDoingTask();
        task.Plan =
        [
            new TaskStep { Index = 0, TargetType = ModelType.Entity, DesignPoints = "d0", Status = AITaskStatus.Doing },
            new TaskStep { Index = 1, TargetType = ModelType.Service, DesignPoints = "d1" },
        ];
        task.Plan[0].TargetModels.Add("Order");
        task.Plan[1].TargetModels.Add("Cancel");
        task.Reason = WaitReason.Choice;
        task.Question = "回滚走工作流还是同步?";
        task.PendingAnswer = "同步回滚";
        await _tasks.UpsertAsync(task);

        var status = await _workflow.ResumeAsync(task, "同步回滚", default);
        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(AITaskStatus.Done));
            Assert.That(task.PendingAnswer, Is.Null, "回答消费即清");
            Assert.That(task.Attempt, Is.EqualTo(0), "resume不计新一轮Attempt");
            Assert.That(task.Plan!.All(s => s.Status == AITaskStatus.Done), Is.True);
            Assert.That(_calls, Is.EqualTo(3), "当前步回答+下一步+收尾");
        });
    }

    [Test]
    public async Task Workflow_CancelledRound_KeepsStoreStateUntouched()
    {
        var cts = new CancellationTokenSource();
        _script = p =>
        {
            if (p.Contains("执行计划JSON数组"))
                return TwoStepPlan;
            cts.Cancel(); //步骤首轮即被拖卡取消
            return "STEP_OK";
        };
        var task = NewDoingTask();
        await _tasks.UpsertAsync(task);
        task.Status = AITaskStatus.Todo; //模拟用户已把卡拖回待办(共享活实例语义)
        await _tasks.UpsertAsync(task);

        var status = await _workflow.RunAsync(task, cts.Token);
        Assert.That(status, Is.EqualTo(AITaskStatus.Todo), "取消路径不回写覆盖看板状态");
    }

    #endregion

    [Test]
    public void SessionStoreLoadClearsLegacyResponseConversationId()
    {
        //根治回归：历史版本把响应ID(resp_...)当conversationId落盘，MAF据此previous_response_id续链并摘除本地历史；
        //读入时必须清理非conv_历史ID(否则引擎响应过期即永久404)；真实conv_会话ID原样保留。
        var agent = new ChatClientAgent(new ScriptedChatClient(_ => "OK"), new ChatClientAgentOptions { Name = "T" });
        var path = Path.Combine(_dir, "sessions", "legacy.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"conversationId": "resp_deadbeef0123456789"}""");

        var loaded = _sessions.LoadAsync(agent, "legacy").GetAwaiter().GetResult();
        Assert.That(loaded, Is.Not.Null, "历史形态会话应能读入");
        Assert.That((loaded as ChatClientAgentSession)?.ConversationId, Is.Null.Or.Empty, "resp_历史响应ID应被清理");

        File.WriteAllText(path, """{"conversationId": "conv_keep123"}""");
        var kept = _sessions.LoadAsync(agent, "legacy").GetAwaiter().GetResult();
        Assert.That((kept as ChatClientAgentSession)?.ConversationId, Is.EqualTo("conv_keep123"), "conv_会话ID应保留");
    }

    /// <summary>脚本化IChatClient桩：按最后一条用户消息文本路由固定应答；流式路径复用同一应答</summary>
    private sealed class ScriptedChatClient(Func<string, string> responder) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responder(LastUserText(messages)))));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }

        private static string LastUserText(IEnumerable<ChatMessage> messages)
        {
            var text = string.Empty;
            foreach (var message in messages)
            {
                if (message.Role != ChatRole.User)
                    continue;
                text = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
            }

            return text;
        }
    }
}