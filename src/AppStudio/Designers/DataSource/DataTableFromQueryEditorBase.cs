using AppBoxCore;
using PixUI;
using PixUI.Dynamic;
using PixUI.Live;

namespace AppBoxDesign;

internal abstract class DataTableFromQueryEditorBase : View
{
    protected DataTableFromQueryEditorBase(DesignContext designContext, DataTableFromQueryBase tableFromQuery)
    {
        _designContext = designContext;
        _tableFromQuery = tableFromQuery;
        _entityTarget = MakeStateOfRoot();
        _entityTarget.AddListener(this, static (w, s) => ((DataTableFromQueryEditorBase)w).OnTargetChanged(s));

        Child = BuildBody();

        if (_entityTarget.Value != null)
            _treeController.DataSource = DesignUtils.GetEntityModelMembers((EntityModel)_entityTarget.Value.Model);
        _selectsController.DataSource = _tableFromQuery.Selects;
        _filtersController.DataSource = _tableFromQuery.Filters;
        _ordersController.DataSource = _tableFromQuery.Orders;
    }

    private readonly DesignContext _designContext;
    private readonly State<ModelNode?> _entityTarget;
    private readonly TreeController<EntityMember> _treeController = new();
    private readonly TabController<string> _tabController = new(["Selects", "Filters", "Orders"]);
    private readonly DataGridController<DynamicQuery.SelectItem> _selectsController = new();
    private readonly DataGridController<DataTableFromQueryBase.FilterItem> _filtersController = new();
    private readonly DataGridController<DynamicQuery.OrderByItem> _ordersController = new();
    private readonly DataTableFromQueryBase _tableFromQuery;
    private readonly State<InputBorder?> _noInputBorder = new DefaultStyle<InputBorder?>(null);

    private RxProxy<ModelNode?> MakeStateOfRoot() => new(
        () =>
        {
            if (Expression.IsNull(_tableFromQuery.Root))
                return null;
            var rootModelId = _tableFromQuery.Root!.ModelId;
            return _designContext.DesignTree.FindModelNode(rootModelId);
        },
        node =>
        {
            _tableFromQuery.Root = node == null ? null : new EntityExpression((EntityModel)node.Model, null);
            // clear query
            _tableFromQuery.Selects.Clear();
            _tableFromQuery.Filters.Clear();
            _tableFromQuery.Orders.Clear();
            // reset members tree
            if (node != null)
                _treeController.DataSource = DesignUtils.GetEntityModelMembers((EntityModel)node.Model);
        }
    );

    private Row BuildBody() => new Row(VerticalAlignment.Top)
    {
        Children =
        [
            new Card()
            {
                Width = 200,
                Child = new Column()
                {
                    Children =
                    [
                        new Select<ModelNode>(_entityTarget)
                        {
                            Options = DesignUtils.GetAllSqlEntityModels(_designContext),
                            LabelGetter = node => $"{node.AppNode.Label}.{node.Label}"
                        },
                        new Expanded(new TreeView<EntityMember>(_treeController, BuildTreeNode, m =>
                            {
                                var entityRef = (EntityRefMember)m;
                                if (entityRef.IsUnionRef)
                                    throw new NotImplementedException();
                                var refModel =
                                    (EntityModel)_designContext.DesignTree.FindModelNode(entityRef.RefModelIds[0])!
                                        .Model;
                                return DesignUtils.GetEntityModelMembers(refModel);
                            })
                            {
                                AllowDrag = true,
                                OnAllowDrag = node => node.Data is not EntityRefMember
                            }
                        )
                    ]
                }
            },
            new Expanded(new Card()
            {
                Child = new TabView<string>(_tabController, BuildTab, BuildTabBody)
            })
        ]
    };

    private static void BuildTreeNode(TreeNode<EntityMember> node)
    {
        var member = node.Data;
        node.Label = new Text(member.Name);
        node.Icon = member is EntityRefMember ? new(MaterialIcons.Folder) : new(MaterialIcons.TextFields);
        node.IsLeaf = member is not EntityRefMember;
        node.IsExpanded = true;
    }

    private static Widget BuildTab(string title, State<bool> isSelected)
    {
        var textColor = isSelected.ToComputed(s => s ? Theme.FocusedColor.Value : Colors.Black);
        return new Text(title) { TextColor = textColor };
    }

    private Widget BuildTabBody(string title)
    {
        return title switch
        {
            "Selects" => BuildDataGridForSelects(),
            "Filters" => BuildDataGridForFilters(),
            "Orders" => BuildDataGridForOrders(),
            _ => throw new NotSupportedException()
        };
    }

    private Widget BuildDataGridForSelects()
    {
        return new DataGrid<DynamicQuery.SelectItem>(_selectsController)
            {
                AllowDrop = true,
                OnAllowDrop = OnAllowDropTo,
                OnDrop = OnDropToSelects
            }
            .AddTextColumn("Item", t => t.Item.ToString())
            .AddButtonColumn("Action", (_, index) => new Button(icon: MaterialIcons.Clear)
            {
                Fill = ButtonFill.Transparent,
                Shape = ButtonShape.Pills,
                FontSize = 20,
                OnTap = _ => _selectsController.RemoveAt(index)
            }, 80);
    }

    private Widget BuildDataGridForFilters()
    {
        var options = new[] { ">", ">=", "<", "<=", "==", "!=", "Contains" };
        return new DataGrid<DataTableFromQueryBase.FilterItem>(_filtersController)
            {
                AllowDrop = true,
                OnAllowDrop = OnAllowDropTo,
                OnDrop = OnDropToFilters
            }
            .AddTextColumn("Item", t => t.Field.ToString())
            .AddHostColumn("Comparer", (s, _) => new Select<string>(MakeComparerState(s))
            {
                Options = options, Border = _noInputBorder
            }, 88)
            .AddHostColumn("State", (s, _) => new Select<string>(MakeTargetState(s))
            {
                Options = GetStates(s), Border = _noInputBorder
            })
            .AddButtonColumn("Action", (_, index) => new Button(icon: MaterialIcons.Clear)
            {
                Fill = ButtonFill.Transparent,
                Shape = ButtonShape.Pills,
                FontSize = 20,
                OnTap = _ => _filtersController.RemoveAt(index)
            }, 80);
    }

    private Widget BuildDataGridForOrders()
    {
        return new DataGrid<DynamicQuery.OrderByItem>(_ordersController)
            {
                AllowDrop = true,
                OnAllowDrop = OnAllowDropTo,
                OnDrop = OnDropToOrders
            }
            .AddTextColumn("Item", t => t.Field.ToString())
            .AddHostColumn("Descending", (s, _) => new Checkbox(MakeOrderByState(s)))
            .AddButtonColumn("Action", (_, index) => new Button(icon: MaterialIcons.Clear)
            {
                Fill = ButtonFill.Transparent,
                Shape = ButtonShape.Pills,
                FontSize = 20,
                OnTap = _ => _ordersController.RemoveAt(index)
            }, 80);
    }

    /// <summary>
    /// 选择的RootEntity改变后的操作
    /// </summary>
    protected virtual void OnTargetChanged(State entityTarget)
    {
    }

    private static bool OnAllowDropTo(DragEvent dragEvent)
    {
        if (dragEvent.TransferItem is TreeNode<EntityMember> { Data: EntityFieldMember })
            return true;
        return false;
    }

    private void OnDropToSelects(DragEvent dragEvent)
    {
        var treeNode = (TreeNode<EntityMember>)dragEvent.TransferItem;
        //构建路径表达式
        var exp = DesignUtils.BuildExpressionFrom(treeNode, _tableFromQuery.Root!);
        var selectItem = new DynamicQuery.SelectItem(((EntityFieldExpression)exp).GetFieldAlias(), exp,
            DataCell.DataTypeFromEntityFieldType(((EntityFieldMember)treeNode.Data).FieldType));
        _selectsController.Add(selectItem);
    }

    private void OnDropToFilters(DragEvent dragEvent)
    {
        var treeNode = (TreeNode<EntityMember>)dragEvent.TransferItem;
        var exp = DesignUtils.BuildExpressionFrom(treeNode, _tableFromQuery.Root!);

        var filterItem = new DataTableFromQueryBase.FilterItem() { Field = exp };
        _filtersController.Add(filterItem);
    }

    private void OnDropToOrders(DragEvent dragEvent)
    {
        var treeNode = (TreeNode<EntityMember>)dragEvent.TransferItem;
        var exp = DesignUtils.BuildExpressionFrom(treeNode, _tableFromQuery.Root!);

        var orderItem = new DynamicQuery.OrderByItem(exp);
        _ordersController.Add(orderItem);
    }

    private static RxProxy<string?> MakeComparerState(DataTableFromQueryBase.FilterItem s) => new(
        () => s.Operator switch
        {
            BinaryOperatorType.Greater => ">",
            BinaryOperatorType.GreaterOrEqual => ">=",
            BinaryOperatorType.Less => "<",
            BinaryOperatorType.LessOrEqual => "<=",
            BinaryOperatorType.Equal => "==",
            BinaryOperatorType.NotEqual => "!=",
            BinaryOperatorType.Like => "Contains",
            _ => throw new NotSupportedException()
        },
        v => s.Operator = v switch
        {
            ">" => BinaryOperatorType.Greater,
            ">=" => BinaryOperatorType.GreaterOrEqual,
            "<" => BinaryOperatorType.Less,
            "<=" => BinaryOperatorType.LessOrEqual,
            "==" => BinaryOperatorType.Equal,
            "!=" => BinaryOperatorType.NotEqual,
            "Contains" => BinaryOperatorType.Like,
            _ => throw new NotSupportedException()
        });

    private static RxProxy<string?> MakeTargetState(DataTableFromQueryBase.FilterItem s) => new(
        () => s.State,
        v => s.State = v ?? string.Empty
    );

    private static RxProxy<bool> MakeOrderByState(DynamicQuery.OrderByItem s) =>
        new(() => s.Descending, v => s.Descending = v);

    private string[] GetStates(DataTableFromQueryBase.FilterItem s)
    {
        //TODO:暂只支持EntityField
        if (s.Field is EntityFieldExpression field)
        {
            var model = RuntimeContext.GetModel<EntityModel>(field.Owner.ModelId);
            var member = (EntityFieldMember)model.GetMember(field.Name)!;
            var dynamicStateType = member.FieldType switch
            {
                EntityFieldType.String => LiveStateType.String,
                EntityFieldType.DateTime => LiveStateType.DateTime,
                EntityFieldType.Int => LiveStateType.Int,
                EntityFieldType.Float => LiveStateType.Float,
                EntityFieldType.Double => LiveStateType.Double,
                _ => throw new NotImplementedException()
            };
            return FindStates(dynamicStateType, member.AllowNull);
        }

        return [];
    }

    protected abstract string[] FindStates(LiveStateType type, bool allowNull);
}