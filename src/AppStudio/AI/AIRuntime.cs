namespace AppBoxDesign.AI;

/// <summary>
/// 静态组合根(见AGENTS.md“组合与文件布局”)：AppStudio启动时接线AI六件套——
/// LlmProviderRegistry(缺省提供者经环境变量种子，providers.json落盘) → SessionStore → JsonTaskStore
/// → ExpertAgentFactory(按挂载矩阵接技能库) → TaskWorkflow(注入verifyContext启用分步校验)
/// → BackgroundTaskRunner(currentAppProvider接DesignStore.ActiveAppId)。
/// Shutdown已由壳层挂接(AppStudio构造器经AppDomain.ProcessExit调用)，释放顺序：Runner→Factory→PM。
/// </summary>
internal static class AIRuntime
{
    public static LlmProviderRegistry? Providers { get; private set; }
    public static SessionStore? Sessions { get; private set; }
    public static JsonTaskStore? Tasks { get; private set; }
    public static ExpertAgentFactory? Factory { get; private set; }
    public static TaskWorkflow? Workflow { get; private set; }
    public static BackgroundTaskRunner? Runner { get; private set; }

    private static readonly Lock _lock = new();

    /// <summary>幂等：仅首次调用生效；由AppStudio构造时在InitServices之后调用</summary>
    public static void Initialize(DesignContext context)
    {
        lock (_lock)
        {
            if (Runner is not null)
                return;
            var designStore = (DesignStore)context.DesignUIService;
            Providers = new LlmProviderRegistry();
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

    /// <summary>停机顺序：先停执行器(取消执行中任务，卡片保持Doing)再释放工厂(技能Provider随之释放)</summary>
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
                Runner = null;
                Workflow = null;
                Factory = null;
                Tasks = null;
                Sessions = null;
                Providers = null;
            }
        }
    }
}
