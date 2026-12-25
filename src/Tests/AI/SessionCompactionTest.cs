using System.Runtime.CompilerServices;
using System.Text.Json;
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
/// ⑦DeltaChatHistoryProvider存档治愈钉住：压缩装饰器下用户消息落盘、两轮同文本不重复、官方旧档与重启重载兼容、专家/PM接线。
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

    private static string PmProbe(string text) => "probe:" + text;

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

    [Test]
    public async Task EndToEnd_Control_WithoutProvider_ArchivesUserMessage()
    {
        //对照：同款桩+工具链但不挂压缩装饰器(直构ChatClientAgent，即接入前旧挂法)——用户输入应正常归档，
        //证明异常与builder级装饰器接线相关而非桩/工具链本身。
        var captured = new List<List<ChatMessage>>();
        AIFunction echo = AIFunctionFactory.Create((Func<string, string>)EchoTool);
        var sessions = new SessionStore(Path.Combine(_dir, "sessions"));
        Directory.CreateDirectory(Path.Combine(_dir, "sessions"));

        var agent = new ChatClientAgent(new CapturingChatClient(captured, echo.Name), new ChatClientAgentOptions
        {
            Name = "ControlRepro",
            ChatOptions = new ChatOptions { Tools = [echo] },
        });
        var session = await agent.CreateSessionAsync();
        await agent.RunAsync("go", session);
        await sessions.SaveAsync(agent, "task-control-s0", session);

        var entries = SessionReplay.ParseHistory(sessions.ReadHistory("task-control-s0"));
        var users = entries.OfType<ReplayUser>().ToList();
        Assert.That(users, Has.Count.EqualTo(1), "对照：用户输入应正常归档");
        Assert.That(users[0].Text, Does.Contain("go"));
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
    public async Task PmAgent_BuilderWiring_ToolLoopCompactsAtProductionThreshold()
    {
        //PM单例构建接缝(BuildAgent：依赖注入，无DesignContext/AIRuntime脚手架)：与生产同款builder级挂载+生产阈值管线，
        //脚本化18个工具轮使工具调用组超出硬地板16且消息数超24：工具每轮照常执行，末轮转发列表中最旧两组已折叠为摘要。
        var captured = new List<List<ChatMessage>>();
        var registry = new LlmProviderRegistry(Path.Combine(_dir, "providers.json"))
        {
            ChatClientFactory = _ => new CapturingChatClient(captured, "PmProbe", 18, "pm-done"),
        };
        AIFunction probe = AIFunctionFactory.Create((Func<string, string>)PmProbe, "PmProbe");
        var agent = ProjectManagerAgent.BuildAgent(registry, [probe]);
        var session = await agent.CreateSessionAsync();
        var reply = await agent.RunAsync("盘点", session);

        Assert.That(reply.Text, Does.Contain("pm-done"), "PM运行应正常收尾");
        Assert.That(captured, Has.Count.EqualTo(19), "18个工具轮加1个收尾轮");

        //末轮：最旧两个工具调用组(超出硬地板16组者)已折叠，摘要保留工具名与结果记录
        var last = captured[^1];
        Assert.That(last.Any(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "c1")), Is.False,
            "PM末轮：最旧工具调用组应已折叠");
        Assert.That(last.Any(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "c2")), Is.False,
            "PM末轮：次旧工具调用组应已折叠");
        Assert.That(last.Any(m => m.Contents.OfType<TextContent>().Any(t => t.Text!.Contains("[Tool Calls]"))), Is.True,
            "PM末轮：应含折叠摘要");
        Assert.That(last.Any(m => m.Contents.OfType<FunctionResultContent>()
                .Any(c => c.Result?.ToString()?.Contains("probe:turn-18") == true)),
            Is.True, "PM末轮：最新工具结果应保留(工具每轮照常执行)");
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

    [Test]
    public async Task EndToEnd_Anomaly_CompactedRunLosesUserMessageFromArchive()
    {
        //上游缺陷表征钉(根因已核实：builder级CompactionProvider对压缩索引内全部消息就地盖ChatHistory来源标记，
        //官方默认历史提供者运行末按归属过滤将其排除——microsoft/agent-framework#6972、#8441，修复PR #8461停滞待审，
        //2026-12-25核查1.29.0与main均未修复)：本例以默认provider手工构建、保留缺陷行为表征；AppBox生产侧已经
        //DeltaChatHistoryProvider(引用差量持久化)治愈，见下方Delta区例。上游修复落地后把本例断言翻转为「应保留」。
        var captured = new List<List<ChatMessage>>();
        AIFunction echo = AIFunctionFactory.Create((Func<string, string>)EchoTool);
        var sessions = new SessionStore(Path.Combine(_dir, "sessions"));
        Directory.CreateDirectory(Path.Combine(_dir, "sessions"));

        var pipeline = new PipelineCompactionStrategy(new CompactionStrategy[]
        {
            new ToolResultCompactionStrategy(CompactionTriggers.MessagesExceed(4), minimumPreservedGroups: 1),
        });
        var agent = new CapturingChatClient(captured, echo.Name).AsBuilder()
            .UseAIContextProviders(new CompactionProvider(pipeline))
            .BuildAIAgent(new ChatClientAgentOptions
            {
                Name = "AnomalyRepro",
                ChatOptions = new ChatOptions { Tools = [echo] },
            });
        var session = await agent.CreateSessionAsync();
        await agent.RunAsync("go", session);
        await sessions.SaveAsync(agent, "task-anomaly-s0", session);

        var entries = SessionReplay.ParseHistory(sessions.ReadHistory("task-anomaly-s0"));
        Assert.That(entries.OfType<ReplayUser>(), Is.Empty,
            "异常表征：用户输入消息应缺失于归档(s3现场行为)——修复后翻转本断言");
        Assert.That(entries.OfType<ReplayAiFunctionCall>(), Is.Not.Empty, "工具调用消息应正常归档");

        //s3现场签名同步钉住：提示词仅存于压缩状态User组(压缩侧可见、历史归档缺失)
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "sessions", "task-anomaly-s0.json"))))
        {
            var groups = doc.RootElement.GetProperty("stateBag")
                .GetProperty("PipelineCompactionStrategy").GetProperty("messagegroups");
            var userGroups = groups.EnumerateArray().Count(g => g.GetProperty("kind").GetString() == "User");
            Assert.That(userGroups, Is.EqualTo(1), "压缩状态应保有User组(提示词在压缩侧存在)");
        }
    }

    #endregion

    #region ====Delta历史提供者(归档丢用户消息治愈)====

    [Test]
    public async Task DeltaProvider_CompactedRun_ArchivesUserMessage()
    {
        //与异常表征例A/B对照：同款桩+工具链+builder级压缩(小阈值管线)，仅多options.ChatHistoryProvider=DeltaChatHistoryProvider
        //——用户输入消息应照常归档，且压缩状态User组在(证明压缩装饰器确实生效、与异常例同前提)。
        var captured = new List<List<ChatMessage>>();
        AIFunction echo = AIFunctionFactory.Create((Func<string, string>)EchoTool);
        var sessions = new SessionStore(Path.Combine(_dir, "sessions"));
        Directory.CreateDirectory(Path.Combine(_dir, "sessions"));

        var pipeline = new PipelineCompactionStrategy(new CompactionStrategy[]
        {
            new ToolResultCompactionStrategy(CompactionTriggers.MessagesExceed(4), minimumPreservedGroups: 1),
        });
        var agent = new CapturingChatClient(captured, echo.Name).AsBuilder()
            .UseAIContextProviders(new CompactionProvider(pipeline))
            .BuildAIAgent(new ChatClientAgentOptions
            {
                Name = "DeltaRepro",
                ChatHistoryProvider = new DeltaChatHistoryProvider(),
                ChatOptions = new ChatOptions { Tools = [echo] },
            });
        var session = await agent.CreateSessionAsync();
        await agent.RunAsync("go", session);
        await sessions.SaveAsync(agent, "task-delta-s0", session);

        var entries = SessionReplay.ParseHistory(sessions.ReadHistory("task-delta-s0"));
        var users = entries.OfType<ReplayUser>().ToList();
        Assert.That(users, Has.Count.EqualTo(1), "Delta提供者：压缩装饰器下用户输入应照常归档(异常例对照)");
        Assert.That(users[0].Text, Does.Contain("go"));
        Assert.That(entries.OfType<ReplayAiFunctionCall>(), Is.Not.Empty, "工具调用消息应正常归档");

        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "sessions", "task-delta-s0.json"))))
        {
            var groups = doc.RootElement.GetProperty("stateBag")
                .GetProperty("PipelineCompactionStrategy").GetProperty("messagegroups");
            var userGroups = groups.EnumerateArray().Count(g => g.GetProperty("kind").GetString() == "User");
            Assert.That(userGroups, Is.EqualTo(1), "压缩状态应保有User组(压缩装饰器确已生效)");
        }
    }

    [Test]
    public async Task DeltaProvider_TwoRuns_IdenticalInput_NoDuplicationBothPreserved()
    {
        //两轮运行(同一会话，生产阈值管线)：第二轮输入与首轮同文本——钉住引用比较语义
        //(按内容去重会误杀；同文本两次合法输入引用不同应均保留)；历史不重复归档、时序正确。
        var captured = new List<List<ChatMessage>>();
        AIFunction echo = AIFunctionFactory.Create((Func<string, string>)EchoTool);
        var sessions = new SessionStore(Path.Combine(_dir, "sessions"));
        Directory.CreateDirectory(Path.Combine(_dir, "sessions"));

        var agent = new CapturingChatClient(captured, echo.Name, toolTurns: 1).AsBuilder()
            .UseAIContextProviders(ExpertCompaction.CreateProvider())
            .BuildAIAgent(new ChatClientAgentOptions
            {
                Name = "DeltaTwoRuns",
                ChatHistoryProvider = new DeltaChatHistoryProvider(),
                ChatOptions = new ChatOptions { Tools = [echo] },
            });
        var session = await agent.CreateSessionAsync();
        await agent.RunAsync("go", session);
        await agent.RunAsync("go", session);
        await sessions.SaveAsync(agent, "task-delta-2runs", session);

        var entries = SessionReplay.ParseHistory(sessions.ReadHistory("task-delta-2runs"));
        var users = entries.OfType<ReplayUser>().ToList();
        Assert.That(users, Has.Count.EqualTo(2), "同文本两轮输入应各归档一次(引用差量不按内容误杀)");
        Assert.That(users.All(u => u.Text.Contains("go")), Is.True);
        //首轮1工具轮+收尾、第二轮(调用计数已超toolTurns)仅收尾：条目数钉死无重复归档
        Assert.That(entries, Has.Count.EqualTo(5), "归档条目：2用户+1工具调用+2收尾文本(工具结果默认不回放)");
        Assert.That(entries.OfType<ReplayAiFunctionCall>().ToList(), Has.Count.EqualTo(1), "工具调用应仅首轮归档");
        Assert.That(entries.OfType<ReplayAiText>().Count(t => t.Text == "done"), Is.EqualTo(2), "两轮收尾文本各一次");
        Assert.That(entries[0], Is.InstanceOf<ReplayUser>(), "时序：首条应为用户输入");
    }

    [Test]
    public async Task DeltaProvider_OfficialArchive_ContinuesWithoutDuplication()
    {
        //旧档兼容：既有会话档案由官方InMemoryChatHistoryProvider写入(状态键=InMemoryChatHistoryProvider)——
        //Delta提供者读入续跑后历史不重复归档、新输入照常归档；状态键仍为官方键(兼容契约)。
        var captured = new List<List<ChatMessage>>();
        AIFunction echo = AIFunctionFactory.Create((Func<string, string>)EchoTool);
        var sessions = new SessionStore(Path.Combine(_dir, "sessions"));
        Directory.CreateDirectory(Path.Combine(_dir, "sessions"));

        //阶段1：官方默认提供者(未设ChatHistoryProvider)写旧档
        var legacy = new ChatClientAgent(new TextOnlyChatClient("legacy-done"), new ChatClientAgentOptions
        {
            Name = "Legacy",
            ChatOptions = new ChatOptions { Tools = [echo] },
        });
        var legacySession = await legacy.CreateSessionAsync();
        await legacy.RunAsync("first", legacySession);
        await sessions.SaveAsync(legacy, "task-delta-compat", legacySession);

        //阶段2：Delta提供者读入旧档续跑(模拟升级后重启)
        var agent = new CapturingChatClient(captured, echo.Name, toolTurns: 0).AsBuilder()
            .UseAIContextProviders(ExpertCompaction.CreateProvider())
            .BuildAIAgent(new ChatClientAgentOptions
            {
                Name = "DeltaCompat",
                ChatHistoryProvider = new DeltaChatHistoryProvider(),
                ChatOptions = new ChatOptions { Tools = [echo] },
            });
        var loaded = await sessions.LoadAsync(agent, "task-delta-compat");
        Assert.That(loaded, Is.Not.Null, "旧档应能被Delta提供者读入(状态键/形态兼容)");
        await agent.RunAsync("second", loaded!);
        await sessions.SaveAsync(agent, "task-delta-compat", loaded!);

        var entries = SessionReplay.ParseHistory(sessions.ReadHistory("task-delta-compat"));
        var users = entries.OfType<ReplayUser>().ToList();
        Assert.That(users, Has.Count.EqualTo(2), "旧档用户消息保留+新轮输入归档，不缺不重");
        Assert.That(users[0].Text, Does.Contain("first"), "旧档消息应时序在前");
        Assert.That(users[1].Text, Does.Contain("second"));
        Assert.That(entries.OfType<ReplayAiText>().Count(t => t.Text == "legacy-done"), Is.EqualTo(1), "旧档助手消息不应重复归档");

        //兼容契约：状态键仍为官方默认键(既有档案与SessionStore/SessionReplay按此键识别)
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "sessions", "task-delta-compat.json"))))
        {
            Assert.That(doc.RootElement.GetProperty("stateBag")
                    .TryGetProperty("InMemoryChatHistoryProvider", out _), Is.True,
                "Delta提供者应以官方状态键InMemoryChatHistoryProvider落盘");
        }
    }

    [Test]
    public async Task DeltaProvider_ReloadSameSession_SameInputAgain_NoDuplication()
    {
        //重启重载场景：Delta提供者写档(含压缩状态与盖戳)→新agent实例读入(反序列化重建消息实例)→
        //同文本再跑一轮：归档不重复(成员差量不受实例重建影响)、新输入照常归档。
        AIFunction echo = AIFunctionFactory.Create((Func<string, string>)EchoTool);
        var sessions = new SessionStore(Path.Combine(_dir, "sessions"));
        Directory.CreateDirectory(Path.Combine(_dir, "sessions"));

        var capturedA = new List<List<ChatMessage>>();
        var agentA = new CapturingChatClient(capturedA, echo.Name, toolTurns: 1).AsBuilder()
            .UseAIContextProviders(ExpertCompaction.CreateProvider())
            .BuildAIAgent(new ChatClientAgentOptions
            {
                Name = "DeltaReloadA",
                ChatHistoryProvider = new DeltaChatHistoryProvider(),
                ChatOptions = new ChatOptions { Tools = [echo] },
            });
        var sessionA = await agentA.CreateSessionAsync();
        await agentA.RunAsync("go", sessionA);
        await sessions.SaveAsync(agentA, "task-delta-reload", sessionA);

        //新agent实例模拟重启(压缩状态与历史随反序列化重建)
        var capturedB = new List<List<ChatMessage>>();
        var agentB = new CapturingChatClient(capturedB, echo.Name, toolTurns: 0).AsBuilder()
            .UseAIContextProviders(ExpertCompaction.CreateProvider())
            .BuildAIAgent(new ChatClientAgentOptions
            {
                Name = "DeltaReloadB",
                ChatHistoryProvider = new DeltaChatHistoryProvider(),
                ChatOptions = new ChatOptions { Tools = [echo] },
            });
        var sessionB = await sessions.LoadAsync(agentB, "task-delta-reload");
        Assert.That(sessionB, Is.Not.Null);
        await agentB.RunAsync("go", sessionB!);
        await sessions.SaveAsync(agentB, "task-delta-reload", sessionB!);

        var entries = SessionReplay.ParseHistory(sessions.ReadHistory("task-delta-reload"));
        var users = entries.OfType<ReplayUser>().ToList();
        Assert.That(users, Has.Count.EqualTo(2), "重启重载后同文本新轮输入应归档、旧历史不重复归档");
        Assert.That(entries.OfType<ReplayAiText>().Count(t => t.Text == "done"), Is.EqualTo(2), "两轮收尾文本各一次");
        Assert.That(entries.OfType<ReplayAiFunctionCall>().ToList(), Has.Count.EqualTo(1), "工具调用应仅首轮归档");
    }

    [Test]
    public void Factories_AttachDeltaHistoryProvider()
    {
        //装配接线钉住：专家工厂Build与PM BuildAgent均经options.ChatHistoryProvider挂载DeltaChatHistoryProvider
        //(ChatClientAgent.ChatHistoryProvider为公开只读属性，直接可见)。
        var registry = new LlmProviderRegistry(Path.Combine(_dir, "providers.json"))
        {
            ChatClientFactory = _ => new TextOnlyChatClient("ok"),
        };
        using var factory = new ExpertAgentFactory(null!, registry);
        var expert = factory.Get(ExpertKind.Service);
        Assert.That(expert, Is.InstanceOf<ChatClientAgent>());
        Assert.That(((ChatClientAgent)expert).ChatHistoryProvider, Is.InstanceOf<DeltaChatHistoryProvider>(),
            "专家工厂应挂载DeltaChatHistoryProvider");

        var pm = ProjectManagerAgent.BuildAgent(registry, []);
        Assert.That(pm, Is.InstanceOf<ChatClientAgent>());
        Assert.That(((ChatClientAgent)pm).ChatHistoryProvider, Is.InstanceOf<DeltaChatHistoryProvider>(),
            "PM BuildAgent应挂载DeltaChatHistoryProvider");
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

    /// <summary>捕获每次请求消息的桩IChatClient：前toolTurns次脚本化调用toolName，此后以doneText收尾</summary>
    private sealed class CapturingChatClient(
        List<List<ChatMessage>> captured,
        string toolName,
        int toolTurns = 4,
        string doneText = "done") : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            captured.Add([.. messages]);
            var call = captured.Count;
            ChatMessage message;
            if (call <= toolTurns)
            {
                var arguments = new Dictionary<string, object?> { ["text"] = "turn-" + call };
                message = new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("c" + call, toolName, arguments)]);
            }
            else
            {
                message = new ChatMessage(ChatRole.Assistant, doneText);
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