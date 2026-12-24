using PixUI;

namespace AppBoxDesign.AI;

/// <summary>主菜单Apps首项“AI Designer”：单例节点+OpenOrActiveDesigner幂等激活(全局唯一，参照DependencyCommand)</summary>
internal sealed class AIDesignerCommand(DesignContext context) : DesignCommand(context)
{
    private AIDesignerNode? _node;

    public void Execute()
    {
        try
        {
            //AI六件套惰性组装(幂等，仅首次生效)：先接线再建节点——
            //AppDesigner子视图构造时需AIRuntime.Tasks/Workflow等就位；Runner自此开始轮询派工
            AIRuntime.Initialize(context);
            _node ??= new AIDesignerNode();
            DesignStore.OpenOrActiveDesigner(_node, null);
        }
        catch (Exception ex)
        {
            Context.HostWindow.NotifyError( $"无法打开AI Designer：{ex.Message}");
        }
    }
}
