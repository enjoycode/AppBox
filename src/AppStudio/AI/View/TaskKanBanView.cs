using System.Text;
using System.Text.RegularExpressions;
using AppBoxCore;
using PixUI;
using PixUI.KanBan;
using PixUI.Markdown;

namespace AppBoxDesign.AI;

/// <summary>
/// AI任务看板(宿主：AI Designer上栏)：四列=AITaskStatus五态的展示分组(Todo/Doing/待人工各一列；Done与Failed合并为末列「已完成/失败」，卡头彩字角标区分)；卡片含Tag色彩/Attempt/卡片摘要(Summary字段，空则按状态回退现算)/Plan进度；
/// 拖拽=状态机白名单(OnAllowDrag禁拖Done；OnAllowDrop按矩阵+DependsOn门控，非法回弹)；
/// CardMoved经ITaskStore.UpsertAsync回写(存储是唯一真相，异常Reload还原)；
/// 同列重排v1不持久化(Reload还原)；Changed事件经SynchronizationContext编组回UI线程刷新。
/// 宿主切换应用时以新appId重建实例，移除前先调Detach退订。
/// </summary>
internal sealed class TaskKanBanView : View
{
    //列头状态色点：色彩语言沿用卡片既有配色(待人工=#B26A00、已完成=#2E7D32 与卡内色同源)
    private static readonly (AITaskStatus[] Statuses, string Title, Color Accent)[] ColumnDefs =
    [
        ([AITaskStatus.Todo], "待办", new Color(0xFF455A64)),
        ([AITaskStatus.Doing], "进行中", new Color(0xFF1976D2)),
        ([AITaskStatus.WaitingForHuman], "待人工", new Color(0xFFB26A00)),
        ([AITaskStatus.Done, AITaskStatus.Failed], "已完成/失败", new Color(0xFF2E7D32)),
    ];

    private readonly ITaskStore _tasks;
    private readonly int _appId;
    private readonly DesignContext _designContext;
    private readonly KanBanController<AITask> _controller = new();
    private readonly Dictionary<AITaskStatus, KanBanColumn<AITask>> _columnsByStatus = [];
    private readonly Dictionary<KanBanColumn<AITask>, AITaskStatus[]> _statusesByColumn = [];
    private readonly Dictionary<int, AITask> _snapshot = [];
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private readonly Dictionary<(int, AITaskStatus), DateTime> _blockNotified = [];

    public TaskKanBanView(ITaskStore tasks, int appId, DesignContext designContext)
    {
        _tasks = tasks;
        _appId = appId;
        _designContext = designContext;

        foreach (var (statuses, title, accent) in ColumnDefs)
        {
            var column = new KanBanColumn<AITask>(title) { AccentColor = accent };
            foreach (var status in statuses)
                _columnsByStatus[status] = column;
            _statusesByColumn[column] = statuses;
            _controller.Columns.Add(column);
        }

        _controller.OnAllowDrag = t => t.Status != AITaskStatus.Done;
        _controller.OnAllowDrop = CanDrop;
        _controller.CardMoved += OnCardMoved;
        _controller.OnCardTap = ShowDetails; //整卡点击开详情(替代原卡内"详情"按钮，为卡片省一行高度)
        _tasks.Changed += OnTaskChanged;

        Child = new Container
        {
            Padding = EdgeInsets.All(10),
            FillColor = new Color(0xFFEEEEEE),
            Child = new KanBanView<AITask>(_controller, BuildCard),
        };
        _ = ReloadAsync();
    }

    /// <summary>宿主移除本视图前调用：退订存储事件</summary>
    public void Detach() => _tasks.Changed -= OnTaskChanged;

    private void OnTaskChanged(AITask task)
    {
        if (task.AppId != _appId)
            return;
        (_uiContext ?? SynchronizationContext.Current)?.Post(
            _ => _ = ReloadAsync(), null);
    }

    private async Task ReloadAsync()
    {
        try
        {
            var all = await _tasks.QueryAsync(null, _appId).ConfigureAwait(false);
            foreach (var (statuses, _, _) in ColumnDefs)
            {
                var column = _columnsByStatus[statuses[0]];
                column.Cards.Clear();
                var matched = all.Where(t => statuses.Contains(t.Status));
                //末列(已完成/失败合并列)按UpdatedAt倒序(最近一次状态变更回写时刻即完成/失败时刻)：最近完成的卡置顶，免向下翻找；其余列保持CreatedAt升序
                var sorted = statuses.Contains(AITaskStatus.Done)
                    ? matched.OrderByDescending(t => t.UpdatedAt)
                    : matched.OrderBy(t => t.CreatedAt);
                foreach (var task in sorted)
                    column.Cards.Add(task);
            }

            _snapshot.Clear();
            foreach (var task in all)
                _snapshot[task.Id] = task;

            (_uiContext ?? SynchronizationContext.Current)?.Post(_ => _controller.Refresh(), null);
        }
        catch (Exception e)
        {
            TraceLog("看板刷新失败：" + e.Message);
        }
    }

    private static void TraceLog(string message) => System.Diagnostics.Trace.TraceWarning(message);

    #region ====拖拽白名单====

    private bool CanDrop(KanBanColumn<AITask> targetColumn, AITask task, DragEvent dragEvent)
    {
        var from = task.Status;
        var toStatuses = _statusesByColumn[targetColumn];
        if (toStatuses.Contains(from))
            return true; //组内重排允许放置(合并列含Done/Failed两态)，CardMoved里统一Reload还原(v1不持久化列内顺序)
        if (toStatuses.Length != 1 || !TaskTransitions.IsAllowedTransition(from, toStatuses[0]))
            return false; //跨列迁移仅指向单状态列；多状态目标列(合并列)只接受组内重排
        var to = toStatuses[0];
        if (from == AITaskStatus.Todo && to == AITaskStatus.Doing &&
            !TaskTransitions.DependenciesSatisfied(task, _snapshot, out var missing))
        {
            NotifyBlocked(task, missing);
            return false;
        }

        return true;
    }

    private void NotifyBlocked(AITask task, List<string> missing)
    {
        var key = (task.Id, AITaskStatus.Doing);
        var now = DateTime.Now;
        if (_blockNotified.TryGetValue(key, out var last) && (now - last).TotalSeconds < 2)
            return; //拖拽悬停会反复触发OnAllowDrop，同目标2秒内只提示一次
        _blockNotified[key] = now;
        Window.NotifyInfo($"前序未完成，暂不可派工：{string.Join("、", missing)}");
    }

    private void OnCardMoved(KanBanColumn<AITask> sourceColumn, int sourceIndex,
        KanBanColumn<AITask> targetColumn, int targetIndex)
    {
        var task = targetColumn.Cards[targetIndex];
        var from = task.Status;
        var toStatuses = _statusesByColumn[targetColumn];
        if (toStatuses.Contains(from))
        {
            _ = ReloadAsync(); //还原列内顺序
            return;
        }

        _ = ApplyTransitionAsync(task, from, toStatuses[0]);
    }

    private async Task ApplyTransitionAsync(AITask task, AITaskStatus from, AITaskStatus to)
    {
        try
        {
            switch (from, to)
            {
                case (AITaskStatus.Todo, AITaskStatus.Doing):
                    task.Status = AITaskStatus.Doing;
                    break;
                case (AITaskStatus.Doing, AITaskStatus.Todo):
                    task.Status = AITaskStatus.Todo; //取消本轮由Runner经Changed完成，Attempt保留
                    break;
                case (AITaskStatus.WaitingForHuman, AITaskStatus.Doing):
                    await ResumeViaDialogAsync(task);
                    return; //对话框内部落库
                case (AITaskStatus.WaitingForHuman, AITaskStatus.Todo):
                    task.Status = AITaskStatus.Todo;
                    task.Question = null;
                    task.Reason = null;
                    task.PendingAnswer = null;
                    break;
                case (AITaskStatus.Failed, AITaskStatus.Doing):
                case (AITaskStatus.Failed, AITaskStatus.Todo):
                    task.Attempt = 0; //重试新一轮：Plan保留，续跑自首个非Done步骤
                    task.Status = to;
                    break;
                default:
                    _ = ReloadAsync();
                    return;
            }

            //拖卡转换(派工/取消/搁置/重试)统一把摘要复位为目标，清陈旧的问题/结果摘要；
            //待人工→进行中走对话框不到此处，由ApplyResumeAsync单独复位
            task.Summary = TaskSummary.FromGoal(task.Description);
            await _tasks.UpsertAsync(task);
        }
        catch (Exception e)
        {
            TraceLog($"卡状态回写失败({task.Id})：{e.Message}");
            _ = ReloadAsync(); //存储是唯一真相，失败即还原视图
        }
    }

    /// <summary>待人工恢复：弹回答对话框(Choice必填；Review/Recovery可空=通过/重试意向)</summary>
    private async Task ResumeViaDialogAsync(AITask task)
    {
        _resumeTargetTask = task; //供ConfirmResume落库取回
        var reason = task.Reason ?? WaitReason.Choice;
        var editorController = new MarkdownEditorController();
        var editor = new MarkdownEditor(editorController, FormatQuestionContext(task, reason));

        var result = await Window.ShowDialogAsync("处置待人工",
            _ => new Container()
            {
                Padding = EdgeInsets.All(10),
                Child = new Column
                {
                    Alignment = HorizontalAlignment.Left,
                    Spacing = 8,
                    Children =
                    [
                        // 提示语直接用 Text(贴合内容高度)。不可用 Container 包裹：PixUI 的 Container 默认 IsLayoutTight=false，
                        // 会撑满 Column 分给它的全部高度；作为首个子级吃满整列后，下方 Expanded 内的编辑器高度为 0，OnPaint 因 H<=0 不绘制。
                        new Text($"原因：{Cn(reason)}。请在下方回答(Choice必填；Review/Recovery留空表示通过/重试)后确认。")
                        {
                            FontSize = 12f, TextColor = Colors.Gray
                        },
                        new Expanded(new Container
                        {
                            Child = editor,
                        }),
                    ],
                }
            },
            dlg => new Container()
            {
                Height = Button.DefaultHeight + 20,
                Padding = EdgeInsets.All(10),
                Child = new Row(VerticalAlignment.Middle, 10)
                {
                    Children =
                    {
                        new Expanded(),
                        new Button("搁置(拖回待办可再点)") { OnTap = _ => dlg.Close(DialogResult.Cancel) },
                        new Button("确认恢复") { OnTap = _ => ConfirmResume(dlg, editor, reason) },
                    },
                }
            },
            new Size(560, 420));

        if (result != DialogResult.OK)
            _ = ReloadAsync(); //取消：还原拖拽
    }

    private void ConfirmResume(Dialog dlg, MarkdownEditor editor, WaitReason reason)
    {
        //编辑器内容 = FormatQuestionContext 的问题上下文 + 人工在 AnswerHeading 下输入的内容；仅截取该标题之后的部分作为回答。
        //不能沿用 IndexOf("\n## ")：它会命中"## 待人工问题"一节的分节符，把问题原文也带进回答。
        var text = editor.Markdown;
        var headingIndex = text.IndexOf(AnswerHeading, StringComparison.Ordinal);
        var body = headingIndex >= 0
            ? text[(headingIndex + AnswerHeading.Length)..].Trim()
            : text.Trim();

        //剥掉未改写的建议段(与 FormatQuestionContext 同源)：原样保留视为未回答——Choice 必填校验、Review/Recovery 留空语义均不变；
        //在建议之后直接续写而未删除建议时，剥前缀后同样得到干净回答
        var hint = SuggestionHint(reason);
        if (body.StartsWith(hint, StringComparison.Ordinal))
            body = body[hint.Length..].Trim();

        if (reason == WaitReason.Choice && string.IsNullOrWhiteSpace(body))
        {
            Window.NotifyError("待选择(Choice)必须填写回答");
            return;
        }

        dlg.Close(DialogResult.OK);
        _ = ApplyResumeAsync(reason, body);
    }

    private AITask? _resumeTargetTask; //打开对话框前记录目标卡，ConfirmResume落库时取回

    private async Task ApplyResumeAsync(WaitReason reason, string body)
    {
        var task = _resumeTargetTask;
        if (task is null)
            return;
        _resumeTargetTask = null;

        if (string.IsNullOrWhiteSpace(body))
        {
            //空回答：重新派工(自首个非Done步骤)，清Attempt与待人工字段
            task.PendingAnswer = null;
            task.Question = null;
            task.Reason = null;
            task.Attempt = 0;
        }
        else
        {
            task.PendingAnswer = body;
        }

        task.Status = AITaskStatus.Doing;
        task.Summary = TaskSummary.FromGoal(task.Description); //恢复即回目标显示(补Runner启动前的空窗)
        await _tasks.UpsertAsync(task);
    }

    /// <summary>回答对话框中人工输入区的标题；由 FormatQuestionContext 生成、ConfirmResume 据此截取回答，单一来源防止两处漂移</summary>
    private const string AnswerHeading = "## 人工回答";

    /// <summary>答案区建议段落：既是"人工回答"标题下紧随的可输入段落(光标落点)，也是填写指引；
    /// 由 FormatQuestionContext 生成、ConfirmResume 按同一起点剥离，单一来源防止两处漂移</summary>
    private static string SuggestionHint(WaitReason reason) => reason switch
    {
        WaitReason.Choice => "(请回复选项，如：A；可补充理由)",
        WaitReason.Review => "(请填写审核意见；留空=通过)",
        _ => "(请填写处理意见，如：重试；留空=重试)",
    };

    private string FormatQuestionContext(AITask task, WaitReason reason) =>
        "## 任务：" + task.Title + "\n\n## 待人工问题(" + Cn(reason) + ")\n\n" +
        (string.IsNullOrWhiteSpace(task.Question) ? "(无问题文本)" : FormatAppRefs(task.Question)) + "\n\n" +
        AnswerHeading + "\n\n" + SuggestionHint(reason);

    #endregion

    #region ====卡片渲染====

    private Widget BuildCard(AITask task)
    {
        var column = new Column(HorizontalAlignment.Left, 4);

        var head = new Row(VerticalAlignment.Middle, 6);
        head.Children.Add(new Text(task.Tag == AITaskTag.Feature ? "功能" : "修复")
        {
            FontSize = 11f,
            TextColor = task.Tag == AITaskTag.Feature ? new Color(0xFF1565C0) : new Color(0xFFB26A00),
        });
        head.Children.Add(new Expanded(new Text(task.Title) { FontSize = 13f, MaxLines = 2 }));
        //Done/Failed合并列的区分角标：卡头右端彩字(绿=已完成，红=失败)；其余列状态单一不显示
        if (task.Status is AITaskStatus.Done or AITaskStatus.Failed)
            head.Children.Add(new Text(task.Status == AITaskStatus.Done ? "已完成" : "失败")
            {
                FontSize = 11f,
                TextColor = task.Status == AITaskStatus.Done ? new Color(0xFF2E7D32) : new Color(0xFFC62828),
            });
        column.Children.Add(head);

        var progress = PlanProgress(task);
        var meta = new StringBuilder();
        meta.Append("#").Append(task.Id).Append("  "); //编号前置显示：用户可在聊天中按@Id指向卡片
        if (progress.Length > 0)
            meta.Append(progress).Append("  ");
        meta.Append("尝试 ").Append(task.Attempt).Append("/").Append(task.MaxAttempt);
        column.Children.Add(new Text(meta.ToString()) { FontSize = 11f, TextColor = Colors.Gray });

        //摘要行：优先管线落盘的Summary字段，旧任务(空)按状态回退现算；待人工卡保留橙色"待处置·{原因}："前缀
        var stored = task.Summary;
        var summary = string.IsNullOrWhiteSpace(stored) ? TaskSummary.For(task) : stored;
        if (task.Status == AITaskStatus.WaitingForHuman)
        {
            var reasonLine = "待处置·" + Cn(task.Reason ?? WaitReason.Choice);
            if (summary.Length > 0)
                reasonLine += "：" + FormatAppRefs(summary);
            column.Children.Add(
                new Text(reasonLine) { FontSize = 11f, TextColor = new Color(0xFFB26A00), MaxLines = 3 });
        }
        else if (summary.Length > 0)
            column.Children.Add(new Text(FormatAppRefs(summary))
                { FontSize = 11f, TextColor = Colors.Gray, MaxLines = 2 });

        if (task.Status == AITaskStatus.Todo &&
            !TaskTransitions.DependenciesSatisfied(task, _snapshot, out var missing))
            column.Children.Add(new Text("待前序：" + string.Join("、", missing))
                { FontSize = 11f, TextColor = new Color(0xFF8E24AA), MaxLines = 2 });

        return column;
    }

    private static string PlanProgress(AITask task)
    {
        if (task.Plan is not { Count: > 0 } plan)
            return string.Empty;
        var done = plan.Count(s => s.Status == AITaskStatus.Done);
        return $"进度 {done}/{plan.Count}";
    }

    private static string Cn(AITaskStatus status) => status switch
    {
        AITaskStatus.Todo => "待办",
        AITaskStatus.Doing => "进行中",
        AITaskStatus.WaitingForHuman => "待人工",
        AITaskStatus.Done => "已完成",
        _ => "失败",
    };

    private static string Cn(WaitReason reason) => reason switch
    {
        WaitReason.Review => "待审核",
        WaitReason.Choice => "待选择",
        _ => "异常待恢复",
    };

    #endregion

    #region ====详情对话框====

    private void ShowDetails(AITask task)
    {
        var editorController = new MarkdownEditorController();
        var editor = new MarkdownEditor(editorController, FormatDetails(task));
        var canDelete = TaskTransitions.CanDelete(task);

        Window.ShowDialog("任务详情",
            _ => new Container
            {
                Padding = EdgeInsets.All(10),
                Child = editor,
            },
            d => new Container()
            {
                Height = Button.DefaultHeight + 10 + 10,
                Padding = EdgeInsets.All(10),
                Child = BuildDetailsFooter(d, task, canDelete),
            },
            new Size(660, 520));
    }

    /// <summary>任务详情对话框底栏：LLM日志(仅待人工/已完成/失败显示——会话已完整或已归档；
    /// 其余状态无会话或会话不完整，不显示)→删除→关闭</summary>
    private Widget BuildDetailsFooter(Dialog d, AITask task, bool canDelete)
    {
        var row = new Row(VerticalAlignment.Middle, 10);
        row.Children.Add(new Expanded());
        if (task.Status is AITaskStatus.WaitingForHuman or AITaskStatus.Done or AITaskStatus.Failed)
            row.Children.Add(new Button("LLM日志") { OnTap = _ => ShowLlmLog(task) });
        row.Children.Add(new Button("删除") { Enabled = canDelete, OnTap = _ => DeleteTask(d, task) });
        row.Children.Add(new Button("关闭") { OnTap = _ => d.Close(DialogResult.Cancel) });
        return row;
    }

    /// <summary>任务LLM日志：编排主会话与步骤会话存档拼Markdown二级查看(TaskLlmLog)；
    /// 对话框经Overlay堆叠于详情对话框之上，关闭即回详情层</summary>
    private void ShowLlmLog(AITask task)
    {
        var editor = new MarkdownEditor(new MarkdownEditorController(),
            TaskLlmLog.Build(task, AIRuntime.Sessions, FormatAppRefs));
        Window.ShowDialog("任务LLM日志",
            _ => new Container
            {
                Padding = EdgeInsets.All(10),
                Child = editor,
            },
            d => new Container()
            {
                Height = Button.DefaultHeight + 10 + 10,
                Padding = EdgeInsets.All(10),
                Child = new Row(VerticalAlignment.Middle, 10)
                {
                    Children =
                    {
                        new Expanded(),
                        new Button("关闭") { OnTap = _ => d.Close(DialogResult.Cancel) },
                    },
                }
            },
            new Size(720, 560));
    }

    private async void DeleteTask(Dialog dlg, AITask task)
    {
        dlg.Close(DialogResult.Cancel);
        var result = await Window.ShowConfirmDialogAsync("删除任务", $"确定删除「{task.Title}」？其将作为其他任务前序时按已满足处理。");
        if (result != DialogResult.Yes)
            return;
        if (!TaskTransitions.CanDelete(task))
        {
            Window.NotifyError("执行中/待人工卡不可删除：请先拖回待办");
            _ = ReloadAsync();
            return;
        }

        await _tasks.DeleteAsync(task.Id);
    }

    private string FormatDetails(AITask task)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# " + task.Title);
        sb.AppendLine();
        sb.AppendLine($"- 任务ID：{task.Id}");
        sb.AppendLine($"- 标签：{Cn(task.Tag)}  状态：{Cn(task.Status)}  尝试：{task.Attempt}/{task.MaxAttempt}");
        sb.AppendLine($"- 创建：{task.CreatedAt:yyyy-MM-dd HH:mm}  更新：{task.UpdatedAt:yyyy-MM-dd HH:mm}");
        if (!string.IsNullOrWhiteSpace(task.SessionId))
            sb.AppendLine("- 主会话：" + task.SessionId);
        sb.AppendLine();
        sb.AppendLine("## 设计文档");
        sb.AppendLine();
        sb.AppendLine(string.IsNullOrWhiteSpace(task.Description) ? "(空)" : FormatAppRefs(task.Description));
        sb.AppendLine();
        sb.AppendLine("## 执行计划");
        sb.AppendLine();
        if (task.Plan is not { Count: > 0 })
            sb.AppendLine("(未规划)");
        else
            foreach (var step in task.Plan)
                sb.AppendLine($"- 步骤{step.Index + 1}｜{step.TargetType}｜{string.Join(", ", step.TargetModels)}｜" +
                              $"{(step.IsNew ? "新建" : "修改")}｜{Cn(step.Status)}｜{FormatAppRefs(step.DesignPoints)}");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(task.Question))
            sb.AppendLine("## 待人工问题(" + Cn(task.Reason ?? WaitReason.Choice) + ")").AppendLine()
                .AppendLine(FormatAppRefs(task.Question)).AppendLine();
        if (!string.IsNullOrWhiteSpace(task.PendingAnswer))
            sb.AppendLine("## 待消费回答").AppendLine().AppendLine(task.PendingAnswer).AppendLine();
        sb.AppendLine("## 触达模型");
        sb.AppendLine();
        if (task.TouchedModels is not { Count: > 0 })
            sb.AppendLine("(无)");
        else
            foreach (var id in task.TouchedModels)
                sb.AppendLine("- " + FormatModelRef(id));
        sb.AppendLine();
        sb.AppendLine("## 结果");
        sb.AppendLine();
        sb.AppendLine(string.IsNullOrWhiteSpace(task.Result) ? "(无)" : FormatAppRefs(task.Result));
        if (task.DependsOn.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 前序任务");
            foreach (var dep in task.DependsOn)
            {
                var state = _snapshot.TryGetValue(dep, out var pre) ? pre.Title + "·" + Cn(pre.Status) : "(已删除，视为满足)";
                sb.AppendLine("- " + state);
            }
        }

        return sb.ToString();
    }

    /// <summary>触达模型以"名称(ID)"呈现——裸ModelId为编码长整数不可读；模型已删除(设计树解析不到)时兜底"ID(模型已删除)"</summary>
    private string FormatModelRef(ModelId id)
    {
        var name = _designContext.DesignTree.FindModelNode(id)?.Model.Name;
        return name is null ? $"{id.Value}(模型已删除)" : $"{name}({id.Value})";
    }

    /// <summary>LLM产出文本(Description/DesignPoints/Question/Result)中的裸应用ID呈现前归一为"名称(AppId)"——
    /// 仅替换独立数字令牌(前后非数字且非左括号，避免已带括号形式被二次包裹)；应用名解析不到时原样返回。</summary>
    private string FormatAppRefs(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text ?? "";
        var name = _designContext.DesignTree.FindApplicationNode(_appId)?.Model.Name;
        if (string.IsNullOrWhiteSpace(name))
            return text;
        var id = _appId.ToString();
        return Regex.Replace(text, $"(?<![\\d(（]){id}(?!\\d)", _ => $"{name}({id})");
    }

    private static string Cn(AITaskTag tag) => tag == AITaskTag.Feature ? "功能需求" : "Bug修复";

    #endregion
}