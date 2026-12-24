using AppBoxCore;
using AppBoxDesign.Diagram;
using PixUI;

namespace AppBoxDesign.Workflow;

internal sealed class HumanActionEditor : ListEditorBase<HumanAction>
{
    internal static EditorFactory Factory => (_, prop) =>
        new(new HumanActionEditor(prop), VerticalAlignment.Top);

    public HumanActionEditor(IDiagramProperty propertyItem) :
        base(propertyItem, a => a.Name) { }

    private ActivityDesigner ActivityDesigner => (ActivityDesigner)PropertyItem.DiagramItem;
    private HumanNode HumanNode => (HumanNode)ActivityDesigner.Node;

    protected override async void OnAdd()
    {
        State<string> actionName = "";
        var result = await Window.ShowTextInputDialogAsync("Add HumanAction", "Name:", actionName);
        if (result != DialogResult.OK)
            return;

        //判断名称是否已存在
        if (HumanNode.Actions.Any(t => t.Name == actionName.Value))
        {
            Window.NotifyError( $"Action already exists: {actionName.Value}");
            return;
        }

        //如果是单人活动,同步模型添加ConditionLink
        if (HumanNode is SingleHumanNode)
        {
            var link = new FlowLink() { Title = actionName.Value };
            HumanNode.ResultConditions.Add(link);
        }

        DataSources.Add(new HumanAction() { Name = actionName.Value });
        RefreshDataSources();
    }

    protected override async void OnEdit()
    {
        if (SelectedIndex.Value < 0)
            return;
        var action = DataSources[SelectedIndex.Value];
        State<string> actionName = action.Name;
        var result = await Window.ShowTextInputDialogAsync("Edit HumanAction", "Name:", actionName);
        if (result != DialogResult.OK)
            return;

        if (action.Name == actionName.Value)
            return;

        //判断名称是否已存在
        if (HumanNode.Actions.Any(t => t.Name == actionName.Value))
        {
            Window.NotifyError( $"Action already exists: {actionName.Value}");
            return;
        }

        //如果是单人活动,同步更新FlowLink和Action的名称
        if (HumanNode is SingleHumanNode)
        {
            var link = HumanNode.ResultConditions.Single(t => t.Title == action.Name);
            link.Title = actionName.Value;
        }

        action.Name = actionName.Value;
        //TODO: should repaint target ActivityConnection
    }

    protected override void OnRemove()
    {
        if (SelectedIndex.Value < 0)
            return;
        var action = DataSources[SelectedIndex.Value];

        //TODO: 多人活动需要判断删除的有没有在ResultConditions的表达式内引用到，有引用则不允许删除

        if (HumanNode is SingleHumanNode)
        {
            //找到对应的ConditionLink
            var link = HumanNode.ResultConditions.Single(t => t.Title == action.Name);
            //从现有的连接线查找，从画布中移除
            var connections = ActivityDesigner.Surface!.GetConnections().Cast<ActivityConnection>();
            var connection = connections.SingleOrDefault(t => t.Link == link);
            connection?.Remove();
            //从ResultConditions中删除Link
            HumanNode.ResultConditions.Remove(link);
        }

        //从HumanActions中删除
        RemoveSelected();
    }
}