using System.Runtime.CompilerServices;
using AppBoxDesign.AI;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using NUnit.Framework;

#pragma warning disable MAAI001 // Compaction系API为[Experimental](AgentsAIExperiments)，与ExpertCompaction/LlmProviderRegistry同口径处理

namespace Tests.AI;

/// <summary>
/// L0无头单元测试(真LLM不参与)：钉住专家Agent会话膨胀治理行为——
/// ①生产管线组成与阈值(ToolResult折叠在前、Truncation兜底在后，硬地板组数与触发阈值)；
/// ②ToolResult机制：触发门(恰在阈值不动、越阈折叠最旧工具调用组为[Tool Calls]摘要即达标记止)、
/// 硬地板(近期组零触碰)、工具名与结果记录保留于摘要；
/// ③Truncation机制：预算内不动、超预算删最旧非系统组并保留近期地板；
/// ④端到端：真ChatClientAgent运行中转发消息被压缩(旧工具调用组折叠、近期结果保留、运行正常收尾)；
/// ⑤工厂Build为专家真实挂载CompactionProvider(PeekCompactionProvider接缝)；
/// ⑥会话存档新增的压缩状态条目(messagegroups)不干扰SessionReplay(LLM日志)解析。
/// 索引构建(CompactionMessageIndex.Create)为1.28.0内部API，机制测试经CompactionProvider.InvokingAsync
/// 公共路径驱动(与官方CompactionProviderTests同法)，以provider返回的消息列表为观测面。
/// </summary>
[TestFixture]
internal class SessionCompactionTest
{
    private string _dir = "";

    [SetUp]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "AppBoxCompactionTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            //忽略临时目录清理失败
        }
    }

    #region ====组成与阈值====

    [Test]
    public void Pipeline_ProductionComposition()
    {
        var pipeline = ExpertCompaction.CreatePipeline();
        Assert.That(pipeline.Strategies, Has.Count.EqualTo(2), "ToolResult折叠在前、Truncation兜底在后");
        Assert.That(pipeline.Strategies[0], Is.InstanceOf<ToolResultCompactionStrategy>());
        Assert.That(pipeline.Strategies[1], Is.InstanceOf<TruncationCompactionStrategy>());
        Assert.That(((ToolResultCompactionStrategy)pipeline.Strategies[0]).MinimumPreservedGroups,
            Is.EqualTo(ExpertCompaction.ToolResultMinimumPreservedGroups));
        Assert.That(((TruncationCompactionStrategy)pipeline.Strategies[1]).MinimumPreservedGroups,
            Is.EqualTo(ExpertCompaction.TruncationMinimumPreservedGroups));
        Assert.That(ExpertCompaction.ToolResultTriggerMessages, Is.EqualTo(24), "生产触发阈值钉死");
        Assert.That(ExpertCompaction.TruncationTokenBudget, Is.EqualTo(96_000), "生产令牌预算钉死");
    }

    #endregion

    #region ====机制测试(生产阈值，经provider公共路径驱动)====

    /// <summary>合成历史：toolGroups个工具调用组(助手调用+工具结果)在前，随后extraCount条用户/助手交替文本消息</summary>
    private static List<ChatMessage> BuildHistory(int toolGroups, int extraTextMessages, string prefix)
    {
        var messages = new List<ChatMessage>();
        for (var i = 0; i < toolGroups; i++)
        {
            var callId = prefix + "-call-" + i;
            messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, "tool_" + i)]));
            messages.Add(new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent(callId, "RESULT-" + prefix + "-" + i)]));
        }

        for (var i = 0; i < extraTextMessages; i++)
        {
            messages.Add(new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, "TEXT-" + prefix + "-" + i));
        }

        return messages;
    }

    private static ToolResultCompactionStrategy ProductionToolResult() =>
        (ToolResultCompactionStrategy)ExpertCompaction.CreatePipeline().Strategies[0];

    private static TruncationCompactionStrategy ProductionTruncation() =>
        (TruncationCompactionStrategy)ExpertCompaction.CreatePipeline().Strategies[1];

    /// <summary>经公共API路径施加压缩：CompactionProvider.InvokingAsync(索引构建为内部API，外部不可达)</summary>
    private static async Task<List<ChatMessage>> CompactViaProvider(List<ChatMessage> messages,
        CompactionStrategy strategy)
    {
        var agent = new ChatClientAgent(new TextOnlyChatClient("x"),
            new ChatClientAgentOptions { Name = "Harness", ChatOptions = new ChatOptions { } });
        var session = await agent.CreateSessionAsync();
        var provider = new CompactionProvider(strategy);
        var context = new AIContextProvider.InvokingContext(agent, session, new AIContext { Messages = messages });
        var result = await provider.InvokingAsync(context);
        Assert.That(result.Messages, Is.Not.Null, "Provider应返回消息列表");
        return [.. result.Messages!];
    }

    [Test]
    public async Task ToolResult_TriggerGate_ExactlyAtThreshold_NoOp()
    {
        //4工具组(8条)+16条文本=恰24条：MessagesExceed(24)不触发，零改动
        //工具结果存于FunctionResultContent(ChatMessage.Text不含其内容)，一律按内容类型断言
        var included = await CompactViaProvider(BuildHistory(4, 16, "TG0"), ProductionToolResult());
        Assert.That(included, Has.Count.EqualTo(24), "消息数未超阈值不应折叠");
        Assert.That(included.Any(m => m.Contents.OfType<FunctionResultContent>().Any(c => c.CallId == "TG0-call-0")),
            Is.True, "原始工具结果消息应完好");
        Assert.That(included.Any(m => m.Contents.OfType<TextContent>().Any(t => t.Text!.Contains("[Tool Calls]"))),
            Is.False, "不应产生折叠摘要");
    }

    [Test]
    public async Task ToolResult_TriggerGate_OverThreshold_CollapsesOldestUntilTarget()
    {
        //同上多1条文本=25条>24触发：仅折叠最旧工具组(纳入数回到24即达标记止)，次旧保留
        var included = await CompactViaProvider(BuildHistory(4, 17, "TG1"), ProductionToolResult());
        Assert.That(included, Has.Count.EqualTo(24), "应仅折叠最旧工具组(达标记止)");
        Assert.That(included.Any(m => m.Contents.OfType<FunctionResultContent>().Any(c => c.CallId == "TG1-call-0")),
            Is.False, "最旧工具结果消息应被折叠");
        Assert.That(included.Any(m => m.Contents.OfType<FunctionResultContent>().Any(c => c.CallId == "TG1-call-1")),
            Is.True, "达标记止应保留次旧");
        Assert.That(
            included.Any(m => m.Contents.OfType<TextContent>().Any(t => t.Text!.Contains("[Tool Calls]"))),
            Is.True, "应生成[Tool Calls]摘要");
        Assert.That(
            included.Any(m => m.Contents.OfType<TextContent>()
                .Any(t => t.Text!.Contains("tool_0") && t.Text.Contains("RESULT-TG1-0"))),
            Is.True, "摘要应保留工具名与结果记录");
        Assert.That(included.Any(m => m.Text?.Contains("TEXT-TG1-16") == true), Is.True, "文本消息不应被触碰");
    }

    [Test]
    public async Task ToolResult_Floor_RecentGroupsUntouched()
    {
        //16工具组=32条已超阈值，但硬地板(16组)全保：无合格组可折叠，零改动
        var included = await CompactViaProvider(BuildHistory(16, 0, "FL"), ProductionToolResult());
        Assert.That(included, Has.Count.EqualTo(32), "硬地板保护近期组，无合格组可折叠");
        Assert.That(included.Any(m => m.Contents.OfType<FunctionResultContent>().Any(c => c.CallId == "FL-call-0")),
            Is.True, "原始工具结果消息应完好");
        Assert.That(included.Any(m => m.Contents.OfType<TextContent>().Any(t => t.Text!.Contains("[Tool Calls]"))),
            Is.False, "不应产生折叠摘要");
    }

    [Test]
    public async Task Truncation_UnderBudget_NoOp()
    {
        var messages = new List<ChatMessage>();
        for (var i = 0; i < 10; i++)
        {
            messages.Add(new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, "SMALL-" + i));
        }

        var included = await CompactViaProvider(messages, ProductionTruncation());
        Assert.That(included, Has.Count.EqualTo(10), "低于令牌预算不应截断");
    }

    [Test]
    public async Task Truncation_OverBudget_DropsOldestKeepsRecent()
    {
        //40条交替文本×25K字符≈远超96K令牌预算：删最旧非系统组、保留近期硬地板(12组)
        var messages = new List<ChatMessage>();
        var filler = string.Join("", Enumerable.Repeat("abcdefghij", 2500));
        for (var i = 0; i < 40; i++)
        {
            messages.Add(new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                "TRUNCMARK-" + i + "-" + filler));
        }

        var included = await CompactViaProvider(messages, ProductionTruncation());
        Assert.That(included, Has.Count.LessThan(40), "超预算应触发截断");
        Assert.That(included.Any(m => m.Text?.Contains("TRUNCMARK-0-") == true), Is.False, "最旧消息应被移除");
        Assert.That(included.Any(m => m.Text?.Contains("TRUNCMARK-39-") == true), Is.True, "最近消息应保留");
    }

    #endregion

    #region ====端到端(真agent运行)====

    private static string EchoTool(string text) => "echo:" + text;

    [Test]
    public async Task EndToEnd_ForwardedMessagesCompacted()
    {
        //测试专用小阈值管线(非生产阈值)：4个工具轮+收尾轮，验证转发消息被压缩且运行正常收尾
        var captured = new List<List<ChatMessage>>();
        AIFunction echo = AIFunctionFactory.Create((Func<string, string>)EchoTool);
        var pipeline = new PipelineCompactionStrategy(new CompactionStrategy[]
        {
            new ToolResultCompactionStrategy(CompactionTriggers.MessagesExceed(4), minimumPreservedGroups: 1),
        });
        //builder级挂载(与ExpertAgentFactory同模式)：装饰器包裹内层client，工具循环每轮调用前执行压缩
        var agent = new CapturingChatClient(captured, echo.Name).AsBuilder()
            .UseAIContextProviders(new CompactionProvider(pipeline))
            .BuildAIAgent(new ChatClientAgentOptions
            {
                Name = "CompactionE2E",
                ChatOptions = new ChatOptions { Tools = [echo] },
            });
        var session = await agent.CreateSessionAsync();
        var reply = await agent.RunAsync("go", session);

        Assert.That(reply.Text, Does.Contain("done"), "运行应正常收尾");
        Assert.That(captured, Has.Count.GreaterThanOrEqualTo(4), "至少经历4个工具轮");

        //第3次调用(历史5条>4触发)：最旧工具调用组已折叠为摘要，旧调用不再转发，近期结果保留
        var third = captured[2];
        Assert.That(third.Any(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "c1")), Is.False,
            "第3轮：最旧工具调用组应已折叠，不再转发");
        Assert.That(
            third.Any(m => m.Contents.OfType<TextContent>().Any(t => t.Text!.Contains("[Tool Calls]"))),
            Is.True, "第3轮：应转发[Tool Calls]摘要");
        Assert.That(third.Any(m => m.Text?.Contains("echo:turn-1") == true), Is.True,
            "第3轮：摘要应保留旧工具结果记录");
        Assert.That(third.Any(m => m.Contents.OfType<FunctionResultContent>().Any(c => c.CallId == "c2")), Is.True,
            "第3轮：最近工具结果应保留");

        //最后一次调用：更早的调用组全部折叠，最新一轮结果仍在
        var last = captured[^1];
        Assert.That(last.Any(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "c1")), Is.False,
            "末轮：最旧工具调用组不应再转发");
        Assert.That(
            last.Any(m => m.Contents.OfType<TextContent>().Any(t => t.Text!.Contains("[Tool Calls]"))),
            Is.True, "末轮：应含折叠摘要");
        Assert.That(last.Any(m => m.Contents.OfType<FunctionResultContent>()
                .Any(c => c.Result?.ToString()?.Contains("echo:turn-4") == true)),
            Is.True, "末轮：最新工具结果应保留");
    }

    #endregion

    #region ====工厂挂载与存档兼容====

    [Test]
    public void Factory_AttachesCompactionProvider()
    {
        var registry = new LlmProviderRegistry(Path.Combine(_dir, "providers.json"))
        {
            ChatClientFactory = _ => new TextOnlyChatClient("ok"),
        };
        using var factory = new ExpertAgentFactory(null!, registry);
        Assert.That(factory.PeekCompactionProvider(ExpertKind.Service), Is.Null, "首建前应为null");
        var agent = factory.Get(ExpertKind.Service);
        Assert.That(agent, Is.Not.Null);
        Assert.That(factory.PeekCompactionProvider(ExpertKind.Service), Is.Not.Null, "Build后专家应挂载会话压缩提供者");
    }

    [Test]
    public void SessionReplay_IgnoresCompactionStateEntry()
    {
        var sessions = new SessionStore(Path.Combine(_dir, "sessions"));
        Directory.CreateDirectory(Path.Combine(_dir, "sessions"));
        //压缩状态条目(messagegroups，真实存档形态)置前：SessionReplay应跳过它、仍识别会话历史提供者
        File.WriteAllText(Path.Combine(_dir, "sessions", "task-99-s0.json"), """
                                                                             {"stateBag":{"PipelineCompactionStrategy":{"messagegroups":[{"kind":"User","messages":[{"role":"user","contents":[{"$type":"text","text":"hello"}]}]}]},"InMemoryChatHistoryProvider":{"messages":[{"role":"user","contents":[{"$type":"text","text":"hello"}]},{"role":"assistant","contents":[{"$type":"text","text":"hi"}]}]}}}
                                                                             """);

        var entries = SessionReplay.ParseHistory(sessions.ReadHistory("task-99-s0"));

        Assert.That(entries, Has.Count.EqualTo(2), "压缩状态条目不应被误认为会话历史");
        Assert.That(entries[0], Is.EqualTo(new ReplayUser("hello")));
        Assert.That(entries[1], Is.EqualTo(new ReplayAiText("hi", Thinking: false)));
    }

    #endregion

    /// <summary>纯文本应答桩IChatClient(测试夹具用)</summary>
    private sealed class TextOnlyChatClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    /// <summary>捕获每次请求消息的桩IChatClient：前4次脚本化调用EchoTool，此后收尾</summary>
    private sealed class CapturingChatClient(List<List<ChatMessage>> captured, string toolName) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            captured.Add([.. messages]);
            var call = captured.Count;
            ChatMessage message;
            if (call <= 4)
            {
                var arguments = new Dictionary<string, object?> { ["text"] = "turn-" + call };
                message = new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("c" + call, toolName, arguments)]);
            }
            else
            {
                message = new ChatMessage(ChatRole.Assistant, "done");
            }

            return Task.FromResult(new ChatResponse(message));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}

#pragma warning restore MAAI001