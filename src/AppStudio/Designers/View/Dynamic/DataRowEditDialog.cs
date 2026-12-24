using PixUI;
using PixUI.Live;
using PixUI.Live.Design;

namespace AppBoxDesign;

internal sealed class DataRowEditDialog : Dialog
{
    public DataRowEditDialog(DesignContext designContext, DesignController designController, LiveState state)
        : base(designContext.HostWindow)
    {
        Title.Value = "DataRow Settings";
        Width = 630;
        Height = 450;

        _designContext = designContext;
        _designController = designController;
        _state = state;
        //初始化状态
        if (state.Value == null)
        {
            var row = new LiveDataRow();
            row.Source = new DataRowFromQuery(); //默认来源动态查询
            state.Value = row;
        }

        if (state.Value is LiveDataRow dr && dr.Source == null!)
            dr.Source = new DataRowFromQuery();

        // _isFromQuery = MakeStateOfIsFromQuery();
        // _isFromQuery.AddListener(_ => _tableState.Reset()); //改变数据源类型重置绑定组件的相关配置
    }

    private readonly DesignContext _designContext;
    private readonly DesignController _designController;
    private readonly LiveState _state;
    // private readonly State<bool> _isFromQuery;

    protected override Widget BuildBody()
    {
        return new Container()
        {
            Padding = EdgeInsets.All(10),
            Child = new DataRowFromQueryEditor(_designContext, _designController, _state)
        };
    }
}