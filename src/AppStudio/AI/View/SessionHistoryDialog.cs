using System.Globalization;
using PixUI;

namespace AppBoxDesign.AI;

/// <summary>
/// 会话历史对话框：列出该应用PM会话的归档件(SessionStore.ArchiveSession产物，pm-chat-{appId}-{时间戳}.json)，
/// 每行可重命名显示名(旁路.meta元数据；无手动名称时回退首条用户消息，再回退时间戳)、删除或恢复——
/// 恢复时先把现行会话归档留存，再把选中归档改回现行会话(由宿主重载并续聊)。
/// </summary>
internal sealed class SessionHistoryDialog : Dialog
{
    public SessionHistoryDialog(UIWindow? window, int appId, bool hasCurrentSession,
        string? currentSessionPreview, IReadOnlyList<ArchivedSession> archives)
        : base(window)
    {
        _appId = appId;
        _hasCurrentSession = hasCurrentSession;
        _currentSessionPreview = TruncatePreview(currentSessionPreview);
        _items.AddRange(archives);
        _listState = new RxValue<int>(_items.Count);
        _notice = new RxValue<string>(BuildNotice());
        Title.Value = "Session History";
        Width = 520;
        Height = Math.Clamp(165 + 57 * _items.Count + (hasCurrentSession ? 57 : 0), 300, 520);
    }

    /// <summary>当前会话行与归档行共用的首条用户消息截断长度</summary>
    private const int PreviewMaxLength = 60;

    private readonly int _appId;
    private readonly bool _hasCurrentSession;
    private readonly string? _currentSessionPreview;
    private readonly RxValue<int> _listState;
    private readonly RxValue<string> _notice;
    private readonly List<ArchivedSession> _items = [];
    private readonly ListViewController<ArchivedSession> _listController = new();

    /// <summary>选中恢复的归档文件名；未恢复(关闭)为null</summary>
    public string? RestoreFileName { get; private set; }

    protected override Widget BuildBody()
    {
        if (_items.Count == 0 && !_hasCurrentSession)
            return BuildEmptyState();
        var children = new List<Widget>
        {
            new Container
            {
                Height = 38,
                Padding = EdgeInsets.Only(16, 10, 16, 10),
                FillColor = Colors.Gray.WithAlpha(24),
                Child = new Text(_notice)
                {
                    FontSize = 12,
                    TextColor = Colors.Gray
                }
            }
        };
        if (_hasCurrentSession)
            children.Add(BuildCurrentRow());
        children.Add(new Expanded(new Conditional<int>(_listState)
            .When(count => count == 0, BuildEmptyState)
            .When(_ => true, () => new ListView<ArchivedSession>(BuildItem, null, _listController))));
        return new Column { Children = children };
    }

    private string BuildNotice()
    {
        if (_items.Count == 0)
            return "No archived sessions yet.";
        var count = _items.Count == 1 ? "1 archived session" : $"{_items.Count} archived sessions";
        return $"{count}. Restoring an archive first archives the current session.";
    }

    private Widget BuildCurrentRow() => new Column
    {
        Children =
        [
            new Container
            {
                Height = 56,
                Padding = EdgeInsets.Only(16, 10, 12, 10),
                FillColor = Colors.Orange.WithAlpha(18),
                Child = new Row(VerticalAlignment.Middle, 10)
                {
                    Children =
                    [
                        new Icon(MaterialIcons.Circle)
                        {
                            Size = 10,
                            Color = Colors.Orange
                        },
                        new Expanded
                        {
                            Child = new Column(HorizontalAlignment.Left, 3)
                            {
                                Children =
                                [
                                    new Text("Current session"),
                                    new Text(_currentSessionPreview ?? "No messages yet")
                                    {
                                        FontSize = 12,
                                        TextColor = Colors.Gray
                                    }
                                ]
                            }
                        }
                    ]
                }
            },
            new Container
            {
                Height = 1,
                FillColor = Colors.Gray.WithAlpha(40)
            }
        ]
    };

    private static string? TruncatePreview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= PreviewMaxLength ? text : text[..PreviewMaxLength] + "…";
    }

    private Widget BuildEmptyState() => new Center
    {
        Child = new Column(HorizontalAlignment.Center, 10)
        {
            Children =
            [
                new Icon(MaterialIcons.History)
                {
                    Size = 40,
                    Color = Colors.Gray
                },
                new Text("No archived sessions"),
                new Text("Reset the conversation to keep the current session here.")
                {
                    FontSize = 12,
                    TextColor = Colors.Gray
                }
            ]
        }
    };

    protected override Widget BuildFooter() => new Container
    {
        Height = Button.DefaultHeight + 20 + 20,
        Padding = EdgeInsets.All(20),
        Child = new Row(VerticalAlignment.Middle, 20)
        {
            Children =
            [
                new Expanded(),
                new Button("Close")
                {
                    Width = 80,
                    Fill = ButtonFill.Outline,
                    FillColor = Colors.Gray,
                    TextColor = Theme.TextColor,
                    OnTap = _ => Close(DialogResult.Cancel)
                }
            ]
        }
    };

    private Widget BuildItem(ArchivedSession value, int index)
    {
        var hasTitle = !string.IsNullOrWhiteSpace(value.Title);
        var preview = hasTitle ? null : TruncatePreview(value.FirstUserMessage);
        var hasPreview = !string.IsNullOrWhiteSpace(preview);
        var timestamp = value.ArchivedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var displayTitle = hasTitle ? value.Title! : hasPreview ? preview! : timestamp;
        var subtitle = hasTitle || hasPreview ? timestamp : "No display name";
        return new Column
        {
            Children =
            [
                new Container
                {
                    Height = 56,
                    Padding = EdgeInsets.Only(16, 10, 12, 10),
                    Child = new Row(VerticalAlignment.Middle, 10)
                    {
                        Children =
                        [
                            new Expanded
                            {
                                Child = new Column(HorizontalAlignment.Left, 3)
                                {
                                    Children =
                                    [
                                        new Text(displayTitle),
                                        new Text(subtitle)
                                        {
                                            FontSize = 12,
                                            TextColor = Colors.Gray
                                        }
                                    ]
                                }
                            },
                            new Row(VerticalAlignment.Middle, 0)
                            {
                                Children =
                                [
                                    new Button(null, MaterialIcons.Edit)
                                    {
                                        Width = 28,
                                        Fill = ButtonFill.Transparent,
                                        TextColor = Theme.TextColor,
                                        OnTap = _ => OnRename(value)
                                    },
                                    new Button(null, MaterialIcons.Delete)
                                    {
                                        Width = 28,
                                        Fill = ButtonFill.Transparent,
                                        TextColor = Colors.Red,
                                        OnTap = _ => OnDelete(value)
                                    }
                                ]
                            },
                            new Button("Restore")
                            {
                                Width = 76,
                                Fill = ButtonFill.Outline,
                                FillColor = Theme.AccentColor,
                                TextColor = Theme.TextColor,
                                OnTap = _ => OnRestore(value)
                            }
                        ]
                    }
                },
                new Container
                {
                    Height = 1,
                    FillColor = Colors.Gray.WithAlpha(40)
                }
            ]
        };
    }

    private async void OnRename(ArchivedSession value)
    {
        State<string> input = value.Title ?? "";
        var result = await Window.ShowTextInputDialogAsync("Rename Session", "Display name:", input,
            new Size(360, 220));
        if (result != DialogResult.OK)
            return;
        var title = input.Value.Trim();
        if (title.Length > SessionStore.MaxArchiveTitleLength)
        {
            Window.NotifyError($"Display name cannot exceed {SessionStore.MaxArchiveTitleLength} characters.");
            return;
        }

        if (!ProjectManagerAgent.RenameSessionArchive(_appId, value.FileName, title))
        {
            Window.NotifyError("Rename failed. The archive may have changed.");
            return;
        }

        var index = _items.FindIndex(item => item.FileName == value.FileName);
        if (index >= 0)
            _items[index] = value with { Title = title.Length == 0 ? null : title };
        _listController.Refresh();
    }

    private async void OnDelete(ArchivedSession value)
    {
        var title = !string.IsNullOrWhiteSpace(value.Title)
            ? value.Title!
            : TruncatePreview(value.FirstUserMessage)
              ?? value.ArchivedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var result = await Window.ShowConfirmDialogAsync("Delete Session",
            $"Delete \"{title}\"? This cannot be undone.");
        if (result != DialogResult.Yes)
            return;

        if (!ProjectManagerAgent.DeleteSessionArchive(_appId, value.FileName))
        {
            Window.NotifyError("Delete failed. The archive may have changed.");
            return;
        }

        _items.RemoveAll(item => item.FileName == value.FileName);
        _listState.Value = _items.Count;
        _notice.Value = BuildNotice();
        if (_items.Count > 0)
            _listController.Refresh();
    }

    private void OnRestore(ArchivedSession value)
    {
        RestoreFileName = value.FileName;
        Close(DialogResult.OK);
    }

    protected override void OnMounted()
    {
        base.OnMounted();
        _listController.DataSource = _items;
    }
}