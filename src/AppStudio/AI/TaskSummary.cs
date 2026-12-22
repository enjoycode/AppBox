using System.Text;
using System.Text.RegularExpressions;

namespace AppBoxDesign.AI;

/// <summary>卡片摘要生成(确定性函数，不引LLM)：FromGoal取设计文档"目标"小节，FromText通用压平(Question/Result)，
/// For按状态选择(旧任务Summary为空时的渲染回退)。输出一律折叠为单行并按MaxLength截断；
/// 卡片照排呈现(应用名归一在视图侧)，全文见详情对话框。</summary>
internal static class TaskSummary
{
    /// <summary>摘要长度上限：卡片显示约两行(约70字)，留余量并控制tasks.json体积</summary>
    public const int MaxLength = 200;

    /// <summary>按状态选择：待人工→问题、Done/Failed→结果、其余→目标；供Summary为空的旧任务渲染回退</summary>
    public static string For(AITask task) => task.Status switch
    {
        AITaskStatus.WaitingForHuman => FromText(task.Question),
        AITaskStatus.Done or AITaskStatus.Failed => FromText(task.Result),
        _ => FromGoal(task.Description),
    };

    /// <summary>取设计文档"目标"小节：标题文本以"目标"起始(负向断言排除"目标模型"等同前缀小节)，内容至下一个标题为止；
    /// 无小节或无内容返回空串(著述规范不强制目标小节，BugFix文档即无，卡片保持空白)</summary>
    public static string FromGoal(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return "";
        var lines = new List<string>();
        var inGoal = false;
        var inFence = false;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split("\n"))
        {
            var line = raw.Trim();
            if (line.StartsWith("```"))
            {
                inFence = !inFence;
                continue;
            }

            if (inFence)
                continue;
            if (IsHeading(line, out var heading))
            {
                inGoal = Regex.IsMatch(heading, "^目标(?!模型)");
                continue;
            }

            if (!inGoal || !IsPreviewable(line))
                continue; //非目标小节、空行、表格行与水平分隔线不入摘要
            lines.Add(Clean(Regex.Replace(line, "^(?:[-*+]\\s+|(?:>\\s*)+)", "")));
        }

        return Collapse(lines);
    }

    /// <summary>通用压平(Question/Result)：跳代码围栏、表格行、水平分隔线与空行；正文行优先，
    /// 纯标题文档无正文时退回标题行(宁可显示栏目名也不空白)</summary>
    public static string FromText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return "";
        var body = new List<string>();
        var headings = new List<string>();
        var inFence = false;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split("\n"))
        {
            var line = raw.Trim();
            if (line.StartsWith("```"))
            {
                inFence = !inFence;
                continue;
            }

            if (inFence || !IsPreviewable(line))
                continue; //围栏内内容、表格行、水平分隔线与空行不入预览
            if (IsHeading(line, out var heading))
            {
                headings.Add(Clean(heading));
                continue;
            }

            body.Add(Clean(Regex.Replace(line, "^(?:[-*+]\\s+|(?:>\\s*)+)", "")));
        }

        return Collapse(body.Count > 0 ? body : headings);
    }

    private static bool IsHeading(string line, out string text)
    {
        if (!Regex.IsMatch(line, "^#{1,6}($|\\s)"))
        {
            text = "";
            return false;
        }

        text = Regex.Replace(line, "^#{1,6}\\s*", "");
        return true;
    }

    private static bool IsPreviewable(string line) =>
        line.Length > 0 && !line.StartsWith("|") && !Regex.IsMatch(line, "^([-*_]\\s*){3,}$");

    /// <summary>行内标记清理：图片/链接取显示文字，成对星号强调与反引号剥除；
    /// 下划线不动，避免误伤snake_case的模型/字段名。组内首尾字符排除空白与星号：
    /// 若用\S，组会吞掉收尾星号之一，导致成对星号只剥一半(如**X**残留X*)</summary>
    private static string Clean(string text)
    {
        text = Regex.Replace(text, "!\\[([^\\]]*)]\\([^)]*\\)", "$1");
        text = Regex.Replace(text, "\\[([^\\]]+)\\]\\([^)]*\\)", "$1");
        text = Regex.Replace(text, "\\*{1,3}([^\\s*](?:[^*]*[^\\s*])?)\\*{1,3}", "$1");
        return text.Replace("`", "");
    }

    /// <summary>折叠为单行并截断：换行处补空格；截断点落在代理对高半部(如emoji)时多退一字，避免截出半个字符</summary>
    private static string Collapse(List<string> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.Length == 0)
                continue;
            if (sb.Length > 0)
                sb.Append(" ");
            sb.Append(line);
        }

        var text = sb.ToString();
        if (text.Length <= MaxLength)
            return text;
        var cut = MaxLength;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut] + "…";
    }
}