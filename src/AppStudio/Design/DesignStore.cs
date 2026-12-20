using AppBoxClient.Live;
using AppBoxCore;
using AppBoxDesign.AI;
using PixUI;

namespace AppBoxDesign;

/// <summary>
/// 设计时全局状态
/// </summary>
internal sealed class DesignStore : IDesignUIService
{
    public DesignStore(DesignContext designContext)
    {
        _designContext = designContext;
        Commands = new Commands(designContext);

        //激活页签唯一同步点；ActiveAppId为纯计算派生(ToComputed)
        DesignerController.TabSelectChanged += _ => SyncActiveDesignNode();
        DesignerController.TabClosed += _ => SyncActiveDesignNode();
        ActiveAppId = ActiveDesignNode.ToComputed(n => n switch
        {
            ApplicationNode appNode => (int?)appNode.Model.Id,
            ModelNode modelNode => modelNode.AppNode.Model.Id,
            _ => null,
        });
    }

    private readonly DesignContext _designContext;

    public async Task LoadDesignTreeAsync()
    {
        TreeController.IsLoading = true;
        try
        {
            await _designContext.DesignTree.LoadAsync();
            TreeController.DataSource = _designContext.DesignTree.RootNodes;
        }
        catch (Exception ex)
        {
            Notification.Error($"Can't load design tree: {ex.Message}");
        }
        finally
        {
            TreeController.IsLoading = false;
        }
    }

    /// <summary>
    /// 仅用于导入更新应用时重新创建节点
    /// </summary>
    /// <param name="app"></param>
    internal void ClearAppNodeForReload(ApplicationNode app)
    {
        var oldAppTreeNode = TreeController.FindNode(n => n is ApplicationNode appNode && appNode.Id == app.Id)!;
        var parentNode = oldAppTreeNode.ParentNode;
        var index = oldAppTreeNode.Index;
        TreeController.RemoveNode(oldAppTreeNode);

        TreeController.InsertNode(app, parentNode, index, false);
    }

    #region ====State and Controllers====

    internal readonly Commands Commands;

    /// <summary>
    /// 当前选择的侧边栏
    /// </summary>
    public readonly State<SidePadType> ActiveSidePad = SidePadType.DesignTree;

    /// <summary>
    /// 模型树控制器
    /// </summary>
    internal readonly TreeController<DesignNode> TreeController = new();

    /// <summary>
    /// 设计器控制器
    /// </summary>
    internal readonly TabController<DesignNode> DesignerController = new(new List<DesignNode>());

    /// <summary>
    /// 中央区当前激活的设计器页签节点：本类内由TabSelectChanged/TabClosed同步(唯一命令式更新点)
    /// </summary>
    internal readonly State<DesignNode?> ActiveDesignNode = (DesignNode?)null;

    /// <summary>
    /// 当前应用(AI后台执行器据此派工)：从激活页签节点计算——AppDesigner取自身、
    /// 模型设计器取所属应用、非应用页签或无页签为null(不派工)
    /// </summary>
    internal readonly State<int?> ActiveAppId;

    private void SyncActiveDesignNode()
    {
        var index = DesignerController.SelectedIndex;
        ActiveDesignNode.Value = index >= 0 && index < DesignerController.Count
            ? DesignerController.GetAt(index)
            : null;
    }

    internal readonly TabController<string> BottomPadController =
        new(new List<string> { BottomPadNames.Problems, BottomPadNames.Usages });

    /// <summary>
    ///  问题列表控制器
    /// </summary>
    internal readonly DataGridController<IModelProblem> ProblemsController = new();

    /// <summary>
    /// 引用列表控制器
    /// </summary>
    internal readonly DataGridController<Reference> UsagesController = new();

    /// <summary>
    /// 当前选择的模型设计器
    /// </summary>
    internal IDesigner? ActiveDesigner
    {
        get
        {
            var selectedIndex = DesignerController.SelectedIndex;
            return selectedIndex < 0 ? null : DesignerController.GetAt(selectedIndex).Designer;
        }
    }

    #endregion

    #region ====Actions====

    /// <summary>
    /// 新建成功返回后刷新模型根节点或添加新建的节点
    /// </summary>
    internal void OnNewNode(NewNodeResult result)
    {
        //TODO:result.RootNodeId !=null 重新刷新模型根节点，因为可能被其他开发者改变过目录结构

        var newNode = TreeController.InsertNode(result.NewNode, result.ParentNode, result.InsertIndex, false /*不需要同步*/);
        TreeController.ExpandTo(newNode);
        TreeController.SelectNode(newNode);
    }

    internal void CloseAllDesignerByApp(int appId) =>
        DesignerController.RemoveAll(n => n is ModelNode modelNode && modelNode.Model.Id.AppId == appId);

    /// <summary>
    /// 删除成功返回后刷新
    /// </summary>
    internal void OnDeleteNode(TreeNode<DesignNode> node, string? modelRootNodeIdString)
    {
        // 移除选中节点打开的设计器
        if (node.Data is ApplicationNode appNode)
            CloseAllDesignerByApp(appNode.Model.Id);
        else
            DesignerController.Remove(node.Data);

        // 从设计树中移除选中的节点
        //TODO: 刷新模型根节点 if (modelRootNodeIdString != null)
        TreeController.RemoveNode(node, false /*不需要同步*/);

        // 隐藏相关面板
        ShowOrHiddenBottomPad(null);
    }

    /// <summary>
    /// 重合名成功后刷新受影响的打开的设计器
    /// </summary>
    internal void OnRenameDone(ModelReferenceType referenceType, string modelId, ModelId[] affects)
    {
        //TODO: 如果重命名模型，刷新模型显示文本
        //根据返回结果刷新所有已打开的设计器
        for (var i = 0; i < DesignerController.Count; i++)
        {
            var designer = DesignerController.GetAt(i).Designer;
            if (designer is IModelDesigner modelDesigner)
            {
                if (affects.Contains(modelDesigner.ModelNode.Id))
                    designer.RefreshAsync();
            }
        }
    }

    internal void UpdateProblems(ModelNode modelNode, IList<IModelProblem> problems)
    {
        //TODO:暂简单实现
        ProblemsController.DataSource = problems;
    }

    internal void UpdateUsages(IList<Reference> usages)
    {
        UsagesController.DataSource = usages;
        BottomPadController.SelectAt(1);
    }

    internal void GotoReference(Reference reference)
    {
        var node = FindDesignNodeById(reference.ModelId);
        if (node != null)
            OpenOrActiveDesigner(node, reference);
    }

    internal void GotoProblem(IModelProblem problem)
    {
        var designer = ActiveDesigner; //TODO:暂仅限当前激活的设计器
        if (designer is IDesignerWithProblems codeDesigner)
            codeDesigner.GotoProblem(problem);
    }

    /// <summary>
    /// 打开或激活指定节点的设计器, 并且如果需要则跳转至指定位置
    /// </summary>
    internal void OpenOrActiveDesigner(DesignNode node, ILocation? gotoLocation)
    {
        //先检查是否已经打开
        var existsIndex = DesignerController.IndexOf(node);
        if (existsIndex < 0)
            DesignerController.Add(node);
        else
            DesignerController.SelectAt(existsIndex);

        if (gotoLocation != null)
            node.Designer?.GotoLocation(gotoLocation);

        ShowOrHiddenBottomPad(node);
    }

    /// <summary>
    /// 根据类型显示或隐藏底部的面板
    /// </summary>
    private void ShowOrHiddenBottomPad(DesignNode? node)
    {
        //如果支持Debug的显示相应的面板
        if (node?.Designer is IDebuggableCodeDesigner)
        {
            if (BottomPadController.IndexOf(BottomPadNames.Debug) < 0)
                BottomPadController.Add(BottomPadNames.Debug, false);
        }
        else
        {
            BottomPadController.Remove(BottomPadNames.Debug);
        }

        //如果支持AI生成的，显示相应的面板
        BottomPadController.Remove(BottomPadNames.AIGenerate);
        if (node?.Designer is IAIGeneratable)
            BottomPadController.Add(BottomPadNames.AIGenerate, false);
    }

    /// <summary>
    /// 构建应用后重新构建动态组件的工具箱
    /// </summary>
    internal Task RebuildLiveToolbox( /*TODO: 变更列表*/)
    {
        //TODO:**暂简单实现，应根据变更列表重新注册动态组件，同时重新刷新所有打开的相关设计器
        return LiveInitiator.RebuildLiveToolbox();
    }

    #endregion

    #region ====设计节点相关查找方法====

    //TODO:考虑以下方法移至DesignHub

    /// <summary>
    /// 根据节点标识找到相应的节点
    /// </summary>
    internal DesignNode? FindDesignNodeById(string nodeId)
    {
        var node = TreeController.FindNode(n => n.Id == nodeId);
        return node?.Data;
    }

    /// <summary>
    /// 获取节点对应的ModelRootNode
    /// </summary>
    internal static TreeNode<DesignNode> GetModelRootNode(TreeNode<DesignNode> child)
    {
        var childType = child.Data.Type;
        if (childType != DesignNodeType.ModelNode &&
            childType != DesignNodeType.FolderNode &&
            childType != DesignNodeType.ModelRootNode)
            throw new ArgumentException("child must belong ModelRootNode");

        var temp = child;
        while (temp != null)
        {
            if (temp.Data.Type == DesignNodeType.ModelRootNode)
                return temp;
            temp = temp.ParentNode;
        }

        throw new Exception("Never");
    }

    /// <summary>
    /// 获取引用了指定实体的所有EntityRef成员
    /// </summary>
    internal static EntityMemberInfo[] GetAllEntityRefs(DesignContext designContext, ModelId modelId)
    {
        var designTree = designContext.DesignTree;
        var entityRefs = designTree.FindAllEntityRefs(modelId);
        var res = entityRefs
            .Select(m => new EntityMemberInfo()
            {
                AppName = designTree.FindApplicationNode(m.Owner.AppId)!.Model.Name,
                ModelName = m.Owner.Name,
                MemberName = m.Name,
                ModelId = m.Owner.Id.ToString(),
                MemberId = m.MemberId
            })
            .ToArray();
        return res;
    }

    #endregion
}