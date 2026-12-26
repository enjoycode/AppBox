using System.Diagnostics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using PixUI;
using PixUI.AIChatBox;

namespace AppBoxDesign.AI;

/// <summary>
/// PM聊天视图(宿主：AI Designer下栏)：包装PixUI.AIChatBox.ChatBox，绑定单例ProjectManagerAgent与
/// 按应用隔离的会话pm-chat-{appId}。流式契约按AGENTS.md“聊天界面集成契约”：
/// OnSendMessage→RunStreamingAsync逐update消费——TextContent→AppendAIContent、
/// TextReasoningContent→AppendAIContent(thinking:true)、FunctionCallContent→AppendAIFunctionCall；
/// SessionRunning跟随运行；OnCancelSession取消本轮；每轮结束经SessionStore保存会话。
/// Reset按钮(运行中禁用)→OnResetSession归档旧持久化会话(留存不再读入)并新建会话。
/// 历史按钮(宿主接OnShowSessionHistory才显示，运行中禁用)→SessionHistoryDialog列出归档件，恢复即切回旧会话并回放存档历史续聊；
/// 重启读回会话时同样经SessionReplay回放历史(消息区不再只是空白)。
/// 工具栏切换应用时由宿主以新appId重建本视图(历史会话已持久化，可恢复续聊)。
/// </summary>
internal sealed class AIChatView : View
{
    private readonly ChatBoxController _controller = new();
    private readonly int _appId;
    private AgentSession? _session;
    private CancellationTokenSource? _runCts;
    private Task? _saveTask;

    public AIChatView(int appId)
    {
        _appId = appId;
        _controller.OnSendMessage = OnSendMessage;
        _controller.OnCancelSession = CancelRun;
        _controller.OnResetSession = OnResetSession;
        _controller.OnShowSessionHistory = OnShowSessionHistory;
        Child = new ChatBox(_controller);
        _ = InitSessionAsync();
    }

    /// <summary>宿主移除本视图前调用，终止进行中的对话轮</summary>
    public void CancelRun() => _runCts?.Cancel();

    /// <summary>重置按钮(ChatInputView)：废弃旧会话另起新会话；消息区已由ChatBoxController.Reset清空</summary>
    private void OnResetSession() => _ = ResetSessionAsync();

    private async Task ResetSessionAsync()
    {
        if (_saveTask is { } saveTask)
            await saveTask; //上一轮刚结束时的保存可能仍在进行，等它落盘再归档，防止旧会话被写回覆盖归档
        var archived = ProjectManagerAgent.ArchiveSession(_appId); //旧会话重命名留存(pm-chat-{appId}-{时间戳}.json)，不再被读入
        if (archived is not null)
            Trace.TraceInformation($"AIChatView[{_appId}]旧会话已归档：{archived}");
        try
        {
            _session = await ProjectManagerAgent.GetOrCreateSessionAsync(_appId);
        }
        catch (Exception e)
        {
            //新建失败不阻断聊天：首轮发送时惰性重建
            Trace.TraceWarning($"AIChatView[{_appId}]新建会话失败：{e.Message}");
            _session = null;
        }
    }

    /// <summary>历史按钮(ChatInputView)：弹出会话归档列表；选中恢复后切回旧会话、清空消息区并回放其存档历史续聊</summary>
    private async void OnShowSessionHistory()
    {
        var hasCurrentSession = ProjectManagerAgent.SessionExists(_appId) || _session is not null;
        var dlg = new SessionHistoryDialog(Window, _appId, hasCurrentSession,
            hasCurrentSession ? ProjectManagerAgent.GetFirstUserMessage(_appId) : null,
            ProjectManagerAgent.ListArchivedSessions(_appId));
        if (await dlg.ShowAsync() != DialogResult.OK || dlg.RestoreFileName is not { } fileName)
            return;

        if (_saveTask is { } saveTask)
            await saveTask; //同重置：等上一轮保存落盘再动文件，防止旧会话被写回覆盖归档
        if (!ProjectManagerAgent.RestoreSession(_appId, fileName))
        {
            Trace.TraceWarning($"AIChatView[{_appId}]会话恢复失败：{fileName}");
            return;
        }

        try
        {
            _session = await ProjectManagerAgent.GetOrCreateSessionAsync(_appId);
        }
        catch (Exception e)
        {
            //读回失败不阻断：归档件已改回规范名，首轮发送时经GetOrCreate惰性重建
            Trace.TraceWarning($"AIChatView[{_appId}]恢复会话读入失败：{e.Message}");
            _session = null;
        }
        _controller.ClearMessages();
        ProjectManagerAgent.ReplaySessionHistory(_appId, _controller); //回放恢复会话的存档历史
    }

    private async Task InitSessionAsync()
    {
        try
        {
            _session = await ProjectManagerAgent.GetOrCreateSessionAsync(_appId);
            ProjectManagerAgent.ReplaySessionHistory(_appId, _controller); //重启读回：回放存档历史到消息区(无存档时空操作)
        }
        catch (Exception e)
        {
            //会话恢复失败不阻断聊天：首轮发送时惰性重建
            Trace.TraceWarning($"AIChatView[{_appId}]会话恢复失败：{e.Message}");
            _session = null;
        }
    }

    private void OnSendMessage(string text)
    {
        if (_controller.SessionRunning.Value)
            return; //一轮未完不接新话

        _controller.SessionRunning.Value = true;
        _runCts = new CancellationTokenSource();
        _ = RunRoundAsync(text, _runCts.Token);
    }

    private async Task RunRoundAsync(string text, CancellationToken ct)
    {
        try
        {
            var agent = ProjectManagerAgent.Agent;
            _session ??= await ProjectManagerAgent.GetOrCreateSessionAsync(_appId, ct);

            await foreach (var update in agent.RunStreamingAsync(text, _session, cancellationToken: ct)
                               .WithCancellation(ct))
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextContent tc when !string.IsNullOrEmpty(tc.Text):
                            _controller.AppendAIContent(tc.Text);
                            break;
                        case TextReasoningContent trc when !string.IsNullOrEmpty(trc.Text):
                            _controller.AppendAIContent(trc.Text, thinking: true);
                            break;
                        case FunctionCallContent fc:
                            _controller.AppendAIFunctionCall(fc.Name, fc.Arguments);
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            _controller.AppendAIContent("(本轮已取消)", thinking: true);
        }
        catch (Exception e)
        {
            _controller.AppendAIContent("运行异常：" + e.Message);
        }
        finally
        {
            _controller.SessionRunning.Value = false;
            _runCts = null;
            _saveTask = SaveSessionSafeAsync();
        }
    }

    private async Task SaveSessionSafeAsync()
    {
        if (_session is null)
            return;
        try
        {
            await ProjectManagerAgent.SaveSessionAsync(_appId, _session);
        }
        catch (Exception e)
        {
            Trace.TraceWarning($"AIChatView[{_appId}]会话保存失败：{e.Message}");
        }
    }
}
