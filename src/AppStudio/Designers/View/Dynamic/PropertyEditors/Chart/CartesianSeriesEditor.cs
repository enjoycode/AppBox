using AppBoxClient.Dynamic;
using AppBoxCore;
using PixUI;
using PixUI.Live;
using PixUI.Live.Design;

namespace AppBoxDesign.PropertyEditors;

internal abstract class CartesianSeriesEditor<T> : SingleChildWidget where T : IDynamicCartesianSeries
{
    protected CartesianSeriesEditor(State<T> state,
        DataGridController<IDynamicCartesianSeries> dataGridController,
        DesignElement element)
    {
        _state = state;
        _dataGridController = dataGridController;
        _element = element;

        var name = new RxProxy<string?>(() => state.Value.Name, v => state.Value.Name = v);
        var field = new RxProxy<string?>(() => state.Value.Field, v => state.Value.Field = v ?? string.Empty);
        field.AddListener(this, static (w, s) => ((CartesianSeriesEditor<T>)w).RefreshCurrentRow());

        // ReSharper disable once VirtualMemberCallInConstructor
        var extProps = GetExtProps(state).ToArray();

        state.AddListener(this, (_,_) =>
        {
            name.NotifyValueChanged();
            field.NotifyValueChanged();
            foreach (var prop in extProps)
            {
                prop.Item2.NotifyValueChanged();
            }
        });

        List<FormItem> formItems =
        [
            new("Name", new TextInput(name.ToNoneNullable())),
            new("Field", new Select<string>(field).RefBy(ref _fieldRef)),
            .. extProps.Select(prop => new FormItem(prop.Item1, prop.Item3))
        ];

        Child = new Form
        {
            LabelWidth = 90,
            Children = formItems,
        };
    }

    private readonly State<T> _state;
    private readonly DesignElement _element;
    private readonly DataGridController<IDynamicCartesianSeries> _dataGridController;
    private readonly Select<string> _fieldRef = null!;

    protected virtual IEnumerable<ValueTuple<string, State, Widget>> GetExtProps(State<T> state) { yield break; }

    protected override void OnMounted() => FetchDataSourceFields();

    private async void FetchDataSourceFields()
    {
        _element.Data.TryGetPropertyValue(nameof(DynamicCartesianChart.DataSource), out var dataSourceValue);
        if (dataSourceValue?.Value.Value is not string dsName || string.IsNullOrEmpty(dsName))
        {
            Notification.Warn("尚未设置DataSource");
            return;
        }

        var dsState = _element.Controller.FindState(dsName);
        if (dsState?.Value is not ILiveDataTable dsSettings) return;
        if (await dsSettings.GetRuntimeValue(_element.Controller.DesignCanvas) is not DataTable ds) return;

        var numbers = ds.Columns.Where(f => f.IsNumber).Select(f => f.Name).ToArray();
        //var numbersAndDates = ds.Fields.Where(f => f.IsNumber || f.IsDateTime).Select(f => f.Name).ToArray();
        _fieldRef.Options = numbers;
    }

    private void RefreshCurrentRow() //TODO:待DataGrid实现绑定单元格状态后移除
    {
        _dataGridController.RefreshCurrentRow();
    }

    protected override void DisposeInternal()
    {
        _state.RemoveAllListener(this);
        base.DisposeInternal();
    }
}