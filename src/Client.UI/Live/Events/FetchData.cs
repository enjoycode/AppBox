using AppBoxCore;
using PixUI;
using PixUI.Live;

namespace AppBoxClient.Live.Events;

/// <summary>
/// 填充数据操作
/// </summary>
public sealed class FetchData : IEventAction, IBinSerializable
{
    public string ActionName => nameof(FetchData);

    /// <summary>
    /// 对应的数据源状态的名称
    /// </summary>
    public string DataSource { get; set; } = null!;

    public void WriteTo<TWriter>(ref TWriter ws) where TWriter : struct, IOutputStream
    {
        ws.WriteString(DataSource);
    }

    public void ReadFrom<TReader>(ref TReader rs) where TReader : struct, IInputStream
    {
        DataSource = rs.ReadString() ?? string.Empty;
    }

    public void Run(ILiveContext liveContext, object? eventArg = null)
    {
        var state = liveContext.FindState(DataSource);
        if (state == null)
        {
            liveContext.Window.NotifyError( $"Can't find state: {DataSource}");
            return;
        }

        if (state.Value is not LiveDataTable ds)
        {
            liveContext.Window.NotifyError( $"Value is not a DataTable: {DataSource}");
            return;
        }

        ds.Refresh();
    }
}