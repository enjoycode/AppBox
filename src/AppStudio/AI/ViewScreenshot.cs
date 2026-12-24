using System.ComponentModel;
using System.Reflection;
using AppBoxCore;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using PixUI;
using PixUI.Platform.Headless;

namespace AppBoxDesign.AI;

/// <summary>
/// 视图无头截图助手：复用BuildViewPreview编译管线产出临时装配体，经共用ViewAssemblyLoader(可回收ALC)
/// 加载并实例化widget，宿主进HeadlessApplication离屏渲染至失效队列安静后编码WebP。
/// 全程在调用线程(后台执行器线程)完成、不触碰UI线程；与主屏渲染并发安全的前提——渲染路径共享态已按作用域隔离：
/// PaintContext每应用一份、AffectsByRelayout每失效队列一份、SKPaint共享画笔每线程一份。
/// 无头渲染无后端服务：视图内服务调用取不到数据属正常，截图仅供布局结构自检。
/// </summary>
internal static class ViewScreenshot
{
    private const int MaxPumpFrames = 8; //首帧+级联失效的渲染帧数上限，防异常视图不死循环

    public static async Task<byte[]> CaptureAsync(ModelNode modelNode, int width, int height, int quality = 80)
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
            widget.DebugLabel = asm.FullName;

            var app = HeadlessApplication.Run(() => widget, width, height);
            try
            {
                for (var i = 0; i < MaxPumpFrames && app.Pump(); i++) { } //渲染至失效队列安静

                return app.Window.CaptureWebp(quality);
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
}

/// <summary>视图截图技能：take_screenshot将视图模型编译并无头渲染为图片(DataContent)返回，
/// 经ScreenshotRelayChatClient以input_image中转给模型做视觉自检；无需打开设计器或预览面板</summary>
internal sealed class ViewScreenshotSkill(DesignContext ctx)
    : AgentClassSkill<ViewScreenshotSkill>(SkillArguments.Lenient)
{
    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("view-screenshot",
            "AppBox视图无头截图：take_screenshot将视图模型编译并无头渲染为图片返回(无需打开设计器/预览面板)，用于视图写完或修改后的视觉自检。Use when visually verifying a rendered PixUI code view.");

    protected override string Instructions =>
        "写完或修改视图后调用take_screenshot自检：传appId与视图名即可，视口宽高可省略(缺省1024x768)；" +
        "截图为无头渲染且无后端服务，数据为空属正常——只检布局结构不检数据内容；" +
        "返回错误文本时(模型不存在/编译失败/渲染失败)据此修复视图代码后重截，截图失败本身不阻塞交付。";

    [AgentSkillScript("take_screenshot")]
    public async Task<object?> TakeScreenshot([Description("应用ID")] int appId,
        [Description("视图名")] string viewName,
        [Description("视口宽(缺省1024)")] int width = 1024,
        [Description("视口高(缺省768)")] int height = 768)
    {
        var node = ModelLookup.Find(ctx, appId, ModelType.View, viewName);
        if (node is null)
            return $"NOT_FOUND View.{viewName}";
        if (((ViewModel)node.Model).ViewType != ViewModelType.PixUICodeView)
            return $"UNSUPPORTED {viewName}(仅支持代码视图截图，Live视图暂不支持)";

        try
        {
            var webp = await ViewScreenshot.CaptureAsync(node, width, height);
            //DataContent经run_skill_script结果原样保留(FunctionResultContent.Result=DataContent)，由ScreenshotRelayChatClient中转给模型
            return new DataContent(webp, "image/webp");
        }
        catch (Exception ex)
        {
            return $"CAPTURE_FAILED {viewName}: {ex.Message}";
        }
    }
}