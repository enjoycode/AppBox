using System.Diagnostics;

namespace AppBoxDesign.AI;

/// <summary>
/// AppStudio进程内单worker后台循环：轮询当前应用的Doing任务逐个交给TaskWorkflow；
/// 订阅ITaskStore.Changed，执行中任务被拖离Doing即取消本轮(看板取消语义)；
/// 进程关闭或应用切换视同优雅停止——取消当前任务，任务保持Doing，下次启动或切回自动续跑；
/// WaitingForHuman任务不被轮询，等人工在看板按Reason处置；PendingAnswer非空走ResumeAsync。
/// </summary>
internal sealed class BackgroundTaskRunner(
    ITaskStore tasks,
    TaskWorkflow workflow,
    Func<int?> currentAppProvider,
    int pollIntervalMs = 5000) : IDisposable
{
    private sealed record Running(AITask Task, CancellationTokenSource Cts);

    private CancellationTokenSource? _loopCts;
    private Task? _loop;
    private volatile Running? _running;

    public event Action<AITask>? TaskStarted;
    public event Action<AITask>? TaskFinished;

    /// <summary>启动轮询循环(默认间隔5秒，可配)；重复调用无副作用</summary>
    public void Start()
    {
        if (_loop is { IsCompleted: false })
            return;
        tasks.Changed += OnTaskChanged;
        _loopCts = new CancellationTokenSource();
        _loop = Task.Run(() => RunLoopAsync(_loopCts.Token));
    }

    /// <summary>优雅停止：退出循环并取消执行中任务(任务保持Doing，下次启动自动续跑)</summary>
    public async Task StopAsync()
    {
        var loop = _loop;
        _loopCts?.Cancel();
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                //正常停止路径
            }
        }
        _loop = null;
    }

    public void Dispose()
    {
        tasks.Changed -= OnTaskChanged;
        _running?.Cts.Cancel();
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _loopCts = null;
        _loop = null;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(pollIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await PollOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                //本轮被取消：任务状态由看板侧决定
            }
            catch (Exception e)
            {
                Trace.TraceWarning($"BackgroundTaskRunner: 轮询轮次异常：{e.Message}");
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var appId = currentAppProvider();
        if (appId is null)
            return; //无激活设计器页签：不派工(视同停止)

        //防御性兜底：仅拾取前序任务全部Done的Doing任务(派工已在拖拽层门控，此处只防旁路路径)
        var candidates = await tasks.QueryAsync(AITaskStatus.Doing, appId, ct).ConfigureAwait(false);
        AITask? task = null;
        foreach (var candidate in candidates)
        {
            var ready = true;
            foreach (var dep in candidate.DependsOn)
            {
                var pre = await tasks.GetAsync(dep, ct).ConfigureAwait(false);
                if (pre is { Status: not AITaskStatus.Done }) //前序已删视为满足
                {
                    ready = false;
                    break;
                }
            }
            if (ready)
            {
                task = candidate;
                break;
            }
        }
        if (task is null)
            return;

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _running = new Running(task, runCts);
        TaskStarted?.Invoke(task);
        try
        {
            _ = MonitorAppSwitchAsync(appId.Value, runCts); //应用切换视同优雅停止
            if (!string.IsNullOrEmpty(task.PendingAnswer))
                await workflow.ResumeAsync(task, task.PendingAnswer!, runCts.Token).ConfigureAwait(false);
            else
                await workflow.RunAsync(task, runCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _running = null;
            TaskFinished?.Invoke(task);
        }
    }

    private async Task MonitorAppSwitchAsync(int runAppId, CancellationTokenSource runCts)
    {
        while (!runCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, runCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (currentAppProvider() != runAppId)
            {
                runCts.Cancel(); //执行中任务保持Doing，切回后续跑
                return;
            }
        }
    }

    private void OnTaskChanged(AITask task)
    {
        var running = _running;
        if (running is not null && running.Task.Id == task.Id && task.Status != AITaskStatus.Doing)
        {
            //被拖离Doing(取消/搁置/删除)：取消本轮，管道不回写状态
            try
            {
                running.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                //本轮已结束
            }
        }
    }
}
