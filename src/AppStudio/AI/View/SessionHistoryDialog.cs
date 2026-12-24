using System.Globalization;
using PixUI;

namespace AppBoxDesign.AI;

/// <summary>
/// 会话历史对话框：列出该应用PM会话的归档件(SessionStore.ArchiveSession产物，pm-chat-{appId}-{时间戳}.json)，
/// 每行提供"恢复"——恢复时先把现行会话归档留存，再把选中归档改回现行会话(由宿主重载并续聊)。
/// </summary>
internal sealed class SessionHistoryDialog : Dialog
{
    public SessionHistoryDialog(UIWindow? window, IReadOnlyList<ArchivedSession> archives)
        : base(window)
    {
        _archives = archives;
        Title.Value = "Session History";
        Width = 420;
        Height = 360;
    }

    private readonly IReadOnlyList<ArchivedSession> _archives;
    private readonly ListViewController<ArchivedSession> _listController = new();

    /// <summary>选中恢复的归档文件名；未恢复(关闭)为null</summary>
    public string? RestoreFileName { get; private set; }

    protected override Widget BuildBody() => _archives.Count == 0
        ? new Center { Child = new Text("No archived sessions") }
        : new Container
        {
            Padding = EdgeInsets.All(10),
            Child = new ListView<ArchivedSession>(BuildItem, null, _listController)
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
                new Button("Close") { Width = 80, OnTap = _ => Close(DialogResult.Cancel) }
            ]
        }
    };

    private Widget BuildItem(ArchivedSession value, int index) => new Row(VerticalAlignment.Middle, 10)
    {
        Children =
        [
            new Expanded
            {
                Child = new Text(value.ArchivedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
            },
            new Button("Restore") { OnTap = _ => OnRestore(value) }
        ]
    };

    private void OnRestore(ArchivedSession value)
    {
        RestoreFileName = value.FileName;
        Close(DialogResult.OK);
    }

    protected override void OnMounted()
    {
        base.OnMounted();
        _listController.DataSource = _archives.ToList();
    }
}
