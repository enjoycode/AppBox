using AppBoxCore;
using AppBoxDesign;
using LiveChartsCore;
using PixUI.Live;

namespace AppBoxClient.Live;

public interface ILiveChartSeries : IBinSerializable
{
    ChartSeriesType SeriesType { get; }

    /// <summary>
    /// 生成运行时的Series
    /// </summary>
    IEnumerable<ISeries> Build(ILiveContext liveContext, DataTable list);
}

public interface ILiveCartesianSeries : ILiveChartSeries
{
    string? Name { get; set; }
    string Field { get; set; }

    ILiveCartesianSeries Clone();
}