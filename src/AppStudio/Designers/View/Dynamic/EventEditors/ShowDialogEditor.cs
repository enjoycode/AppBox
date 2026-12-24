using AppBoxClient.Live.Events;
using PixUI;
using PixUI.Live;
using PixUI.Live.Design;

namespace AppBoxDesign.EventEditors;

internal sealed class ShowDialogEditor : SingleChildWidget
{
    public ShowDialogEditor(DesignContext designContext, DesignElement element, LiveEventMeta eventMeta, IEventAction eventAction)
    {
        _designContext = designContext;
        _showDialogAction = (ShowDialog)eventAction;
        _targetView = new RxProxy<ModelNode?>(
            () => designContext.DesignTree.FindModelNode(_showDialogAction.TargetViewId),
            v => _showDialogAction.TargetViewId = v?.Model.Id ?? 0);
        //TODO:设计时监听_targetView改变清除ViewParameters
        _title = new RxProxy<string>(() => _showDialogAction.Title, v => _showDialogAction.Title = v);
        _width = new RxProxy<int>(() => _showDialogAction.DialogWidth, v => _showDialogAction.DialogWidth = v);
        _height = new RxProxy<int>(() => _showDialogAction.DialogHeight, v => _showDialogAction.DialogHeight = v);
        _dgController.DataSource = _showDialogAction.Parameters;

        Child = Build();
    }

    private readonly DesignContext _designContext;
    private readonly DataGridController<ViewParameter> _dgController = new();
    private readonly ShowDialog _showDialogAction;
    private readonly State<ModelNode?> _targetView;
    private readonly State<string> _title;
    private readonly State<int> _width;
    private readonly State<int> _height;

    private Widget Build() => new Column()
    {
        Alignment = HorizontalAlignment.Left,
        Children =
        [
            new Form()
            {
                LabelWidth = 90,
                Children =
                {
                    new("TargetView:", new Select<ModelNode>(_targetView)
                    {
                        Options = DesignUtils.GetAllLiveViewModels(_designContext),
                        LabelGetter = node => $"{node.AppNode.Label}.{node.Label}",
                    }),
                    new("Title:", new TextInput(_title)),
                    new("Width:", new NumberInput<int>(_width)),
                    new("Height:", new NumberInput<int>(_height)),
                    new("Parameters:", new ButtonGroup
                    {
                        Children =
                        {
                            new Button(icon: MaterialIcons.Add) { OnTap = _ => OnAddViewParameter() },
                            new Button(icon: MaterialIcons.Remove) { OnTap = _ => { } },
                        }
                    })
                }
            },
            new DataGrid<ViewParameter>(_dgController)
                .AddTextColumn("State", v => v.StateName)
                .AddTextColumn("Source", v => v.Source.TypeName)
                .AddButtonColumn("Edit", (v, _) => new Button(icon: MaterialIcons.Edit)
                {
                    Fill = ButtonFill.Transparent,
                    Shape = ButtonShape.Pills,
                    OnTap = _ => OnEditViewParameter(v),
                }, 50)
        ]
    };

    private async void OnAddViewParameter()
    {
        if (_targetView.Value == null)
        {
            Window.NotifyError( "Please set target view first.");
            return;
        }

        var dlg = new AddViewParameterDialog(Window);
        var res = await dlg.ShowAsync();
        if (res != DialogResult.OK)
            return;

        var viewParameter = dlg.GetViewParameter();
        _dgController.Add(viewParameter);
    }

    private void OnEditViewParameter(ViewParameter viewParameter)
    {
        if (viewParameter.Source is FetchRowParameter fetchRowParameter)
        {
            var dlg = new PkValuesDialog(Window, fetchRowParameter);
            dlg.Show();
        }
        else if (viewParameter.Source is CreateRowParameter createRowParameter)
        {
            var dlg = new DefaultValuesDialog(Window, createRowParameter);
            dlg.Show();
        }
    }
}