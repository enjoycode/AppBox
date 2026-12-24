using AppBoxDesign.AI;
using PixUI;

namespace AppBoxDesign;

/// <summary>
/// 设置面板(AI部分)：LLM提供者管理(注册/设默认/删除) + Agent绑定(PM与各ExpertKind→提供者)。
/// 全部改动经AIRuntime.Providers即时生效：providers.json落盘、绑定变更触发AgentBindingChanged重建对应单例。
/// </summary>
internal sealed class SettingsPad : View
{
    public SettingsPad()
    {
        _body = new Column(HorizontalAlignment.Left, 10);
        Child = new Container
        {
            Padding = EdgeInsets.All(15),
            Child = _body,
        };
        Rebuild();
    }

    private readonly Column _body;

    //配置面懒建注册表：AI Designer未打开也可管理(AIRuntime.Providers惰性创建，仅落盘不组装)
    private static LlmProviderRegistry Providers => AIRuntime.Providers;

    private static readonly string[] AgentKeys = ["PM", .. Enum.GetNames<ExpertKind>()];

    private void Rebuild()
    {
        var children = _body.Children;
        children.Clear();

        children.Add(new Text("LLM Providers") { FontSize = 15f });
        children.Add(new Text($"默认提供者：{Providers.DefaultName}") { FontSize = 12f, TextColor = Colors.Gray });
        foreach (var config in Providers.List())
            children.Add(BuildProviderRow(config));
        children.Add(new Button("Add Provider", MaterialIcons.Add) { OnTap = _ => ShowEditor(null) });

        children.Add(new Text("Agent Bindings") { FontSize = 15f });
        children.Add(new Text("点选即为该Agent绑定提供者，立即生效(重建对应单例，会话不丢)") { FontSize = 11f, TextColor = Colors.Gray });
        foreach (var key in AgentKeys)
            children.Add(BuildBindingRow(key));
    }

    private Widget BuildProviderRow(LlmProviderConfig config)
    {
        var isDefault = string.Equals(Providers.DefaultName, config.Name, StringComparison.OrdinalIgnoreCase);

        var info = new Column(HorizontalAlignment.Left, 2);
        info.Children.Add(
            new Text(isDefault ? $"{config.Name}（默认） · {config.Model}" : $"{config.Name} · {config.Model}")
            {
                FontSize = 13f
            });
        info.Children.Add(new Text(config.Url) { FontSize = 11f, TextColor = Colors.Gray, MaxLines = 1 });

        var actions = new Row(VerticalAlignment.Middle, 8);
        if (!isDefault)
            actions.Children.Add(new Button("设默认") { OnTap = _ => Run(() => Providers.SetDefault(config.Name)) });
        actions.Children.Add(new Button("编辑") { OnTap = _ => ShowEditor(config) });
        actions.Children.Add(new Button("删除") { OnTap = _ => DeleteProvider(config) });

        var row = new Column(HorizontalAlignment.Left, 4);
        row.Children.Add(info);
        row.Children.Add(actions);
        return row;
    }

    private Widget BuildBindingRow(string agentKey)
    {
        var current = Providers.GetBinding(agentKey);
        var row = new Row(VerticalAlignment.Middle, 6);
        row.Children.Add(new Text(agentKey) { FontSize = 12f, Width = 90 });
        foreach (var provider in Providers.List())
        {
            var bound = string.Equals(provider.Name, current, StringComparison.OrdinalIgnoreCase);
            var button = new Button(bound ? $"✓ {provider.Name}" : provider.Name);
            if (!bound)
            {
                var captured = agentKey;
                var target = provider.Name;
                button.OnTap = _ => Run(() => Providers.Bind(captured, target));
            }

            row.Children.Add(button);
        }

        return row;
    }

    private async void DeleteProvider(LlmProviderConfig config)
    {
        var result = await Window.ShowConfirmDialogAsync("删除提供者", $"确定删除 {config.Name} ？");
        if (result == DialogResult.OK)
            Run(() => Providers.Unregister(config.Name));
    }

    private void ShowEditor(LlmProviderConfig? editing)
    {
        State<string> name = editing?.Name ?? string.Empty;
        State<string> url = editing?.Url ?? string.Empty;
        State<string> apiKey = editing?.ApiKey ?? "local";
        State<string> model = editing?.Model ?? string.Empty;

        Window.ShowDialog(editing is null ? "添加提供者" : "编辑提供者",
            _ => new Container
            {
                Padding = EdgeInsets.All(20),
                Child = new Form
                {
                    LabelWidth = 60,
                    Children =
                    {
                        new FormItem("名称", new TextInput(name)),
                        new FormItem("URL", new TextInput(url)),
                        new FormItem("密钥", new TextInput(apiKey)),
                        new FormItem("模型", new TextInput(model)),
                    },
                },
            },
            dlg => new Container()
            {
                Height = Button.DefaultHeight + 10 + 10,
                Padding = EdgeInsets.All(10),
                Child = new Row(VerticalAlignment.Middle, 10)
                {
                    Children =
                    {
                        new Expanded(),
                        new Button("取消") { OnTap = _ => dlg.Close(DialogResult.Cancel) },
                        new Button("保存") { OnTap = _ => SaveEditor(dlg, name, url, apiKey, model) },
                    },
                }
            },
            new Size(340, 300));
    }

    private void SaveEditor(Dialog dlg, State<string> name, State<string> url, State<string> apiKey,
        State<string> model)
    {
        if (string.IsNullOrWhiteSpace(name.Value) || string.IsNullOrWhiteSpace(url.Value) ||
            string.IsNullOrWhiteSpace(model.Value))
        {
            Window.NotifyError( "名称/URL/模型不能为空");
            return;
        }

        Run(() => Providers.Register(new LlmProviderConfig
        {
            Name = name.Value.Trim(),
            Url = url.Value.Trim(),
            ApiKey = apiKey.Value.Trim(),
            Model = model.Value.Trim(),
        }));
        dlg.Close(DialogResult.OK);
    }

    /// <summary>注册表操作统一收口：成功即刷新界面，异常提示原因</summary>
    private void Run(Action action)
    {
        try
        {
            action();
            Rebuild();
        }
        catch (Exception e)
        {
            Window.NotifyError( e.Message);
        }
    }
}