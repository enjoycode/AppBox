using AppBoxCore;
using AppBoxDesign.AI;
using PixUI;

namespace AppBoxDesign;

internal sealed class DesignerPad : View
{
    public DesignerPad(DesignContext designContext)
    {
        _designContext = designContext;
        DesignStore.TreeController.SelectionChanged += OnTreeSelectionChanged;
        DesignStore.DesignerController.TabAdded += OnDesignerOpened;
        DesignStore.DesignerController.TabClosed += OnDesignerClosed;

        FillColor = Colors.White;

        Child = new IfConditional(_isOpenedAnyDesigner,
            () => new TabView<DesignNode>(DesignStore.DesignerController, BuildTab, BuildBody, true, 40)
            {
                SelectedTabColor = Colors.White,
                TabBarBgColor = new Color(0xFFF3F3F3)
            },
            () => new Center { Child = new Text("Welcome to AppBox!") });
    }

    private readonly DesignContext _designContext;
    private DesignStore DesignStore => (DesignStore)_designContext.DesignUIService;
    private readonly State<bool> _isOpenedAnyDesigner = false;

    private static Widget BuildTab(DesignNode node, State<bool> isSelected)
    {
        var textColor = isSelected.ToComputed(s => s ? Theme.FocusedColor.Value : Colors.Black);
        return new Text(node.Label) { TextColor = textColor };
    }

    private Widget BuildBody(DesignNode node)
    {
        if (node.Type == DesignNodeType.ModelNode)
        {
            var modelNode = (ModelNode)node;
            switch (modelNode.ModelType)
            {
                case ModelType.Entity:
                    var entityDesigner = new EntityDesigner(_designContext, modelNode);
                    node.Designer = entityDesigner;
                    return entityDesigner;
                case ModelType.View:
                    var viewModel = (ViewModel)modelNode.Model;
                    if (viewModel.ViewType == ViewModelType.PixUICodeView)
                    {
                        var viewDesigner = new CodeViewDesigner(_designContext, modelNode);
                        node.Designer = viewDesigner;
                        return viewDesigner;
                    }

                    if (viewModel.ViewType == ViewModelType.PixUILiveView)
                    {
                        var viewDesigner = new LiveViewDesigner(_designContext, modelNode);
                        node.Designer = viewDesigner;
                        return viewDesigner;
                    }

                    throw new Exception("暂不支持的视图模型类型");
                case ModelType.Service:
                    var designer = new ServiceDesigner(_designContext, modelNode);
                    node.Designer = designer;
                    return designer;
                case ModelType.Report:
                    var reportDesigner = new ReportDesigner(_designContext, modelNode);
                    node.Designer = reportDesigner;
                    return reportDesigner;
                case ModelType.Workflow:
                    var workflowDesigner = new WorkflowDesigner(_designContext, modelNode);
                    node.Designer = workflowDesigner;
                    return workflowDesigner;
                case ModelType.Enum:
                    var enumDesigner = new EnumDesigner(_designContext, modelNode);
                    node.Designer = enumDesigner;
                    return enumDesigner;
            }
        }

        if (node is AIDesignerNode)
        {
            var aiDesigner = new AppDesigner(_designContext);
            node.Designer = aiDesigner;
            return aiDesigner;
        }

        if (node is DependencyNode)
        {
            var dependencyDesigner = new DependencyDesigner(_designContext);
            node.Designer = dependencyDesigner;
            return dependencyDesigner;
        }

        return new Container()
        {
            Padding = EdgeInsets.All(10),
            FillColor = Colors.White,
            Child = new Text(node.Label),
        };
    }

    private void OnDesignerOpened(DesignNode node)
    {
        _isOpenedAnyDesigner.Value = DesignStore.DesignerController.Count > 0;
    }

    private void OnDesignerClosed(DesignNode node)
    {
        _isOpenedAnyDesigner.Value = DesignStore.DesignerController.Count > 0;
        node.Designer?.OnClose();
        node.Designer = null;
        if (node.Type == DesignNodeType.ModelNode)
        {
            var modelNode = (ModelNode)node;
            if (modelNode.ModelType is ModelType.Service or ModelType.View)
            {
                var docId = modelNode.RoslynDocumentId!;
                var workspace = _designContext.Workspace;
                if (workspace.IsDocumentOpen(docId))
                    workspace.CloseDocument(docId);
            }
        }
    }

    private void OnTreeSelectionChanged()
    {
        var currentNode = DesignStore.TreeController.FirstSelectedNode;
        if (currentNode is { Data: ModelNode })
        {
            DesignStore.OpenOrActiveDesigner(currentNode.Data, null);
        }
    }
}