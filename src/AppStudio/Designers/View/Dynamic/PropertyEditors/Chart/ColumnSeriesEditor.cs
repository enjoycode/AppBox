using AppBoxClient.Dynamic;
using PixUI;
using PixUI.Live.Design;

namespace AppBoxDesign.PropertyEditors;

internal sealed class ColumnSeriesEditor : CartesianSeriesEditor<ColumnSeriesSettings>
{
    public ColumnSeriesEditor(State<ColumnSeriesSettings> state,
        DataGridController<IDynamicCartesianSeries> dataGridController,
        DesignElement element)
        : base(state, dataGridController, element) { }
}