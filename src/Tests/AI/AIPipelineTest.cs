using System.Runtime.CompilerServices;
using System.Text.Json;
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
        var preDone = new AITask { Title = "前置已毕", Status = AITaskStatus.Done, Id = 1 };
        var preBusy = new AITask { Title = "前置未完", Status = AITaskStatus.Doing, Id = 2 };
        var snapshot = new Dictionary<int, AITask> { [preDone.Id] = preDone, [preBusy.Id] = preBusy };

        var task = new AITask { Title = "T" };
        Assert.That(TaskTransitions.DependenciesSatisfied(task, snapshot, out _), Is.True, "无依赖直接放行");

        task.DependsOn.Add(preDone.Id);
        Assert.That(TaskTransitions.DependenciesSatisfied(task, snapshot, out _), Is.True, "Done前序放行");

        task.DependsOn.Add(preBusy.Id);
        Assert.That(TaskTransitions.DependenciesSatisfied(task, snapshot, out var missing), Is.False);
        Assert.That(missing, Is.EquivalentTo(new[] { "前置未完" }), "仅列出未满足前序");

        task.DependsOn.Add(999); //不存在的前序编号：等效前序已删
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

        Assert.Multiple(() =>
        {
            Assert.That(a.Id, Is.EqualTo(1), "存储在首次保存时赋号");
            Assert.That(b.Id, Is.EqualTo(2), "全局递增");
        });

        var app7 = await _tasks.QueryAsync(null, 7);
        Assert.That(app7.Select(t => t.Title), Is.EquivalentTo(new[] { "A" }));
        Assert.That((await _tasks.QueryAsync(AITaskStatus.Todo, 8)), Has.Count.EqualTo(1));
        Assert.That(await _tasks.GetAsync(a.Id), Is.Not.Null);
        Assert.That(eventCount, Is.EqualTo(2));

        Assert.That(await _tasks.DeleteAsync(b.Id), Is.True);
        Assert.That(await _tasks.DeleteAsync(999), Is.False);
        Assert.That(eventCount, Is.EqualTo(3), "删除也触发Changed");

        //重开实例模拟进程重启：数据来自tasks.json
        var reopened = new JsonTaskStore(Path.Combine(_dir, "tasks.json"));
        var all = await reopened.QueryAsync();
        Assert.That(all, Has.Count.EqualTo(1));
        Assert.That(all[0].Title, Is.EqualTo("A"));
        Assert.That(all[0].UpdatedAt, Is.GreaterThanOrEqualTo(all[0].CreatedAt));
    }

    [Test]
    public async Task Store_IdAndModelIdRoundTrip()
    {
        var dep = 12345;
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

    [Test]
    public async Task Store_IdNeverReusedAfterDelete()
    {
        var a = new AITask { Title = "A", AppId = 7 };
        var b = new AITask { Title = "B", AppId = 7 };
        await _tasks.UpsertAsync(a);
        await _tasks.UpsertAsync(b);
        Assert.That(b.Id, Is.EqualTo(2));

        await _tasks.DeleteAsync(b.Id); //删除最大号后重开实例再建卡：计数器已持久化，应得3而非2
        var reopened = new JsonTaskStore(Path.Combine(_dir, "tasks.json"));
        var c = new AITask { Title = "C", AppId = 7 };
        await reopened.UpsertAsync(c);
        Assert.That(c.Id, Is.EqualTo(3), "编号永不复用：防会话文件与聊天@指向串号");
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
            Assert.That(task.Summary, Is.EqualTo("SUMMARY"), "Done摘要=收尾Result压平");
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
        Assert.That(task.Summary, Is.EqualTo("重试次数耗尽"), "Failed摘要=Result压平");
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
        Assert.That(task.Summary, Does.Contain("boom"), "待人工摘要=问题压平");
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

    #region ====TaskSummary卡片摘要====

    [Test]
    public void Summary_FromGoal_ExtractsSectionOnly()
    {
        var doc = """
                  # 目标
                  实现**库存管理**的基础数据结构，是后续卡的前置依赖。

                  | 模型 | 类型 |
                  |------|------|

                  ## 目标模型清单
                  - Product(Entity)

                  ## 命名规范
                  - 大驼峰
                  """;
        Assert.That(TaskSummary.FromGoal(doc), Is.EqualTo("实现库存管理的基础数据结构，是后续卡的前置依赖。"));
    }

    [Test]
    public void Summary_FromGoal_EmptyWithoutGoalSection()
    {
        Assert.That(TaskSummary.FromGoal("## 复现步骤\n- 打开页面"), Is.Empty, "BugFix文档无目标小节保持空白");
    }

    [Test]
    public void Summary_FromText_SkipsNoiseAndTruncates()
    {
        var text = "```\n忽略\n```\n| a | b |\n|---|---|\n" + string.Concat(Enumerable.Repeat("长", 300));
        var result = TaskSummary.FromText(text);
        Assert.Multiple(() =>
        {
            Assert.That(result.Length, Is.EqualTo(TaskSummary.MaxLength + 1), "截断至上限+省略号");
            Assert.That(result.EndsWith("…"), Is.True);
            Assert.That(result, Does.Not.Contain("|"), "表格行不入摘要");
            Assert.That(result, Does.Not.Contain("忽略"), "围栏内容不入摘要");
        });
    }

    [Test]
    public void Summary_For_SelectsByStatus()
    {
        var task = new AITask { Description = "# 目标\n目标内容" };
        Assert.That(TaskSummary.For(task), Is.EqualTo("目标内容"), "Todo取目标");
        task.Status = AITaskStatus.WaitingForHuman;
        task.Question = "**问题**正文";
        Assert.That(TaskSummary.For(task), Is.EqualTo("问题正文"), "待人工取问题");
        task.Status = AITaskStatus.Done;
        task.Result = "## 结果\n结果正文";
        Assert.That(TaskSummary.For(task), Is.EqualTo("结果正文"), "Done取结果");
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

    [Test]
    public void SessionStoreArchive_RenamesAndKeepsContent()
    {
        //重置会话：归档为{sessionId}-{时间戳}.json留存——原文件消失不再被读入，内容不丢；无旧会话归档返回null
        var agent = new ChatClientAgent(new ScriptedChatClient(_ => "OK"), new ChatClientAgentOptions { Name = "T" });
        var path = Path.Combine(_dir, "sessions", "pm-chat-1.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"conversationId": "conv_archive1"}""");

        Assert.That(_sessions.SessionExists("pm-chat-1"), Is.True, "写入现行会话后应存在");
        var archived = _sessions.ArchiveSession("pm-chat-1");

        Assert.That(archived, Does.StartWith("pm-chat-1-"), "应返回带时间戳的归档文件名");
        Assert.That(_sessions.SessionExists("pm-chat-1"), Is.False, "归档后现行会话应不存在");
        Assert.That(File.Exists(path), Is.False, "原会话文件应已不在");
        Assert.That(File.ReadAllText(Path.Combine(_dir, "sessions", archived!)), Does.Contain("conv_archive1"),
            "归档内容应留存不丢");
        Assert.That(_sessions.LoadAsync(agent, "pm-chat-1").GetAwaiter().GetResult(), Is.Null, "归档后按原sessionId不应再读入");
        Assert.That(_sessions.ArchiveSession("pm-chat-1"), Is.Null, "无旧会话归档应返回null");
    }

    [Test]
    public void SessionStoreListAndRestoreArchives()
    {
        //历史列表与恢复：ListArchives只列本sessionId的归档件且按时间降序(时间戳取自文件名)；
        //RestoreArchive先把现行会话归档留存，再把选中归档改回现行会话
        var dir = Path.Combine(_dir, "sessions");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "pm-chat-1.json"), """{"v": "current"}""");
        File.WriteAllText(Path.Combine(dir, "pm-chat-1-20260101-010101.json"), """{"v": "old1"}""");
        File.WriteAllText(Path.Combine(dir, "pm-chat-1-20260102-010101.json"), """{"v": "old2"}""");
        File.WriteAllText(Path.Combine(dir, "pm-chat-2-20260101-010101.json"), """{"v": "other"}""");
        File.WriteAllText(Path.Combine(dir, "tasks.json"), "{}"); //非会话文件不应混入

        var archives = _sessions.ListArchives("pm-chat-1");

        Assert.That(archives, Has.Count.EqualTo(2), "应只列本会话的归档件");
        Assert.That(archives[0].FileName, Is.EqualTo("pm-chat-1-20260102-010101.json"), "较新归档应排前");
        Assert.That(archives[0].ArchivedAt, Is.EqualTo(new DateTime(2026, 1, 2, 1, 1, 1)), "时间戳应从文件名解析");

        var ok = _sessions.RestoreArchive("pm-chat-1", "pm-chat-1-20260102-010101.json");

        Assert.That(ok, Is.True, "恢复应成功");
        Assert.That(File.ReadAllText(Path.Combine(dir, "pm-chat-1.json")), Does.Contain("old2"), "归档内容应成为现行会话");
        Assert.That(File.Exists(Path.Combine(dir, "pm-chat-1-20260102-010101.json")), Is.False, "被恢复的归档件应已不在");
        Assert.That(File.Exists(Path.Combine(dir, "pm-chat-1-20260101-010101.json")), Is.True, "其余归档应保留");
        var after = _sessions.ListArchives("pm-chat-1");
        Assert.That(after, Has.Count.EqualTo(2), "恢复时的现行会话应已自动归档留存(old1+刚才的current)");
        Assert.That(after[0].ArchivedAt, Is.GreaterThan(archives[1].ArchivedAt), "刚归档的现行会话应排最前");
        Assert.That(_sessions.RestoreArchive("pm-chat-1", "not-exist.json"), Is.False, "恢复不存在的归档应返回false");
        Assert.That(_sessions.RestoreArchive("pm-chat-1", "../evil.json"), Is.False, "含路径分隔符的归档文件名应被拒绝");
    }

    [Test]
    public void SessionStoreFirstUserMessage_UsedAsDefaultDisplaySource()
    {
        //默认显示名来源：读stateBag第一条非空user text并trim；归档列表同样携带；坏档回退null
        var dir = Path.Combine(_dir, "sessions");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "pm-chat-1.json"),
            """{"stateBag":{"InMemoryChatHistoryProvider":{"messages":[{"role":"assistant","contents":[{"$type":"text","text":"ignored"}]},{"role":"user","contents":[{"$type":"text","text":"  你好，帮我设计订单模块  "}]}]}}}""");
        File.WriteAllText(Path.Combine(dir, "pm-chat-1-20260101-010101.json"),
            """{"stateBag":{"InMemoryChatHistoryProvider":{"messages":[{"role":"user","contents":[{"$type":"text","text":"库存报表"}]}]}}}""");

        Assert.That(_sessions.GetFirstUserMessage("pm-chat-1"), Is.EqualTo("你好，帮我设计订单模块"),
            "应读第一条非空用户文本并trim");
        var archives = _sessions.ListArchives("pm-chat-1");
        Assert.That(archives[0].FirstUserMessage, Is.EqualTo("库存报表"), "归档列表应携带首条用户消息");

        File.WriteAllText(Path.Combine(dir, "pm-chat-1-20260102-010101.json"), "{bad");
        var after = _sessions.ListArchives("pm-chat-1");
        Assert.That(after[0].FirstUserMessage, Is.Null, "坏档应回退null");
        Assert.That(after[1].FirstUserMessage, Is.EqualTo("库存报表"), "其余归档不受坏档影响");
    }

    [Test]
    public void SessionStoreArchive_CarriesTitleAndFirstUserMessageTogether()
    {
        //手动名称与首条用户消息并存：列表同时携带，界面按 手动名称 > 首条消息 > 时间戳 取主标题
        var dir = Path.Combine(_dir, "sessions");
        Directory.CreateDirectory(dir);
        var named = "pm-chat-1-20260101-010101.json";
        File.WriteAllText(Path.Combine(dir, named),
            """{"stateBag":{"InMemoryChatHistoryProvider":{"messages":[{"role":"user","contents":[{"$type":"text","text":"首条消息"}]}]}}}""");

        Assert.That(_sessions.RenameArchive("pm-chat-1", named, "手动名称"), Is.True, "重命名应成功");
        var archives = _sessions.ListArchives("pm-chat-1");
        Assert.That(archives[0].Title, Is.EqualTo("手动名称"), "应携带手动名称");
        Assert.That(archives[0].FirstUserMessage, Is.EqualTo("首条消息"),
            "有手动名称时仍应携带首条消息供清除名称后回退");
    }

    [Test]
    public void SessionStoreDeleteArchive_RemovesFileAndMetadata()
    {
        //删除归档：归档件与显示名旁路文件一并删除；不属于该会话/不存在/路径非法返回false
        var dir = Path.Combine(_dir, "sessions");
        Directory.CreateDirectory(dir);
        var name = "pm-chat-1-20260101-010101.json";
        File.WriteAllText(Path.Combine(dir, name), "{}");
        File.WriteAllText(Path.Combine(dir, name + ".meta"), """{"title":"x"}""");
        File.WriteAllText(Path.Combine(dir, "pm-chat-2-20260101-010101.json"), "{}");

        Assert.That(_sessions.DeleteArchive("pm-chat-1", "pm-chat-2-20260101-010101.json"), Is.False,
            "不能删除其他会话的归档");
        Assert.That(_sessions.DeleteArchive("pm-chat-1", "../evil.json"), Is.False, "非法路径应被拒绝");
        Assert.That(_sessions.DeleteArchive("pm-chat-1", name), Is.True, "删除应成功");
        Assert.That(File.Exists(Path.Combine(dir, name)), Is.False, "归档件应已删除");
        Assert.That(File.Exists(Path.Combine(dir, name + ".meta")), Is.False, "旁路文件应一并删除");
        Assert.That(_sessions.DeleteArchive("pm-chat-1", name), Is.False, "重复删除应返回false");
        Assert.That(File.Exists(Path.Combine(dir, "pm-chat-2-20260101-010101.json")), Is.True,
            "其他会话归档不受影响");
    }

    [Test]
    public void SessionStoreArchiveTitle_UsesSidecarAndFallsBackToTimestamp()
    {
        //显示名重命名：旁路.meta保存标题，不改归档文件名；旧归档无旁路文件时Title为null(界面回退时间戳)；
        //空标题删除旁路文件；坏旁路文件回退null；恢复归档后清理其旁路文件
        var dir = Path.Combine(_dir, "sessions");
        Directory.CreateDirectory(dir);
        var named = "pm-chat-1-20260102-010101.json";
        var legacy = "pm-chat-1-20260101-010101.json";
        File.WriteAllText(Path.Combine(dir, named), """{"v": "named"}""");
        File.WriteAllText(Path.Combine(dir, legacy), """{"v": "legacy"}""");

        Assert.That(_sessions.RenameArchive("pm-chat-1", named, "  订单需求  "), Is.True, "重命名应成功");
        Assert.That(File.Exists(Path.Combine(dir, named + ".meta")), Is.True, "显示名应写入旁路.meta而非改归档名");
        Assert.That(File.ReadAllText(Path.Combine(dir, named + ".meta")), Does.Contain("订单需求"),
            "旁路文件应保存标题");

        var archives = _sessions.ListArchives("pm-chat-1");
        Assert.That(archives[0].Title, Is.EqualTo("订单需求"), "列表应读出trim后的显示名");
        Assert.That(archives[1].Title, Is.Null, "无旁路文件的旧归档应回退null");

        Assert.That(_sessions.RenameArchive("pm-chat-1", named, "  "), Is.True, "空标题应视为清除显示名");
        Assert.That(File.Exists(Path.Combine(dir, named + ".meta")), Is.False, "清除显示名应删除旁路文件");

        File.WriteAllText(Path.Combine(dir, legacy + ".meta"), """{"title": """);
        Assert.That(_sessions.ListArchives("pm-chat-1")[1].Title, Is.Null, "坏旁路文件应回退null");

        var tooLong = string.Concat(Enumerable.Repeat("x", SessionStore.MaxArchiveTitleLength + 1));
        Assert.That(_sessions.RenameArchive("pm-chat-1", named, tooLong), Is.False, "超长显示名应被拒绝");
        Assert.That(_sessions.RenameArchive("pm-chat-1", "pm-chat-1-20990101-010101.json", "x"), Is.False,
            "不存在的归档应拒绝重命名");
        Assert.That(_sessions.RenameArchive("pm-chat-2", named, "x"), Is.False, "不能重命名其他会话的归档");

        Assert.That(_sessions.RestoreArchive("pm-chat-1", legacy), Is.True, "恢复应成功");
        Assert.That(File.Exists(Path.Combine(dir, legacy + ".meta")), Is.False, "恢复后应清理旁路文件");
    }

    [Test]
    public void SessionReplayParse_MapsEntriesAndSkipsNoise()
    {
        //回放解析：user/assistant文本、reasoning(thinking)、functionCall(参数保留原始JsonElement)映射为条目；
        //tool结果、未知$type、坏条目与contents非数组的消息跳过；无存档/坏JSON返回空列表且不删文件；提供者键名不硬编码
        var path = Path.Combine(_dir, "sessions", "pm-chat-9.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
                                {
                                  "stateBag": {
                                    "InMemoryChatHistoryProvider": {
                                      "messages": [
                                        { "role": "user", "contents": [ { "$type": "text", "text": "你好" } ] },
                                        { "role": "assistant", "contents": [
                                            { "$type": "reasoning", "text": "思考中", "additionalProperties": {} },
                                            { "$type": "functionCall", "name": "QueryTasks", "arguments": { "page": 1, "tag": "Feature" }, "informationalOnly": true, "callId": "c1" } ] },
                                        { "role": "tool", "contents": [ { "$type": "functionResult", "result": "ok", "callId": "c1" } ] },
                                        { "role": "assistant", "contents": [ { "$type": "text", "text": "答复" } ] },
                                        { "role": "user", "contents": [ { "$type": "unknownKind", "text": "x" }, "garbage", { "$type": "text" } ] },
                                        { "role": "assistant", "contents": "not-an-array" }
                                      ]
                                    }
                                  }
                                }
                                """);

        var entries = SessionReplay.ParseHistory(_sessions.ReadHistory("pm-chat-9"));

        Assert.That(entries, Has.Count.EqualTo(4), "tool结果/未知类型/坏条目应跳过");
        Assert.That(entries[0], Is.EqualTo(new ReplayUser("你好")));
        Assert.That(entries[1], Is.EqualTo(new ReplayAiText("思考中", Thinking: true)));
        var call = (ReplayAiFunctionCall)entries[2];
        Assert.That(call.Name, Is.EqualTo("QueryTasks"));
        Assert.That(call.Arguments!["page"], Is.InstanceOf<JsonElement>(), "参数应保留原始JsonElement形态(与在线路径一致)");
        Assert.That(((JsonElement)call.Arguments["page"]).GetInt32(), Is.EqualTo(1));
        Assert.That(((JsonElement)call.Arguments["tag"]).GetString(), Is.EqualTo("Feature"));
        Assert.That(entries[3], Is.EqualTo(new ReplayAiText("答复", Thinking: false)));

        //提供者键名不硬编码：stateBag下任意含messages数组的提供者对象均可识别
        File.WriteAllText(Path.Combine(_dir, "sessions", "pm-chat-10.json"),
            """{ "stateBag": { "SomeFutureProvider": { "messages": [ { "role": "user", "contents": [ { "$type": "text", "text": "x" } ] } ] } } }""");
        Assert.That(SessionReplay.ParseHistory(_sessions.ReadHistory("pm-chat-10")),
            Is.EqualTo(new List<ReplayEntry> { new ReplayUser("x") }), "提供者键名演进不应影响识别");

        //无存档与坏JSON：返回空列表且不删除文件(回放只读，坏档留待LoadAsync自愈)
        Assert.That(_sessions.ReadHistory("pm-chat-none"), Is.Empty, "无存档应返回空列表");
        var badPath = Path.Combine(_dir, "sessions", "pm-chat-11.json");
        File.WriteAllText(badPath, "not-json{{{");
        Assert.That(_sessions.ReadHistory("pm-chat-11"), Is.Empty, "坏JSON应返回空列表");
        Assert.That(File.Exists(badPath), Is.True, "回放读取不应删除坏档");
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