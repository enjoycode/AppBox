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
/// Reset按钮(运行中禁用)→OnResetSession删持久化会话并新建会话。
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
            await saveTask; //上一轮刚结束时的保存可能仍在进行，等它落盘再删，防止旧会话被写回
        await ProjectManagerAgent.DeleteSessionAsync(_appId);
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

    private async Task InitSessionAsync()
    {
        try
        {
            _session = await ProjectManagerAgent.GetOrCreateSessionAsync(_appId);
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
