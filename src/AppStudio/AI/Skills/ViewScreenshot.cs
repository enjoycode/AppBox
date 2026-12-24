using System.Reflection;
using System.Text;
using System.Text.Json;
using AppBoxCore;
using Microsoft.Extensions.AI;
using PixUI;
using PixUI.Platform.Headless;

namespace AppBoxDesign.AI;

/// <summary>
/// 视图无头截图/布局助手：复用BuildViewPreview编译管线产出临时装配体，经共用ViewAssemblyLoader(可回收ALC)
/// 加载并实例化widget，宿主进HeadlessApplication离屏渲染至失效队列安静后编码WebP(截图)或遍历运行期widget树
/// 提取布局文本(布局)。全程在调用线程(后台执行器线程)完成、不触碰UI线程；与主屏渲染并发安全的前提——
/// 渲染路径共享态已按作用域隔离：PaintContext每应用一份、AffectsByRelayout每失效队列一份、SKPaint共享画笔每线程一份(见AGENTS.md)。
/// 无头渲染无后端服务：视图内服务调用取不到数据属正常，截图/布局仅供布局结构自检。
/// </summary>
internal static class ViewScreenshot
{
    private const int MaxPumpFrames = 8; //首帧+级联失效的渲染帧数上限，防异常视图不死循环
    private const int MaxLayoutNodes = 1000; //布局树节点上限，防病态视图产出超大文本

    /// <summary>无头截图：视图模型编译并无头渲染为WebP字节(供take_screenshot工具)</summary>
    internal static Task<byte[]> CaptureAsync(ModelNode modelNode, int width, int height, int quality = 80)
        => RunHeadlessAsync(modelNode, width, height, (app, _) => app.Window.CaptureWebp(quality));

    /// <summary>无头布局树：视图模型编译并渲染后遍历布局完成后的运行期widget树产出布局文本(供get_view_layout工具)</summary>
    internal static Task<string> CaptureLayoutAsync(ModelNode modelNode)
        => RunHeadlessAsync(modelNode, 1024, 768, (_, widget) => BuildLayoutTree(widget));

    private static async Task<T> RunHeadlessAsync<T>(ModelNode modelNode, int width, int height,
        Func<HeadlessApplication, Widget, T> inspect)
    {
        if (Render.Backend is null)
            throw new InvalidOperationException("渲染后端未初始化，无法无头截图");

        var asmData = await BuildViewPreview.Execute(modelNode);
        var loader = new ViewAssemblyLoader();
        try
        {
            var asm = loader.LoadViewAssembly(asmData);
            //与DesktopPreviewer同款类型定位与实例化：静态Preview()优先，否则构造器
            var widgetTypeName = $"{modelNode.AppNode.Model.Name}.Views.{modelNode.Label.Value}";
            var widgetType = asm.GetType(widgetTypeName)
                             ?? throw new Exception($"找不到视图widget类型: {widgetTypeName}");

            Widget widget;
            var previewMethod = widgetType.GetMethod("Preview", BindingFlags.Static | BindingFlags.Public);
            widget = previewMethod != null
                ? (Widget)previewMethod.Invoke(null, null)!
                : (Widget)Activator.CreateInstance(widgetType)!;

            var app = HeadlessApplication.Run(() => widget, width, height);
            try
            {
                for (var i = 0; i < MaxPumpFrames && app.Pump(); i++) { } //渲染至失效队列安静

                return inspect(app, widget);
            }
            finally
            {
                app.Dispose(); //连带释放widget树，解除对临时程序集类型的引用
            }
        }
        finally
        {
            loader.Unload(); //可回收ALC：引用解除后由GC回收临时程序集
        }
    }

    /// <summary>遍历运行期widget树产出布局文本：每节点一行=缩进+类型名+DebugLabel+运行期X/Y/W/H(布局完成后的LayoutBounds)。
    /// 未实体化节点(如虚拟化列表视口外)bounds全零属运行期实况，可据此发现挤占/溢出等结构异常。</summary>
    private static string BuildLayoutTree(Widget root)
    {
        var sb = new StringBuilder();
        AppendLayout(root, 0, sb, MaxLayoutNodes);
        return sb.ToString();
    }

    private static void AppendLayout(Widget widget, int depth, StringBuilder sb, int budget)
    {
        if (budget <= 0)
        {
            sb.Append(Indent(depth)).Append("...节点数达上限，截断\n");
            return;
        }

        var b = widget.LayoutBounds;
        sb.Append(Indent(depth))
            .Append(widget.GetType().Name);
        if (!string.IsNullOrEmpty(widget.DebugLabel))
            sb.Append("[").Append(widget.DebugLabel).Append("]");
        sb.Append(" (").Append(Fmt(b.X)).Append(",").Append(Fmt(b.Y))
            .Append(" ").Append(Fmt(b.Width)).Append("x").Append(Fmt(b.Height)).Append(")\n");
        var children = new List<Widget>();
        var visitor = new CollectChildrenVisitor(children);
        widget.VisitChildren(ref visitor);
        foreach (var child in children)
            AppendLayout(child, depth + 1, sb, budget - 1);
    }

    private static string Indent(int depth)
        => string.Concat(Enumerable.Repeat(" ", Math.Max(0, depth * 2)));

    private static string Fmt(float v) => ((int)Math.Round(v)).ToString();

    private readonly struct CollectChildrenVisitor : IChildrenVisitor
    {
        private readonly List<Widget> _children;
        public CollectChildrenVisitor(List<Widget> children) => _children = children;

        public bool Visit(Widget child)
        {
            _children.Add(child);
            return false;
        }
    }
}

/// <summary>视图自检工具共享入参解析：appId/viewName必填；仅代码视图。</summary>
internal static class ViewSelfCheck
{
    public static (ModelNode? Node, string? Error) Resolve(DesignContext ctx, AIFunctionArguments arguments)
    {
        if (!TryGetInt(arguments, "appId", out var appId) || !TryGetString(arguments, "viewName", out var viewName))
            return (null, "ERROR: 参数缺失或非法，需appId(integer)/viewName(string)");
        var node = ModelLookup.Find(ctx, appId, ModelType.View, viewName);
        if (node is null)
            return (null, "NOT_FOUND View." + viewName);
        if (((ViewModel)node.Model).ViewType != ViewModelType.PixUICodeView)
            return (null, "UNSUPPORTED " + viewName + "(仅支持代码视图，Live视图暂不支持)");
        return (node, null);
    }

    public static bool TryGetInt(AIFunctionArguments arguments, string key, out int value)
    {
        value = 0;
        if (!arguments.TryGetValue(key, out var v) || v is null)
            return false;
        if (v is int i)
        {
            value = i;
            return true;
        }

        if (v is long l && l is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)l;
            return true;
        }

        if (v is double d && d is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)d;
            return true;
        }

        if (v is string s && int.TryParse(s, out var p))
        {
            value = p;
            return true;
        }

        if (v is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out var ji))
            {
                value = ji;
                return true;
            }

            if (je.ValueKind == JsonValueKind.String && int.TryParse(je.GetString(), out var js))
            {
                value = js;
                return true;
            }
        }

        return false;
    }

    public static bool TryGetString(AIFunctionArguments arguments, string key, out string value)
    {
        value = "";
        if (!arguments.TryGetValue(key, out var v))
            return false;
        switch (v)
        {
            case string s when s.Length > 0:
                value = s;
                return true;
            case JsonElement je when je.ValueKind == JsonValueKind.String && je.GetString() is { Length: > 0 } js:
                value = js;
                return true;
            default:
                return false;
        }
    }
}

/// <summary>视图布局自检工具(仅View专家挂载)：无头渲染视图模型，返回运行期布局树(每节点类型+X/Y/W/H)。
/// 类基AIFunction：结果原样保留、不经AIFunctionFactory的object返回JSON序列化(那会JsonElement化)，
/// 一般自检首选——轻量、无图片传输。</summary>
internal sealed class ViewLayoutFunction(DesignContext ctx) : AIFunction
{
    public override string Name => "get_view_layout";

    public override string Description =>
        "AppBox视图运行期布局自检：get_view_layout将视图模型编译并无头渲染，返回运行期布局树(每节点一行：类型+DebugLabel+X/Y/W/H)。写完视图后做结构自检用；无头渲染无服务数据，布局为空属正常——只检结构不检数据。Use when structurally verifying a rendered PixUI code view without image transfer.";

    public override JsonElement JsonSchema => Schema;

    private static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            appId = new { type = "integer", description = "应用ID" },
            viewName = new { type = "string", description = "视图名" },
        },
        required = new[] { "appId", "viewName" },
    });

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var (node, error) = ViewSelfCheck.Resolve(ctx, arguments);
        if (error is not null)
            return error;
        try
        {
            return await ViewScreenshot.CaptureLayoutAsync(node!);
        }
        catch (Exception ex)
        {
            return "CAPTURE_FAILED " + node!.Label.Value + ": " + ex.Message;
        }
    }
}

/// <summary>视图截图工具(仅View专家挂载)：无头渲染返回WebP图片(DataContent)。
/// 美化类需求或布局存疑时在get_view_layout之后可选调用；结果经ScreenshotRelayChatClient中转input_image给模型。</summary>
internal sealed class ViewScreenshotFunction(DesignContext ctx) : AIFunction
{
    public override string Name => "take_screenshot";

    public override string Description =>
        "AppBox视图无头截图：take_screenshot将视图模型编译并无头渲染为图片返回(无需打开设计器/预览面板)，用于美化类需求或布局存疑时的视觉自检，在get_view_layout之后可选调用。Use when visually verifying a rendered PixUI code view.";

    public override JsonElement JsonSchema => Schema;

    private static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            appId = new { type = "integer", description = "应用ID" },
            viewName = new { type = "string", description = "视图名" },
            width = new { type = "integer", description = "视口宽(缺省1024)" },
            height = new { type = "integer", description = "视口高(缺省768)" },
        },
        required = new[] { "appId", "viewName" },
    });

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var (node, error) = ViewSelfCheck.Resolve(ctx, arguments);
        if (error is not null)
            return error;
        var width = ViewSelfCheck.TryGetInt(arguments, "width", out var w) ? w : 1024;
        var height = ViewSelfCheck.TryGetInt(arguments, "height", out var h) ? h : 768;
        try
        {
            return new DataContent(await ViewScreenshot.CaptureAsync(node!, width, height), "image/webp");
        }
        catch (Exception ex)
        {
            return "CAPTURE_FAILED " + node!.Label.Value + ": " + ex.Message;
        }
    }
}