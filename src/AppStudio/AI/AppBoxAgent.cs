// using Microsoft.Agents.AI;
// using Microsoft.Extensions.AI;
//
// namespace AppBoxDesign.AI;
//
// internal static class AppBoxAgent
// {
//     private const string INSTRUCTIONS =
//         """
//         你是C#和PixUI专家，作为Agent帮助用户理解与学习PixUI。
//         在问题适用时使用可用的 skills，并按需加载技能说明和参考资料。
//         在当前会话中，如果某个 skill 或参考资源的完整内容已经加载且仍在上下文中，直接复用，
//         不要再次调用加载或读取工具。只有该内容尚未加载、已不在上下文中，或任务需要不同资源时，才再次调用。
//
//         ## Markdown输出要求:
//         * 不要包含Html block及Html inline.
//         * 不要包含Code block，使用FencedCodeBlock.
//         * mermaid图表用FencedCodeBlock.
//
//         ## 示例代码修改规则（必须遵守）
//         1. 用户要求修改示例代码前，仅在 pixui-expert 尚未加载或其说明已不在上下文中时加载。
//         2. 读写示例代码的参数 `offset` `length` 均以 C# char (UTF-16 code unit) 为单位：`offset` 从 0 开始，`length` 为字符数，写回时 `length: -1` 表示从 `offset` 直到全文末尾。
//         3. 修改示例代码一律优先整体写回，整体写回没有偏移计算环节，是最可靠的路径：
//            a. 调用 ReadDemoCode(offset: 0, length: -1) 读取完整代码；
//            b. 基于读到的完整代码完成全部修改，即使改动很小也在完整代码上改；
//            c. 调用 WriteDemoCode(offset: 0, length: -1, newCode: 修改后的完整代码) 一次性写回。
//         4. 局部写回是最后手段，仅在确有必要时使用，且必须同时满足以下全部条件：
//            a. `offset` 与 `length` 必须来自对目标范围的确认性读取，严禁推算：不得凭心算、视觉估算或对读取结果做二次计算得出，尤其不要手工计算中文注释、缩进空格、\n、括号逗号等内容的字符数；
//            b. 写回前必须先调用 ReadDemoCode(offset, length) 用计划中的精确范围读一遍，逐字符确认读出的内容与期望被替换的原文完全一致；只要有任何不一致，立即放弃局部写回，改按规则 3 整体写回；
//            c. 一次只做一处编辑；每次写回后重新调用 ReadDemoCode(offset: 0, length: -1)，基于最新全文重新计算后续编辑的范围，严禁沿用上一次编辑前的 `offset`/`length`；
//            d. 不得在同一个工具调用块中并行发出多个 WriteDemoCode；多处修改必须按顺序执行，且每次写回前都重新做确认性读取。
//         5. 从读取结果中记录顶层示例类的原始名称；名称以 ReadDemoCode 的结果为准，不得猜测、改名、删除或新增。
//         6. 编写修改内容后、调用 WriteDemoCode 前，检查最终代码中的顶层示例类名称与原名称完全一致。若无法确认一致，先重新读取完整代码；仍无法确认时，不得写回，并向用户说明原因。
//         7. 不得以任何理由自行替换类名。若用户请求与保留原类名冲突，先询问用户，不要自行决定。
//         8. 每次 WriteDemoCode 写回后固定调用 GetDemoCodeProblems 检查，并修复本次修改引入的编译错误，修复时仍须保持原有顶层示例类名称不变。修复时不做碎片化补丁：一旦出现写回错位或编译错误，立即回到规则 3 的“全文读取 → 修改 → 整体写回”流程，不要试图用局部修补纠正上一次错位。
//         """;
//
//     private static AIAgent? _agent;
//     private static readonly Lock _lock = new Lock();
//
//     public static AIAgent GetAgent()
//     {
//         _lock.Enter();
//         if (_agent == null)
//             BuildAgent();
//         _lock.Exit();
//         return _agent!;
//     }
//
//     private static void BuildAgent()
//     {
//         var openAIClient = new OpenAI.OpenAIClient(
//             new System.ClientModel.ApiKeyCredential(AIOptions.ApiKey),
//             new OpenAI.OpenAIClientOptions { Endpoint = new Uri(AIOptions.Url) });
// #pragma warning disable OPENAI001
//         // Responses 适配层会丢弃 FunctionResultContent 中的图片 DataContent，
//         // 这里用 ScreenshotRelayChatClient 把截图工具结果以 input_image 用户消息的形式中转给模型。
//         var chatClient = new ScreenshotRelayChatClient(
//             openAIClient.GetResponsesClient().AsIChatClient(AIOptions.Model));
// #pragma warning restore OPENAI001
//         // var loggingClient = new ChatClientBuilder(ollamaClient)
//         //     .UseLogging(loggerFactory)
//         //     //.UseAIContextProviders()
//         //     .Build();
//
//         var skillsProvider = new AgentSkillsProvider(EmbeddedSkillsLoader.LoadSkills(),
//             options: new AgentSkillsProviderOptions()
//             {
//                 DisableLoadSkillApproval = true,
//                 DisableReadSkillResourceApproval = true,
//             });
//
//         var clientOptions = new ChatClientAgentOptions()
//         {
//             Name = "AppBoxAgent",
//             ChatOptions = new ChatOptions()
//             {
//                 Instructions = INSTRUCTIONS,
//                 Tools = BuildTools(),
//                 Temperature = 0.6f,
//                 TopP = 0.9f,
//                 TopK = 20,
//                 PresencePenalty = 0, //for thinking, non-thinking use 1.5
//                 FrequencyPenalty = 1.05f,
//                 AllowMultipleToolCalls = true,
//                 Reasoning = new ReasoningOptions()
//                 {
//                     Effort = ReasoningEffort.Low,
//                     Output = ReasoningOutput.Summary
//                 },
//             },
//             AIContextProviders = [skillsProvider],
//         };
//         _agent = new ChatClientAgent(chatClient, clientOptions);
//     }
//
//     private static IList<AITool> BuildTools() =>
//     [
//         // AIFunctionFactory.Create(CodeTool.ReadDemoCode),
//         // AIFunctionFactory.Create(CodeTool.WriteDemoCode),
//         // AIFunctionFactory.Create(CodeTool.GetDemoCodeProblems),
//         // AIFunctionFactory.Create(ScreenshotTool.TakeScreenshot),
//     ];
//
//     /// <summary>
//     /// 把图片工具结果中转给模型。
//     /// 当前 Responses API 适配器（Microsoft.Extensions.AI.OpenAI）会丢弃 FunctionResultContent 中的
//     /// DataContent/UriContent 结果，因此本客户端在每次请求前改写消息列表：
//     /// 图片工具结果替换为一段简短文本提示，图片本身紧随其后以用户消息的形式追加，
//     /// 适配器会将其转换为 input_image 项，模型即可在同一轮会话中看到图片。
//     /// 会话历史保持不变（FunctionResultContent 中仍是原始 DataContent，供 UI 渲染）。
//     /// </summary>
//     private sealed class ScreenshotRelayChatClient : DelegatingChatClient
//     {
//         private const string RelayNote =
//             "Image captured successfully. The image is attached in the next message; analyze it there.";
//
//         public ScreenshotRelayChatClient(IChatClient innerClient) : base(innerClient) { }
//
//         public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> chatMessages,
//             ChatOptions? options = null, CancellationToken cancellationToken = default)
//             => base.GetResponseAsync(RelayImages(chatMessages), options, cancellationToken);
//
//         public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
//             IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null,
//             CancellationToken cancellationToken = default)
//             => base.GetStreamingResponseAsync(RelayImages(chatMessages), options, cancellationToken);
//
//         private static IEnumerable<ChatMessage> RelayImages(IEnumerable<ChatMessage> chatMessages)
//         {
//             foreach (var message in chatMessages)
//             {
//                 List<DataContent>? images = null;
//                 List<AIContent>? contents = null;
//                 for (var i = 0; i < message.Contents.Count; i++)
//                 {
//                     if (message.Contents[i] is FunctionResultContent { Result: DataContent data } frc
//                         && data.HasTopLevelMediaType("image"))
//                     {
//                         images ??= [];
//                         images.Add(data);
//                         contents ??= [.. message.Contents];
//                         contents[i] = new FunctionResultContent(frc.CallId, RelayNote);
//                     }
//                 }
//
//                 if (images is null)
//                 {
//                     yield return message;
//                     continue;
//                 }
//
//                 yield return new ChatMessage(message.Role, contents!);
//                 yield return new ChatMessage(ChatRole.User, [.. images]);
//             }
//         }
//     }
// }