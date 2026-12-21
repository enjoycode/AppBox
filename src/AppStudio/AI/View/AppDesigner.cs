using PixUI;

namespace AppBoxDesign.AI;

/// <summary>
/// AI Designer特殊节点(无模型，参照DependencyNode同款机制)：AIDesignerCommand持单例，
/// OpenOrActiveDesigner命中既有页签幂等激活——全进程仅允许一个“AI Designer”。
/// </summary>
internal sealed class AIDesignerNode : DesignNode
{
    public override DesignNodeType Type => DesignNodeType.ApplicationRoot; //与DependencyNode同款：暂用枚举占位，节点不入设计树
    public override State<string> Label { get; } = "AI Designer";
}

/// <summary>
/// AI设计面板容器(DesignerPad页签主体，参照DependencyDesigner)：
/// 顶部工具栏应用选择器=DesignStore.ActiveAppId的唯一写入方；
/// 上Expanded=TaskKanBanView，下固定高260=AIChatView(看板较宽优先横向展开)；
/// 切换应用先Detach看板/CancelRun聊天再以新appId重建。IDesigner成员空实现——内容不落模型存储。
/// </summary>
internal sealed class AppDesigner : View, IDesigner
{
    private const float CHAT_HEIGHT = 260f;

    private readonly DesignContext _designContext;
    private readonly Column _body = new();
    private TaskKanBanView? _kanban;
    private AIChatView? _chat;

    public AppDesigner(DesignContext designContext)
    {
        _designContext = designContext;
        FillColor = Colors.White;
        Child = _body;

        //无选择时默认取设计树首个应用
        if (DesignStore.ActiveAppId.Value is null)
            DesignStore.ActiveAppId.Value = _designContext.GetApplications()
                .OrderBy(a => a.Name).FirstOrDefault()?.Id;
        Rebuild();
    }

    private DesignStore DesignStore => (DesignStore)_designContext.DesignUIService;

    /// <summary>切换当前应用：唯一写ActiveAppId的入口(看板/聊天/后台派工随之联动)</summary>
    private void SwitchApp(int appId)
    {
        if (DesignStore.ActiveAppId.Value == appId)
            return;
        DesignStore.ActiveAppId.Value = appId;
        Rebuild();
    }

    private void Rebuild()
    {
        DetachChildren();
        _body.Children.Clear();
        _body.Children.Add(BuildToolbar());

        var appId = DesignStore.ActiveAppId.Value;
        if (appId is null)
        {
            _body.Children.Add(new Expanded(new Center
            {
                Child = new Text("暂无可用应用：请先在设计树创建应用，或刷新后重试") { TextColor = Colors.Gray },
            }));
            return;
        }

        _kanban = new TaskKanBanView(AIRuntime.Tasks!, appId.Value, _designContext);
        _chat = new AIChatView(appId.Value);
        _body.Children.Add(new Expanded(_kanban));
        _body.Children.Add(new Container
        {
            Height = CHAT_HEIGHT,
            Child = _chat,
        });
    }

    private Widget BuildToolbar()
    {
        var current = DesignStore.ActiveAppId.Value;
        var row = new Row(VerticalAlignment.Middle, 8);
        var apps = _designContext.GetApplications().OrderBy(a => a.Name).ToList();

        row.Children.Add(new Text("应用") { FontSize = 12f, TextColor = Colors.Gray });
        if (apps.Count == 0)
            row.Children.Add(new Text("(设计树暂无应用)") { FontSize = 12f, TextColor = Colors.Gray });
        foreach (var app in apps)
        {
            var appId = app.Id;
            var bound = current == appId;
            row.Children.Add(new Button(bound ? $"● {app.Name}" : app.Name)
            {
                FontSize = 12f,
                Enabled = !bound,
                OnTap = _ => SwitchApp(appId),
            });
        }
        row.Children.Add(new Expanded());
        if (current is { } id)
        {
            var name = apps.FirstOrDefault(a => a.Id == id)?.Name;
            row.Children.Add(new Text($"看板与聊天已绑定：{name ?? id.ToString()}") { FontSize = 12f });
        }
        return new Container
        {
            Height = 40,
            Padding = EdgeInsets.Only(12, 6, 12, 6),
            FillColor = new Color(0xFFF3F3F3),
            Child = row,
        };
    }

    private void DetachChildren()
    {
        _kanban?.Detach();
        _kanban = null;
        _chat?.CancelRun();
        _chat = null;
    }

    public Task SaveAsync() => Task.CompletedTask;

    public Task RefreshAsync()
    {
        Rebuild();
        return Task.CompletedTask;
    }

    public void GotoLocation(ILocation location)
    {
    }

    public void OnClose()
    {
        DetachChildren();
        //六件套随AI Designer页签关闭释放(Runner取消为fire-and-forget不阻塞UI)；
        //重开AI Designer经AIDesignerCommand→AIRuntime.Initialize惰性重组(幂等守卫在Runner位，关闭后自然放行)
        AIRuntime.Shutdown();
    }
}
