using AppBoxCore;
using LiveChartsCore.Measure;
using PixUI;
using PixUI.Dynamic;
using PixUI.Live;

namespace AppBoxClient.Dynamic;

/// <summary>
/// 初始化设计时及运行时的动态组件
/// </summary>
public static class DynamicInitiator
{
    private static int _initFlag;
    private static Task _initTask = null!;


    public const string DataSourceEditorName = "DataSourceSelect";

    public static async Task<bool> TryInitAsync(bool forTest = false)
    {
        var res = false;
        if (Interlocked.CompareExchange(ref _initFlag, 1, 0) == 0)
        {
            InitMeta();
            DynamicTypeSerializer.InitSerializer();
            _initTask = forTest ? Task.CompletedTask : LoadDynamicWidgets();
            res = true;
        }

        await _initTask;
        return res;
    }

    private static void InitMeta()
    {
        const string dataCatalog = "Data";

        //初始化事件行为管理器
        LiveWidgetManager.TryInitEventActionManager(() => new EventActionManager());

        //注册表格动态组件
        LiveWidgetManager.Register(LiveWidgetMeta.Make<DynamicTableView>(MaterialIcons.GridOn,
            catalog: dataCatalog,
            name: "Table",
            properties:
            [
                (nameof(DynamicTableView.DataSource), false, null, DataSourceEditorName),
                (nameof(DynamicTableView.Columns), false, null, null),
                (nameof(DynamicTableView.Footer), false, null, null),
                (nameof(DynamicTableView.Styles), false, null, null)
            ]));

        //注册图表动态组件
        LiveWidgetManager.Register(LiveWidgetMeta.Make<DynamicCartesianChart>(MaterialIcons.BarChart,
            catalog: dataCatalog,
            name: "CartesianChart",
            properties:
            [
                (nameof(DynamicCartesianChart.DataSource), false, null, editorName: DataSourceEditorName),
                (nameof(DynamicCartesianChart.Series), false, null, null),
                (nameof(DynamicCartesianChart.XAxes), false, null, null),
                (nameof(DynamicCartesianChart.YAxes), false, null, null)
            ]));
        LiveWidgetManager.Register(LiveWidgetMeta.Make<DynamicPieChart>(MaterialIcons.PieChart,
            catalog: dataCatalog,
            name: "PieChart",
            properties:
            [
                (nameof(DynamicPieChart.DataSource), false, null, DataSourceEditorName),
                (nameof(DynamicPieChart.Series), false, null, null),
                (nameof(DynamicPieChart.LegendPosition), false, null, null),
                (nameof(DynamicPieChart.LegendColor), false, null, null)
            ]));
    }

    private static async Task LoadDynamicWidgets()
    {
        //注册标为动态组件的视图模型
        var widgets = await Channel.Invoke<string[]>("sys.SystemService.LoadDynamicWidgets");
        foreach (var viewModelName in widgets!)
        {
            var widgetType = await AppAssemblies.TryGetViewType(viewModelName);
            if (widgetType == null) continue;

            LiveWidgetManager.Register(widgetType, true);
        }
    }

    public static async Task RebuildDynamicToolbox()
    {
        AppAssemblies.Reset(); //TODO:暂简单清除

        var widgets = await Channel.Invoke<string[]>("sys.SystemService.LoadDynamicWidgets");
        foreach (var viewModelName in widgets!)
        {
            var widgetType = await AppAssemblies.TryGetViewType(viewModelName);
            if (widgetType == null) continue;

            LiveWidgetManager.Register(widgetType, true);
        }
        //TODO：DynamicWidgetManager移除不存在的
    }

    public static ILiveStateValue CreateStateValue(LiveStateType stateType) => stateType switch
    {
        LiveStateType.DataTable => new DynamicDataTable(),
        LiveStateType.DataRow => new DynamicDataRow(),
        _ => new DynamicPrimitive()
    };
}