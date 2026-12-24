using System.Net.Sockets;
using AppBoxCore;
using AppBoxDesign;
using AppBoxDesign.AI;
using Microsoft.Agents.AI;
using NUnit.Framework;
using NUnit.Framework.Interfaces;

namespace Tests.AI;

/// <summary>
/// L1真LLM集成层(Category=LLM)：默认CI经双闸门自动跳过——①APPBOX_AI_URL/APPBOX_AI_MODEL(可选KEY)环境变量未配置；
/// ②本机PostgreSQL(127.0.0.1:5432)不可达(设计树元数据底座)。满足后按需/夜间执行：
/// dotnet test Tests --filter "TestCategory=LLM"。
/// 六个用例：PM建卡/订单链路(含规划质量断言：秩非降+互引合批+域纪律)/待人工环/失败重试/提供者绑定(重建语义)/中断恢复。
/// 说明：checkout/staged用宽容桩(签出恒成功、暂存为进程内no-op——设计树即时可见)——真机验证重点是LLM编排与技能脚本闭环，
/// 服务端签入链路由AppStudio人工冒烟覆盖；断言只碰状态机与结构，不比对生成文本。
/// </summary>
[Category("LLM")]
[NonParallelizable]
internal sealed class AILiveIntegrationTest
{
    private string _dir = "";
    private LlmProviderRegistry _registry = null!;
    private SessionStore _sessions = null!;
    private JsonTaskStore _tasks = null!;
    private ExpertAgentFactory _factory = null!;
    private TaskWorkflow _workflow = null!;
    private DesignContext _context = null!;
    private DesignStore _designStore = null!;
    private int _appId;
    private bool _keepDir; //任一用例失败则保留temp现场(tasks.json+sessions)

    private const string OrderDesign =
        """
        目标模型清单：
        1. Enum OrderStatus 新建：Pending(待处理);Completed(已完成);Cancelled(已取消)
        2. Entity Order 新建：映射数据库→Default，主键OrderNo；OrderNo(String非空)、Amount(Decimal非空默认0)、Status(Enum引用OrderStatus)、Items(EntitySet指向OrderItem)
        3. Entity OrderItem 新建：映射数据库→Default，主键Id；Id(Int32非空默认0)、Quantity(Int32非空默认1)、Price(Decimal非空默认0)、Order(EntityRef指向Order)
        4. Service OrderService 新建：CreateOrder(插入订单与明细)、GetOrders(按状态查询)
        互相引用说明：Order与OrderItem为双向引用组，必须合入同一步。
        依赖顺序：OrderStatus → [Order+OrderItem] → OrderService
        """;

    [OneTimeSetUp]
    public async Task OneTimeSetup()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPBOX_AI_URL")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPBOX_AI_MODEL")))
        {
            Assert.Ignore("未配置APPBOX_AI_URL/APPBOX_AI_MODEL，跳过真LLM用例");
            return;
        }

        if (!IsPostgresReachable())
        {
            Assert.Ignore("本机PostgreSQL(127.0.0.1:5432)不可达，跳过真LLM用例");
            return;
        }

        try
        {
            _context = await DesignHelper.MockDesignContext();
        }
        catch (Exception e)
        {
            Assert.Ignore("设计会话底座不可用：" + e.Message);
            return;
        }

        //换成真实DesignStore宿主(AI Designer的角色)，并以宽容桩替换服务端依赖
        _designStore = new DesignStore(_context);
        _context.InitServices(_designStore, new PermissiveCheckoutService(), new InMemoryStagedService(),
            new MockMetaStoreService(), new MockPublishService());
        _appId = _context.GetApplications().FirstOrDefault(a => a.Name == "demo")?.Id ?? -1;
        if (_appId < 0)
        {
            Assert.Ignore("元数据库无可用应用，跳过");
            return;
        }

        _designStore.ActiveAppId.Value = _appId;

        _dir = Path.Combine(Path.GetTempPath(), "AppBoxAILive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        //注册表构造自动经环境变量种子default提供者(真端点)
        _registry = new LlmProviderRegistry(Path.Combine(_dir, "providers.json"));
        _sessions = new SessionStore(Path.Combine(_dir, "sessions"));
        _tasks = new JsonTaskStore(Path.Combine(_dir, "tasks.json"));
        //测试接缝：等价AIRuntime.Initialize但不启动Runner(用例手动驱动管道)，PM随接缝装配
        AIRuntime.InitializeForTests(_context, _registry, _sessions, _tasks);
        _factory = AIRuntime.Factory!;
        _workflow = AIRuntime.Workflow!;
    }

    [TearDown]
    public void KeepSceneOnFailure()
    {
        if (TestContext.CurrentContext.Result.Outcome.Status == TestStatus.Failed)
            _keepDir = true;
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        ProjectManagerAgent.Shutdown();
        AIRuntime.Shutdown();
        try
        {
            _context?.Dispose();
        }
        catch (Exception)
        {
            //落盘桩为no-op，释放Roslyn失败不影响用例结论
        }

        if (_dir.Length > 0 && !_keepDir)
        {
            try
            {
                Directory.Delete(_dir, true);
            }
            catch (IOException) { }
        }
        else if (_keepDir)
        {
            TestContext.Progress.WriteLine("L1失败留现场：" + _dir);
        }
    }

    private static bool IsPostgresReachable()
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync("127.0.0.1", 5432).Wait(1500) && client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private AITask NewTask(string description, AITaskTag tag = AITaskTag.Feature) =>
        new()
        {
            Title = "L1-" + tag + "-" + Guid.NewGuid().ToString("N")[..6], Description = description, Tag = tag,
            AppId = _appId, Status = AITaskStatus.Doing //模拟看板派单：ExecuteAsync仅执行Doing任务
        };

    #region ====用例1：PM建卡====

    [Test]
    [CancelAfter(300_000)]
    public async Task PM_CreatesFeatureCard_FromRequirementChat()
    {
        var agent = ProjectManagerAgent.Agent;
        var session = await agent.CreateSessionAsync();
        await agent.RunAsync(
            "请为下面的需求创建看板任务卡(不需要再向我确认，直接建卡)：实现订单模块——状态枚举OrderStatus(待处理/已完成/已取消)，" +
            "实体Order(OrderNo/Amount/Status)与OrderItem(Quantity/Price，与Order双向引用)，服务OrderService提供CreateOrder与GetOrders。",
            session);

        var cards = await _tasks.QueryAsync(null, _appId);
        Assert.That(cards, Is.Not.Empty, "PM应调用CreateTask落一张Todo卡");
        var card = cards[^1];
        Assert.That(card.Status, Is.EqualTo(AITaskStatus.Todo));
        Assert.That(card.AppId, Is.EqualTo(_appId));
        Assert.That(card.Description, Does.Contain("Order").IgnoreCase);
    }

    #endregion

    #region ====用例2/3：规划质量+订单全链路====

    [Test]
    [CancelAfter(900_000)]
    public async Task OrderCard_FullChain_PlanQualityAndModelsCreated()
    {
        var task = NewTask(OrderDesign);
        await _tasks.UpsertAsync(task);

        var status = await _workflow.RunAsync(task, TestContext.CurrentContext.CancellationToken);
        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(AITaskStatus.Done), task.Result ?? task.Question ?? "");
            Assert.That(task.Plan, Is.Not.Null & Has.Count.GreaterThanOrEqualTo(2));
            Assert.That(task.Plan!.All(s => s.Status == AITaskStatus.Done), Is.True);
            //域纪律：全部步骤在v1编辑域内
            Assert.That(task.Plan.All(s => s.TargetType is ModelType.Enum or ModelType.Entity or ModelType.Service),
                Is.True);
            //拓扑：Enum先于Entity先于Service(rank非降由管道校验保证，这里复核实际产物)
            var ranks = task.Plan.Select(s => TypeRank(s.TargetType)).ToList();
            for (var i = 1; i < ranks.Count; i++)
                Assert.That(ranks[i], Is.GreaterThanOrEqualTo(ranks[i - 1]), "步骤秩非降");
            //互引合批：Order与OrderItem须进步
            Assert.That(task.Plan.Any(s => s.TargetModels.Contains("Order") && s.TargetModels.Contains("OrderItem")),
                Is.True, "双向引用实体应合入同一步");
            //工作区实况：模型真实落地
            Assert.That(FindModelName(ModelType.Enum, "OrderStatus"), Is.True);
            Assert.That(FindModelName(ModelType.Entity, "Order"), Is.True);
            Assert.That(FindModelName(ModelType.Entity, "OrderItem"), Is.True);
            Assert.That(FindModelName(ModelType.Service, "OrderService"), Is.True);
            Assert.That(task.TouchedModels, Is.Not.Empty);
            Assert.That(task.Result, Is.Not.Empty);
        });
    }

    private static int TypeRank(ModelType type) => type switch
    {
        ModelType.Enum => 0,
        ModelType.Entity => 1,
        ModelType.Service => 2,
        _ => 3,
    };

    private bool FindModelName(ModelType type, string name) =>
        _context.DesignTree.FindModelRootNode(_appId, type)?
            .GetAllModelNodes().Any(n => string.Equals(n.Model.Name, name, StringComparison.OrdinalIgnoreCase)) ??
        false;

    #endregion

    #region ====用例4：待人工环====

    [Test]
    [CancelAfter(600_000)]
    public async Task AskHuman_WaitingThenResume()
    {
        var task = NewTask(
            "目标模型清单：Entity Coupon 新建，字段 Code(String非空)、MaxUse(整数)。\n" +
            "说明：MaxUse 的业务上限策略未定(可能1也可能不限)，落地该字段前必须先ask_human确认取值，不要自行假设。");
        await _tasks.UpsertAsync(task);

        var status = await _workflow.RunAsync(task, TestContext.CurrentContext.CancellationToken);
        if (status == AITaskStatus.Done)
        {
            Assert.Warn("LLM未触发提问直接完成，用例降级通过(待人工链路仍需人工抽查)");
            return;
        }

        Assert.That(status, Is.EqualTo(AITaskStatus.WaitingForHuman));
        Assert.That(task.Reason, Is.EqualTo(WaitReason.Choice));
        Assert.That(task.Question, Is.Not.Empty);

        //模拟看板处置：写回答并拖回Doing，再走Resume续跑
        task.PendingAnswer = "上限取1";
        task.Status = AITaskStatus.Doing;
        await _tasks.UpsertAsync(task);
        var resumed =
            await _workflow.ResumeAsync(task, task.PendingAnswer, TestContext.CurrentContext.CancellationToken);
        Assert.That(resumed, Is.EqualTo(AITaskStatus.Done));
        Assert.That(task.PendingAnswer, Is.Null);
    }

    #endregion

    #region ====用例5：失败重试====

    [Test]
    [CancelAfter(600_000)]
    public async Task Failure_ThenRetryResumesFromFailedStep()
    {
        //构造必败设计：服务引用不存在实体Ghost(Roslyn诊断必报错，且服务专家被纪律约束不得自造实体)
        var task = NewTask(
            "目标模型清单：Entity Widget 新建：Name(String非空)。\nService WidgetService 新建：ListGhost 方法返回 Ghost 实体集合(实体清单中未提供Ghost)。\n" +
            "依赖：Widget → WidgetService");
        await _tasks.UpsertAsync(task);

        var first = await _workflow.RunAsync(task, TestContext.CurrentContext.CancellationToken);
        Assert.That(first, Is.EqualTo(AITaskStatus.Failed).Or.EqualTo(AITaskStatus.WaitingForHuman),
            "缺上游时应失败或转人工，不得假完成");
        if (first == AITaskStatus.WaitingForHuman)
        {
            Assert.That(task.Reason, Is.EqualTo(WaitReason.Choice));
            return; //ask_human路径已由用例4覆盖续跑，此处验证拦截即达标
        }

        //失败留痕：Plan若已生成(规划层拦截除外)应有步骤级失败标记；已成功步骤保持Done
        if (task.Plan is { } plan)
        {
            Assert.That(plan.Any(s => s.Status == AITaskStatus.Failed), Is.True, "失败轮应留步骤级标记");
            Assert.That(plan.Any(s => s.Status == AITaskStatus.Done), Is.True, "首个实体步应已完成");
        }

        //修正设计后拖回重试：设计已换旧计划作废，重新规划应走通
        task.Description = OrderDesign;
        task.Plan = null;
        task.Result = null;
        task.Attempt = 0;
        task.Status = AITaskStatus.Doing;
        await _tasks.UpsertAsync(task);
        var second = await _workflow.RunAsync(task, TestContext.CurrentContext.CancellationToken);
        Assert.That(second, Is.EqualTo(AITaskStatus.Done), task.Result ?? task.Question ?? "");
    }

    #endregion

    #region ====用例6：提供者绑定(重建语义，不发起真实网络请求)====

    [Test]
    public void ProviderBinding_ChangeRebuildsAgentSingleton()
    {
        _registry.Register(new LlmProviderConfig
        {
            Name = "probe", Url = "http://127.0.0.1:9/v1", ApiKey = "none", Model = "probe-model",
        });
        var before = _factory.Get(ExpertKind.Entity);
        _registry.Bind("Entity", "probe");
        try
        {
            var after = _factory.Get(ExpertKind.Entity);
            Assert.That(after, Is.Not.SameAs(before), "改绑定应弃缓存重建");
            //默认解析路径仍可用(不联网)：default端点配置的客户端可构造
            Assert.That(_registry.GetChatClient(null), Is.Not.Null);
        }
        finally
        {
            _registry.Bind("Entity", _registry.DefaultName);
        }
    }

    #endregion

    #region ====用例7：中断恢复====

    [Test]
    [CancelAfter(900_000)]
    public async Task Interrupt_ThenResumeKeepsDoneSteps()
    {
        var task = NewTask(OrderDesign);
        await _tasks.UpsertAsync(task);

        using var cts = new CancellationTokenSource();
        var progressLog = new List<string>();

        void OnProgress(AITask t, string msg)
        {
            lock (progressLog)
            {
                progressLog.Add(msg);
            }

            //进入第二步(实体步)即中断，模拟切应用/关机
            if (msg.StartsWith("步骤2", StringComparison.Ordinal))
                cts.Cancel();
        }

        _workflow.Progress += OnProgress;
        AITaskStatus first;
        try
        {
            first = await _workflow.RunAsync(task, cts.Token);
        }
        finally
        {
            _workflow.Progress -= OnProgress;
        }

        if (first != AITaskStatus.Doing)
        {
            //模型步数太少或首轮过快跑完，未及在步骤中途取消——降级放行(恢复语义由失败重试用例兜底)
            Assert.Warn($"未在步骤2前完成中断(首轮返回{first})，中断恢复断言降级");
            return;
        }

        lock (progressLog)
        {
            progressLog.Clear();
        }

        var second = await _workflow.RunAsync(task, TestContext.CurrentContext.CancellationToken);
        var restartFrom = 0;
        lock (progressLog)
        {
            //进度消息格式：步骤N/M：Type names…；取第二次运行里首个步骤号(个位够用)
            var s = progressLog.FirstOrDefault(m => m.StartsWith("步骤", StringComparison.Ordinal));
            if (s is { Length: > 2 } && char.IsAsciiDigit(s[2]))
                restartFrom = (int)char.GetNumericValue(s[2]);
        }

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.EqualTo(AITaskStatus.Done), task.Result ?? task.Question ?? "");
            Assert.That(restartFrom, Is.GreaterThanOrEqualTo(2), "第二次运行应从首个非Done步骤(≥2)续跑，不重做已成功步骤");
        });
    }

    #endregion

    #region ====宽容桩====

    private sealed class PermissiveCheckoutService : ICheckoutService
    {
        public Task<Dictionary<string, CheckoutInfo>> LoadAllAsync() =>
            Task.FromResult(new Dictionary<string, CheckoutInfo>());

        public Task<CheckoutResult> CheckoutAsync(IList<CheckoutInfo> info) =>
            Task.FromResult(new CheckoutResult(true));
    }

    private sealed class InMemoryStagedService : IStagedService
    {
        public Task<StagedItems> LoadStagedAsync() => Task.FromResult(new StagedItems([]));

        public Task DownloadCodeAsync(Stream toStream, ModelId modelId) => Task.CompletedTask;

        public Task SaveFolderAsync(ModelFolder folder) => Task.CompletedTask;

        public Task SaveModelAsync(ModelBase model) => Task.CompletedTask;

        public Task SaveCodeAsync(ModelId modelId, Stream code) => Task.CompletedTask;

        public Task DeleteModelAsync(ModelId modelId) => Task.CompletedTask;
    }

    #endregion
}