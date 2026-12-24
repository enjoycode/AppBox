using AppBoxClient.Live;
using AppBoxClient.Live.Events;
using AppBoxCore;
using AppBoxDesign.EventEditors;
using AppBoxDesign.PropertyEditors;
using PixUI;
using PixUI.Live;
using PixUI.Live.Design;

namespace AppBoxDesign;

internal sealed class LiveViewDesigner : View, IModelDesigner
{
    private static void InitEditors(DesignContext designContext)
    {
        if (DesignSettings.CreateLiveStateValue != null!) return;

        // 初始化一些动态视图设计时的委托
        DesignSettings.CreateLiveStateValue = LiveInitiator.CreateStateValue;
        DesignSettings.GetStateEditor = (controller, state) => state.Type switch
        {
            LiveStateType.DataTable => new DataTableEditDialog(designContext, controller, state),
            LiveStateType.DataRow => new DataRowEditDialog(designContext, controller, state),
            _ => new ValueStateEditDialog(designContext.HostWindow, state)
        };
        DesignSettings.GetEventEditor = static (element, meta) => new EventEditDialog(element, meta);

        // 初始化其他属性编辑器
        PropertyEditor.RegisterClassValueEditor<string, DataSourcePropEditor>(false,
            LiveInitiator.DataSourceEditorName);
        PropertyEditor.RegisterClassValueEditor<ILiveCartesianSeries[], CartesianSeriesPropEditor>(true);
        PropertyEditor.RegisterClassValueEditor<ChartAxisSettings[], AxesPropEditor>(true);
        PropertyEditor.RegisterClassValueEditor<PieSeriesSettings, PieSeriesPropEditor>(true);
        PropertyEditor.RegisterClassValueEditor<TableColumnSettings[], TableColumnsPropEditor>(true);
        PropertyEditor.RegisterClassValueEditor<TableFooterCell[], TableFooterPropEditor>(true);
        PropertyEditor.RegisterClassValueEditor<TableStyles, TableStylesPropEditor>(true);
        // 初始化其他事件编辑器
        EventEditor.Register(nameof(FetchData), static (e, m, a) => new FetchDataEditor(e, m, a));
        EventEditor.Register(nameof(SaveData), static (e, m, a) => new SaveDataEditor(e, m, a));
        EventEditor.Register(nameof(DeleteData), static (e, m, a) => new DeleteDataEditor(e, m, a));
        EventEditor.Register(nameof(ShowDialog), (e, m, a) => new ShowDialogEditor(designContext, e, m, a));
    }

    public LiveViewDesigner(DesignContext designContext, ModelNode modelNode)
    {
        _designContext = designContext;
        InitEditors(designContext);

        ModelNode = modelNode;
        _toolboxPad = new Toolbox(_designController);
        _outlinePad = new LiveViewOutlinePad(_designController);

        Child = new Splitter
        {
            Fixed = Splitter.FixedPanel.Panel2,
            Distance = 260,
            Panel1 = new Column
            {
                Children =
                {
                    BuildCommandBar(),
                    new DesignCanvas(_designController)
                }
            },
            Panel2 = new PropertyPanel(_designController),
        };
    }

    private readonly DesignContext _designContext;
    private readonly DesignController _designController = new();
    private readonly Toolbox _toolboxPad;
    private readonly LiveViewOutlinePad _outlinePad;
    private bool _hasLoadSourceCode;

    public ModelNode ModelNode { get; }

    private Container BuildCommandBar() => new Container
    {
        Height = 40,
        Padding = EdgeInsets.All(5),
        FillColor = Colors.Gray,
        Child = new Row(VerticalAlignment.Middle, 5f)
        {
            Children =
            {
                new Button("Add") { OnTap = OnAdd },
                new Button("Remove") { OnTap = OnRemove },
                new Button("Background") { OnTap = OnSetBackground },
            }
        }
    };

    protected override void OnMounted()
    {
        base.OnMounted();
        TryLoadSourceCode();
    }

    private async void TryLoadSourceCode()
    {
        if (_hasLoadSourceCode) return;
        _hasLoadSourceCode = true;

        if (await LiveInitiator.TryInitAsync())
            _toolboxPad.Rebuild();

        try
        {
            using var ms = new MemoryStream(2048);
            await _designContext.DownloadSourceCode(ms, ModelNode);
            if (ms.Length > 0)
            {
                ms.Position = 0;
                var reader = new SystemReadStream(ms);
                var serializer = new LiveBinSerializer(_designController);
                serializer.Read(ref reader);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"无法加载动态视图:\n {e.StackTrace}");
            Window.NotifyError( $"无法加载动态视图: {e.Message}");
        }
    }

    public async Task SaveAsync()
    {
        await using var ms = new MemoryStream(2048);
        var writer = new SystemWriteStream(ms);
        var serializer = new LiveBinSerializer(_designController);
        serializer.Write(ref writer);
        ms.Seek(0, SeekOrigin.Begin);

        await ModelNode.SaveAsync(ms);
    }

    public Task RefreshAsync()
    {
        throw new NotImplementedException();
    }

    public void GotoLocation(ILocation location)
    {
        throw new NotImplementedException();
    }

    public Widget GetOutlinePad() => _outlinePad;

    public Widget GetToolboxPad() => _toolboxPad;

    private void OnAdd(PointerEvent e)
    {
        if (_designController.FirstSelected == null) return;

        var meta = _designController.CurrentToolboxItem;
        if (meta == null) return;

        var active = _designController.FirstSelected!;
        active.AddElement(meta, Point.Empty);
    }

    private void OnRemove(PointerEvent e)
    {
        var cmd = new DeleteElementsCommand();
        cmd.Run(_designController);
    }

    private async void OnSetBackground(PointerEvent e)
    {
        var dlg = new BackgroundDialog(Window);
        var dlgResult = await dlg.ShowAsync();
        if (dlgResult != DialogResult.OK) return;

        var bg = dlg.GetBackground();
        _designController.Background = bg;
    }

    void IDesigner.OnClose() { }
}