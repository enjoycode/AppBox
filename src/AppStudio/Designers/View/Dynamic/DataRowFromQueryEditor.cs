using AppBoxCore;
using PixUI;
using PixUI.Dynamic;
using PixUI.Live;
using PixUI.Live.Design;

namespace AppBoxDesign;

internal sealed class DataRowFromQueryEditor : View
{
    public DataRowFromQueryEditor(DesignContext designContext, DesignController designController, LiveState state)
    {
        _designContext = designContext;
        _designController = designController;
        _state = state;
        _dataRow = (DynamicDataRow)state.Value!;
        _entityTarget = MakeStateOfRoot();

        Child = BuildBody();

        if (_entityTarget.Value != null)
            _treeController.DataSource = DesignUtils.GetEntityModelMembers((EntityModel)_entityTarget.Value.Model);
        _selectsController.DataSource = RowFromQuery.Selects;
    }

    private readonly DesignContext _designContext;
    private readonly DesignController _designController;
    private readonly LiveState _state;
    private readonly DynamicDataRow _dataRow;
    private readonly TreeController<EntityMember> _treeController = new();
    private readonly DataGridController<DynamicQuery.SelectItem> _selectsController = new();
    private DataRowFromQuery RowFromQuery => (DataRowFromQuery)_dataRow.Source;
    private readonly State<ModelNode?> _entityTarget;

    private RxProxy<ModelNode?> MakeStateOfRoot() => new(
        () =>
        {
            if (Expression.IsNull(RowFromQuery.Root))
                return null;
            var rootModelId = RowFromQuery.Root!.ModelId;
            return _designContext.DesignTree.FindModelNode(rootModelId);
        },
        node =>
        {
            RowFromQuery.Selects.Clear();
            RowFromQuery.ClearChildStates();
            if (node == null)
            {
                RowFromQuery.Root = null;
                RowFromQuery.PrimaryKeys = [];
            }
            else
            {
                var entityModel = (EntityModel)node.Model;
                RowFromQuery.Root = new EntityExpression(entityModel, null);
                var sqlPks = entityModel.SqlStoreOptions!.PrimaryKeys;
                RowFromQuery.PrimaryKeys = new DataRowFromQuery.PrimaryKey[sqlPks.Length];
                for (var i = 0; i < sqlPks.Length; i++)
                {
                    var member = (EntityFieldMember)entityModel.GetMember(sqlPks[i].MemberId)!;
                    RowFromQuery.PrimaryKeys[i] = new DataRowFromQuery.PrimaryKey(member.Name,
                        DataCell.DataTypeFromEntityFieldType(member.FieldType));
                }

                _treeController.DataSource = DesignUtils.GetEntityModelMembers(entityModel);
            }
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
                Child = BuildDataGridForSelects()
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

    private Widget BuildDataGridForSelects()
    {
        return new DataGrid<DynamicQuery.SelectItem>(_selectsController)
            {
                AllowDrop = true,
                OnAllowDrop = OnAllowDropTo,
                OnDrop = OnDropToSelects
            }
            .AddTextColumn("Item", t => t.Item.ToString())
            .AddButtonColumn("Action", (item, index) => new Button(icon: MaterialIcons.Clear)
            {
                Fill = ButtonFill.Transparent,
                Shape = ButtonShape.Pills,
                FontSize = 20,
                OnTap = _ =>
                {
                    _selectsController.RemoveAt(index);
                    RowFromQuery.RemoveChildState(_state, item.Alias);
                }
            }, 80);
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
        var exp = DesignUtils.BuildExpressionFrom(treeNode, RowFromQuery.Root!);
        var selectItem = new DynamicQuery.SelectItem(((EntityFieldExpression)exp).GetFieldAlias(), exp,
            DataCell.DataTypeFromEntityFieldType(((EntityFieldMember)treeNode.Data).FieldType));
        _selectsController.Add(selectItem);

        RowFromQuery.AddChildState(_state, selectItem.Alias, selectItem.Type);
    }
}