using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AppBoxDesign.AI;

/// <summary>
/// 差量式会话历史提供者：治愈「压缩会话归档丢失用户消息」缺陷(上游 microsoft/agent-framework#6972、#8441，
/// 2026-12-25核查未修复——最新1.29.0与main均在案，修复PR #8461停滞待维护者审阅)：官方InMemoryChatHistoryProvider
/// 运行末持久化时排除盖ChatHistory来源标记的消息，而builder级CompactionProvider(会话压缩装饰器)会把压缩索引内
/// 全部消息——含当轮用户输入——就地盖ChatHistory标记，致用户消息运行末被误杀(内存态与存档双失，PM长寿会话逐轮累积退化)。
/// 本提供者以「引用成员差量」取代「归属过滤」：
/// 1)覆写InvokingCoreAsync，跳过基类WithAgentRequestMessageSource克隆+盖戳投影——历史消息保持state实例
///   (引用同一性经LoadChatHistoryAsync→AIContextProvider合并→运行末通知全程不断)，不再依赖可被覆盖的归属标记；
/// 2)基构造注入no-op请求过滤器，StoreChatHistoryAsync时持久化「state中尚不存在的请求消息」(即当轮新输入)
///   +全部响应消息——比较显式用ReferenceEqualityComparer(不依赖ChatMessage相等语义，同文本两次合法输入
///   引用不同均保留)，压缩就地盖戳与持久化决策彻底无关。
/// 存档兼容：State复用InMemoryChatHistoryProvider.State、状态键显式=官方默认键「InMemoryChatHistoryProvider」，
/// 序列化仍走官方SerializeSessionAsync/DeserializeSessionAsync——既有会话档案原样读入；SessionStore.TryGetMessagesArray
/// 键名无关、SessionReplay零改动。
/// 持久化纪律与官方一致：状态按会话经StateBag隔离(ProviderSessionState)、实例字段不持会话数据；
/// 失败运行(InvokeException非null)由基类InvokedCoreAsync整体跳过——本类仅覆写StoreChatHistoryAsync以继承该行为。
/// 上游修复合入后(#8461发布)本提供者行为依旧正确(差量与盖戳机制正交)，届时可再评估是否回归官方默认提供者；
/// 行为由Tests/AI/SessionCompactionTest.cs的Delta区例钉住。
/// </summary>
internal sealed class DeltaChatHistoryProvider : ChatHistoryProvider
{
    /// <summary>状态键：显式沿用官方InMemoryChatHistoryProvider默认键(提供者类型名)，保证既有档案原样读入(L0钉住)</summary>
    internal const string CompatibleStateKey = nameof(InMemoryChatHistoryProvider);

    private readonly ProviderSessionState<InMemoryChatHistoryProvider.State> _sessionState;

    public DeltaChatHistoryProvider()
        : base(
            provideOutputMessageFilter: null,
            //官方默认「排除ChatHistory归属」过滤器以no-op取代：持久化决策改由StoreChatHistoryAsync的引用差量做出，
            //不再消费被CompactionProvider就地覆盖的来源归属标记
            storeInputRequestMessageFilter: static messages => messages,
            storeInputResponseMessageFilter: null)
    {
        _sessionState = new ProviderSessionState<InMemoryChatHistoryProvider.State>(
            _ => new InMemoryChatHistoryProvider.State(),
            CompatibleStateKey);
    }

    /// <summary>状态键与官方默认一致，既有会话档案原样读入</summary>
    public override IReadOnlyList<string> StateKeys => [CompatibleStateKey];

    /// <summary>
    /// 返回state真实实例(不克隆)拼接调用方消息：确保运行末请求消息与state实例引用同一，
    /// 为StoreChatHistoryAsync的引用差量提供依据。不做基类克隆+盖戳投影——本提供者持久化决策不再消费归属标记。
    /// </summary>
    protected override async ValueTask<IEnumerable<ChatMessage>> InvokingCoreAsync(InvokingContext context,
        CancellationToken cancellationToken = default)
    {
        var history = await ProvideChatHistoryAsync(context, cancellationToken).ConfigureAwait(false);
        return history.Concat(context.RequestMessages);
    }

    /// <summary>返回state.Messages真实实例(引用同一性是差量法前提)</summary>
    protected override ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(InvokingContext context,
        CancellationToken cancellationToken = default)
        => new(_sessionState.GetOrInitializeState(context.Session).Messages);

    /// <summary>
    /// 引用差量持久化：当轮新输入(state中尚不存在的请求消息)+全部响应消息，按生成顺序追加。
    /// 历史消息(已在state)永不重复归档；失败运行不达此方法(基类InvokedCoreAsync跳过)。
    /// </summary>
    protected override ValueTask StoreChatHistoryAsync(InvokedContext context,
        CancellationToken cancellationToken = default)
    {
        var stored = _sessionState.GetOrInitializeState(context.Session).Messages;
        var known = new HashSet<ChatMessage>(stored, ReferenceEqualityComparer.Instance);
        stored.AddRange(context.RequestMessages.Where(m => !known.Contains(m))
            .Concat(context.ResponseMessages ?? []));
        return default;
    }
}