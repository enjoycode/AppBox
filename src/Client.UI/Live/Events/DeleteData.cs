using AppBoxCore;
using PixUI;
using PixUI.Live;

namespace AppBoxClient.Live.Events;

/// <summary>
/// 删除数据行(DataTable的当前行或详情页的数据行)的操作
/// </summary>
public sealed class DeleteData : IEventAction, IBinSerializable
{
    public string ActionName => nameof(DeleteData);

    /// <summary>
    /// 弹窗确认删除的提示
    /// </summary>
    public string ConfirmMessage { get; set; } = "确认删除吗?";

    /// <summary>
    /// 对应的数据源状态的名称
    /// </summary>
    public string DataSource { get; set; } = string.Empty;

    #region ====Serialization====

    public void WriteTo<TWriter>(ref TWriter ws) where TWriter : struct, IOutputStream
    {
        ws.WriteString(DataSource);
        ws.WriteString(ConfirmMessage);
    }

    public void ReadFrom<TReader>(ref TReader rs) where TReader : struct, IInputStream
    {
        DataSource = rs.ReadString() ?? string.Empty;
        ConfirmMessage = rs.ReadString() ?? string.Empty;
    }

    #endregion

    public async void Run(ILiveContext liveContext, object? eventArg = null)
    {
        var state = liveContext.FindState(DataSource);
        if (state == null)
        {
            liveContext.Window.NotifyError( $"Can't find state: {DataSource}");
            return;
        }

        //如果是DataTable先检查有没有选择行则直接退出
        if (state.Value is LiveDataTable { CurrentRow: null }) return;

        if (string.IsNullOrEmpty(ConfirmMessage))
        {
            RunInternal(liveContext, state);
            return;
        }

        var dlgResult = await liveContext.Window.ShowConfirmDialogAsync("Confirm", ConfirmMessage);
        if (dlgResult == DialogResult.Yes)
            RunInternal(liveContext, state);
    }

    private static async void RunInternal(ILiveContext liveContext, LiveState state)
    {
        try
        {
            if (state.Value is LiveDataTable dt)
            {
                var table = (DataTable)(await dt.GetRuntimeValue(liveContext))!;
                //判断当前行是否游离态，是则视为操作成功
                if (dt.CurrentRow!.PersistentState != PersistentState.Detached)
                {
                    //暂创建一个新的DataTable加入当前行后再删除
                    var newTable = new DataTable(table.Columns);
                    newTable.EntityModelId = table.EntityModelId;
                    newTable.Add(dt.CurrentRow);
                    newTable.RemoveAt(0);
                    //调用服务保存
                    DataTable[] args = [newTable];
                    await Channel.Invoke("sys.EntityService.Save", AnyValue.From(args));
                }

                //TODO: ***后续刷新操作,暂简单刷新, maybe call NotifyStateChanged
                dt.Refresh();

                liveContext.Window.NotifySuccess( "删除数据成功");
            }
            else
            {
                throw new NotImplementedException("直接删除DataRow暂未实现");
            }
        }
        catch (Exception e)
        {
            liveContext.Window.NotifyError( $"删除数据错误: {e.Message}");
        }
    }
}