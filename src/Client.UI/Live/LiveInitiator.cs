using AppBoxCore;
using LiveChartsCore.Measure;
using PixUI;
using PixUI.Live;

namespace AppBoxClient.Live;

/// <summary>
/// 初始化设计时及运行时的动态组件
/// </summary>
public static class LiveInitiator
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
            LiveTypeSerializer.InitSerializer();
            _initTask = forTest ? Task.CompletedTask : LoadLiveWidgets();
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
        LiveWidgetManager.Register(LiveWidgetMeta.Make<LiveTableView>(MaterialIcons.GridOn,
            catalog: dataCatalog,
            name: "Table",
            properties:
            [
                (nameof(LiveTableView.DataSource), false, null, DataSourceEditorName),
                (nameof(LiveTableView.Columns), false, null, null),
                (nameof(LiveTableView.Footer), false, null, null),
                (nameof(LiveTableView.Styles), false, null, null)
            ]));

        //注册图表动态组件
        LiveWidgetManager.Register(LiveWidgetMeta.Make<LiveCartesianChart>(MaterialIcons.BarChart,
            catalog: dataCatalog,
            name: "CartesianChart",
            properties:
            [
                (nameof(LiveCartesianChart.DataSource), false, null, editorName: DataSourceEditorName),
                (nameof(LiveCartesianChart.Series), false, null, null),
                (nameof(LiveCartesianChart.XAxes), false, null, null),
                (nameof(LiveCartesianChart.YAxes), false, null, null)
            ]));
        LiveWidgetManager.Register(LiveWidgetMeta.Make<LivePieChart>(MaterialIcons.PieChart,
            catalog: dataCatalog,
            name: "PieChart",
            properties:
            [
                (nameof(LivePieChart.DataSource), false, null, DataSourceEditorName),
                (nameof(LivePieChart.Series), false, null, null),
                (nameof(LivePieChart.LegendPosition), false, null, null),
                (nameof(LivePieChart.LegendColor), false, null, null)
            ]));
    }

    private static async Task LoadLiveWidgets()
    {
        //注册标为动态组件的视图模型
        var widgets = await Channel.Invoke<string[]>("sys.SystemService.LoadLiveWidgets");
        foreach (var viewModelName in widgets!)
        {
            var widgetType = await AppAssemblies.TryGetViewType(viewModelName);
            if (widgetType == null) continue;

            LiveWidgetManager.Register(widgetType, true);
        }
    }

    public static async Task RebuildLiveToolbox()
    {
        AppAssemblies.Reset(); //TODO:暂简单清除

        var widgets = await Channel.Invoke<string[]>("sys.SystemService.LoadLiveWidgets");
        foreach (var viewModelName in widgets!)
        {
            var widgetType = await AppAssemblies.TryGetViewType(viewModelName);
            if (widgetType == null) continue;

            LiveWidgetManager.Register(widgetType, true);
        }
        //TODO：LiveWidgetManager移除不存在的
    }

    public static ILiveStateValue CreateStateValue(LiveStateType stateType) => stateType switch
    {
        LiveStateType.DataTable => new LiveDataTable(),
        LiveStateType.DataRow => new LiveDataRow(),
        _ => new LivePrimitive()
    };
}