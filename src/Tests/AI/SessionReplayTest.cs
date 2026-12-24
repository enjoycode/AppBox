using System.Text.Json;
using System.Text.Json.Nodes;
using AppBoxCore;
using AppBoxDesign.AI;
using NUnit.Framework;

namespace Tests.AI;

/// <summary>
/// 会话历史解析与任务LLM日志格式化单测(非LLM)：SessionReplay.ParseHistory的includeToolResults开关、
/// TaskLlmLog.Build的分章/跳章/截断/formatRefs/无存储兜底。会话存档用手写JSON(与MAF序列化同形态：
/// stateBag.{provider}.messages，user文本/assistant的text·reasoning·functionCall/tool的functionResult)，不触真LLM与设计树。
/// </summary>
public sealed class SessionReplayTest
{
    private const string UserText = "步骤提示：创建实体Product";
    private const string ReasoningText = "先确认Product是否已存在";
    private const string AiText = "实体已创建";
    private const string ResultText = "create_entity执行成功";

    private const string UserMessage =
        """{"role":"user","contents":[{"$type":"text","text":"步骤提示：创建实体Product"}]}""";

    private const string AssistantMessage =
        """{"role":"assistant","contents":[{"$type":"reasoning","text":"先确认Product是否已存在"},{"$type":"text","text":"实体已创建"},{"$type":"functionCall","name":"create_entity","arguments":{"name":"Product"}}]}""";

    private const string ToolMessage =
        """{"role":"tool","contents":[{"$type":"functionResult","result":"create_entity执行成功","callId":"call_1"}]}""";

    private string _dir = null!;
    private SessionStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "AppBoxSessionReplayTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new SessionStore(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    [Test]
    public void ParseHistoryDefaultSkipsToolResult()
    {
        var entries = SessionReplay.ParseHistory(History(UserMessage + "," + AssistantMessage + "," + ToolMessage));
        Assert.That(entries, Has.Count.EqualTo(4), "默认应解析user+reasoning+text+functionCall，不产出工具结果");
        Assert.That(entries.OfType<ReplayToolResult>().Any(), Is.False);
    }

    [Test]
    public void ParseHistoryIncludeToolResultsParsesToolRole()
    {
        var entries = SessionReplay.ParseHistory(History(UserMessage + "," + AssistantMessage + "," + ToolMessage),
            includeToolResults: true);
        Assert.That(entries, Has.Count.EqualTo(5));
        Assert.That(entries[4], Is.InstanceOf<ReplayToolResult>());
        var tool = (ReplayToolResult)entries[4];
        Assert.That(tool.Text, Is.EqualTo(ResultText));
        Assert.That(tool.CallId, Is.EqualTo("call_1"));
    }

    [Test]
    public void ParseHistoryMapsReasoningTextAndFunctionCall()
    {
        var entries = SessionReplay.ParseHistory(History(UserMessage + "," + AssistantMessage));
        Assert.That(entries[0], Is.EqualTo(new ReplayUser(UserText)));
        Assert.That(entries[1], Is.EqualTo(new ReplayAiText(ReasoningText, Thinking: true)));
        Assert.That(entries[2], Is.EqualTo(new ReplayAiText(AiText, Thinking: false)));
        var call = (ReplayAiFunctionCall)entries[3];
        Assert.That(call.Name, Is.EqualTo("create_entity"));
        Assert.That(call.Arguments, Does.ContainKey("name"));
    }

    [Test]
    public void BuildRendersMainAndStepSessionsInPlanOrder()
    {
        WriteSession("task-9", UserMessage);
        WriteSession("task-9-s0", UserMessage, AssistantMessage, ToolMessage);
        // task-9-s1未写存档→整章跳过
        var task = new AITask
        {
            Id = 9,
            Title = "Product实体",
            Status = AITaskStatus.WaitingForHuman,
            Plan =
            [
                new TaskStep
                {
                    Index = 0, TargetType = ModelType.Entity, TargetModels = ["Product"], Status = AITaskStatus.Done
                },
                new TaskStep
                {
                    Index = 1, TargetType = ModelType.View, TargetModels = ["ProductList"], Status = AITaskStatus.Doing
                },
            ],
        };

        var doc = TaskLlmLog.Build(task, _store);

        Assert.That(doc, Does.Contain("## 编排会话"));
        Assert.That(doc, Does.Contain("步骤 1/2｜Entity｜Product｜已完成"));
        Assert.That(doc, Does.Contain("**用户**"));
        Assert.That(doc, Does.Contain("**AI思考**"));
        Assert.That(doc, Does.Contain("> " + ReasoningText), "思考应以blockquote区分");
        Assert.That(doc, Does.Contain("工具调用 `create_entity`"));
        Assert.That(doc, Does.Contain("工具结果"));
        Assert.That(doc, Does.Contain(ResultText));
        Assert.That(doc, Does.Not.Contain("步骤 2/2"), "无存档会话应整章跳过");
    }

    [Test]
    public void BuildTruncatesOverlongToolResult()
    {
        var longResult = new string('R', TaskLlmLog.MaxEntryChars + 500);
        WriteSession("task-8",
            "{\"role\":\"tool\",\"contents\":[{\"$type\":\"functionResult\",\"result\":\"" + longResult +
            "\",\"callId\":\"c\"}]}");

        var doc = TaskLlmLog.Build(new AITask { Id = 8, Title = "截断", Status = AITaskStatus.Done }, _store);

        Assert.That(doc, Does.Contain("已截断"));
        Assert.That(doc, Does.Not.Contain(longResult), "截断后的超长内容不应全文出现");
    }

    [Test]
    public void BuildAppliesFormatRefs()
    {
        WriteSession("task-10", UserMessage);
        var doc = TaskLlmLog.Build(new AITask { Id = 10, Title = "T", Status = AITaskStatus.Done }, _store,
            text => text + "|归一");
        Assert.That(doc, Does.Contain(UserText + "|归一"));
    }

    [Test]
    public void BuildSkipsEmptySession()
    {
        WriteSession("task-11"); //空messages存档→整章跳过
        var doc = TaskLlmLog.Build(new AITask { Id = 11, Title = "T", Status = AITaskStatus.Done }, _store);
        Assert.That(doc, Does.Not.Contain("## "));
    }

    [Test]
    public void BuildNotesMissingSessionStore()
    {
        var doc = TaskLlmLog.Build(new AITask { Id = 1, Title = "T" }, null);
        Assert.That(doc, Does.Contain("(会话存储不可用)"));
        Assert.That(doc, Does.Not.Contain("## "));
    }

    private static List<JsonElement> History(string messagesJson)
    {
        using var doc = JsonDocument.Parse("[" + messagesJson + "]");
        return [.. doc.RootElement.EnumerateArray().Select(e => e.Clone())];
    }

    private void WriteSession(string sessionId, params string[] messageJsons)
    {
        var document = new Dictionary<string, object>
        {
            ["stateBag"] = new Dictionary<string, object>
            {
                ["InMemoryChatHistoryProvider"] = new Dictionary<string, object>
                {
                    ["messages"] = messageJsons.Select(m => JsonNode.Parse(m)!).ToArray()
                }
            }
        };
        File.WriteAllText(Path.Combine(_dir, sessionId + ".json"), JsonSerializer.Serialize(document));
    }
}