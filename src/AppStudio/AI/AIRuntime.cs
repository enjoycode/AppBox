namespace AppBoxDesign.AI;

/// <summary>
/// 静态组合根(见AGENTS.md“组合与文件布局”)：打开AI Designer首用时(AIDesignerCommand)惰性接线AI六件套——
/// LlmProviderRegistry(缺省提供者经环境变量种子，providers.json落盘) → SessionStore → JsonTaskStore
/// → ExpertAgentFactory(按挂载矩阵接技能库) → TaskWorkflow(注入verifyContext启用分步校验)
/// → BackgroundTaskRunner(currentAppProvider接DesignStore.ActiveAppId)。
/// 未打开过AI Designer则全程零成本；Shutdown随页签关闭触发(AppDesigner.OnClose)，释放顺序：Runner→Factory→PM，
/// 关闭后重开经Initialize惰性重组——生命周期与AI Designer页签严格同呼吸。
/// </summary>
internal static class AIRuntime
{
    private static LlmProviderRegistry? _providers;

    /// <summary>提供者注册表(配置面，懒建)：SettingsPad在未打开AI Designer时也可管理提供者与绑定(仅providers.json落盘，不组装Agent不启Runner)；正式组装与测试接缝均复用同一实例</summary>
    public static LlmProviderRegistry Providers
    {
        get
        {
            lock (_lock)
                return _providers ??= new LlmProviderRegistry();
        }
    }

    public static SessionStore? Sessions { get; private set; }
    public static JsonTaskStore? Tasks { get; private set; }
    public static ExpertAgentFactory? Factory { get; private set; }
    public static TaskWorkflow? Workflow { get; private set; }
    public static BackgroundTaskRunner? Runner { get; private set; }

    private static readonly Lock _lock = new();

    /// <summary>幂等：仅首次调用生效并启动Runner；由AIDesignerCommand在打开AI Designer前调用(InitServices之后任意时刻)</summary>
    public static void Initialize(DesignContext context)
    {
        lock (_lock)
        {
            if (Runner is not null)
                return;
            var designStore = (DesignStore)context.DesignUIService;
            //UI线程上下文：Initialize由AIDesignerCommand在UI线程调用，捕获供专家创建脚本编组DesignTree挂载
            TreeMount.UiContext = SynchronizationContext.Current;
            _ = Providers; //复用配置面可能已建的注册表(用户先在Settings里配过提供者则无损接管)
            Sessions = new SessionStore();
            Tasks = new JsonTaskStore();
            Factory = new ExpertAgentFactory(context, Providers);
            Workflow = new TaskWorkflow(Tasks, Factory, Sessions, context);
            Runner = new BackgroundTaskRunner(Tasks, Workflow, () => designStore.ActiveAppId.Value);
            Runner.Start();
            //PM单例装配：工具绑定注册表+当前应用解析器，会话按应用隔离(pm-chat-{appId})
            ProjectManagerAgent.Initialize(context);
        }
    }

    /// <summary>
    /// 测试接缝(L1无头真LLM用例，见Tests/AI/AILiveIntegrationTest)：接线同Initialize，
    /// 但不创建也不启动BackgroundTaskRunner(用例手动驱动管道)，持久化三件套由用例给定(临时目录)；
    /// 退出仍走Shutdown(Factory/PM随之释放)。
    /// </summary>
    internal static void InitializeForTests(DesignContext context, LlmProviderRegistry providers,
        SessionStore sessions, JsonTaskStore tasks)
    {
        lock (_lock)
        {
            _providers = providers;
            Sessions = sessions;
            Tasks = tasks;
            Factory = new ExpertAgentFactory(context, providers);
            Workflow = new TaskWorkflow(tasks, Factory, sessions, context);
            ProjectManagerAgent.Initialize(context);
        }
    }

    /// <summary>停机顺序：先停执行器(取消执行中任务，卡片保持Doing)再释放工厂(技能Provider随之释放)；
    /// 由AI Designer页签关闭触发，可重复调用/未初始化时no-op，释放后可再Initialize重组</summary>
    public static void Shutdown()
    {
        lock (_lock)
        {
            try
            {
                Runner?.Dispose();
                Factory?.Dispose();
                ProjectManagerAgent.Shutdown();
            }
            finally
            {
                TreeMount.UiContext = null; //停机清理：防止关闭后经陈旧上下文编组
                Runner = null;
                Workflow = null;
                Factory = null;
                Tasks = null;
                Sessions = null;
                _providers = null;
            }
        }
    }
}