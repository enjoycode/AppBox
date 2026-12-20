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
            _node ??= new AIDesignerNode();
            DesignStore.OpenOrActiveDesigner(_node, null);
        }
        catch (Exception ex)
        {
            Notification.Error($"无法打开AI Designer：{ex.Message}");
        }
    }
}
