# AGENT Instructions

本目录内是使用**Microsoft Agent Framework**在**AppBox**框架内集成开发用Agent。
AppBox是一个低代码开发框架，其将应用系统所涉及的数据结构、业务逻辑、用户界面、工作流、报表、权限等抽象为各类型的模型(元数据)，通过组合模型形成完整的应用系统。

## AppBox主要模型
* EntityModel 实体模型，描述数据结构，包括成员定义EntityField,EntityRef,EntitySet，如果映射至数据库包括主键、索引等定义。
* ServiceModel 服务模型，用伪代码的形式描述增删改查等业务逻辑。
* ViewModel  视图模型，用伪代码的形式描述用户界面。
* WorkflowModel 工作流模型，描述业务流程：由起始节点(StartNode)、流程参数(WorkflowParameter)与活动节点(自动化AutomationNode、决策DecisionNode、分支ForkNode/汇聚JoinNode、人工HumanNode等)组成，带IsValid有效性标记，无效的工作流引擎不予执行。
* ReportModel 报表模型，目前仅有架构版本号(SchemaVersion)占位，报表定义尚未展开。
* PermissionModel 权限模型，定义拥有权限的组织单元(OrgUnits)，并判断用户会话是否拥有该权限。
* EnumModel 枚举模型，定义一组枚举项(名称/值/备注)，支持IsFlag(位标志)标记。
* DataStoreModel 数据存储模型，描述数据存储：系统内置(Sys)、SQL关系数据库(Sql)、对象存储(Blob)，含提供者与连接配置。
* ApplicationModel 应用模型，标识一个应用(所有者与名称)，应用内的模型按模型类型组织在根文件夹(ModelFolder)中。

## Microsoft Agent Framework 概念映射

实现目标对应Microsoft Agent Framework(MAF)的如下机制，优先复用框架设施而非自造：

| 实现目标 | 对应MAF机制 | 说明 |
| --- | --- | --- |
| 看板任务管理(TODO/DOING/待人工/DONE) | 任务实体+后台执行器；MAF HITL(需审批的工具暂停流程、RequestInfoExecutor主动向人询问信息) | 卡级派工/取消/恢复/重试由人工拖动看板卡片处置(见“看板界面设计”)；派工后卡内由后台沿设计依赖自动推进；待人工状态(WaitingForHuman)按WaitReason细分(待审核/待选择/待恢复)并在卡片上处置；长任务中断恢复靠任务态+Plan步骤态+AgentSession持久化(不引Workflows包，见简化边界) |
| Agent编排(对口专家处理任务) | v1双层：卡间人工拖卡+DependsOn门控；卡内编排专家解析设计成Plan、确定循环逐步路由对口专家 | 步骤集运行时由设计动态决定，手写循环契合；开放式协作适合Handoff/Magentic(演进) |
| 多LLM提供者 | 统一IChatClient抽象+提供者注册表(名称→端点/模型/凭据)+Agent绑定表(PM/每ExpertKind→提供者名)，任务不再携带提供者 | 改绑定即重建该Agent单例(会话独立存储不丢上下文)；会话内热切换Runtime model routing列为演进能力 |
| Memory持久化 | AgentSession+官方会话序列化(SerializeSessionAsync/DeserializeSessionAsync)持久化到本地存储；备选自定义ChatHistoryProvider | 会话持久化后，更换提供者仍可读入续用(跨提供者的推理项兼容有限，见SessionStore已知局限) |
| 专家能力工具(模型编辑) | MAF Agent Skills的Class-based形态：AgentClassSkill<T>+[AgentSkillScript]方法即脚本，AgentSkillsProvider挂载 | 能力层结构化：强类型操作替代自由文本写回；渐进披露每技能仅约100 tokens元数据常驻；挂载矩阵见“技能库” |

设计原则：
* 能用确定性函数完成的任务不使用AI Agent(官方建议)。
* 存储策略：v1采用独立本地JSON存储(不依赖AppBox存储，见类结构设计)；看板任务与会话后续可迁移至AppBox自身的EntityModel/ServiceModel存储(dogfooding)，作为演进方向。
* 看板形态：v1以PixUI.KanBan实现，主菜单Apps下置“AI Designer”特殊设计器(无模型挂载、全局单例、顶部工具栏切换应用)作为AI设计面板，看板与聊天上下分栏同栖其中(见“看板界面设计”)；看板UI由AppBox模型直接渲染属远期演进方向。

## 术语表
* AIAgent：MAF统一的Agent抽象，各类Agent(聊天客户端Agent、自定义Agent、远程Agent代理)共享同一运行接口。
* ChatClientAgent：由任意IChatClient(Microsoft.Extensions.AI)支撑的应用自有Agent，携带instructions、工具、中间件与上下文提供者。
* AgentSession：会话状态载体，跨多次运行共享上下文，经CreateSessionAsync创建。
* ChatHistoryProvider：负责会话历史的加载与保存，默认InMemoryChatHistoryProvider，可换自定义实现做持久化。
* Workflow/Executor/Edge：MAF工作流模型，Executor执行工作、Edge在Executor间路由数据；支持检查点、子工作流，并可包装为Agent用于更大的编排。
* 编排模式：内置的多Agent协作模式——Sequential(顺序)、Concurrent(并发)、Handoff(交接)、GroupChat(群聊)、Magentic(管理者动态调度)。
* HITL(人在环)：需审批的工具暂停流程等待人工确认；RequestInfoExecutor主动向人询问信息。
* Skill：MAF Agent Skills技能包(agentskills规范)，两种形态——文件型(SKILL.md+资源)与Class-based型(AgentClassSkill<T>类，方法标[AgentSkillScript]即脚本)；本方案专家能力层仅用Class-based型(见“技能库”)。

官方文档：https://learn.microsoft.com/en-us/agent-framework/

## 实现目标
* 以看板驱动的开发任务管理，分为TODO、DOING、待人工、DONE与FAILED(两态合并为末列「已完成/失败」展示，卡头彩字角标区分)。看板界面为v1范围；一卡对应一个需求/功能，卡描述即完整设计(涵盖相关实体、服务、视图等模型)；DOING任务由后台按设计依赖自动执行；卡级派工、取消、重试由人工拖动看板卡片处置，PM仅负责设计与建单、不执行。
  * 机制：任务实体+后台执行器+PixUI.KanBan看板(见“看板界面设计”)；卡内依赖经Plan步骤链自动推进，卡间依赖DependsOn全部Done方可派工的确定性门控；待人工(WaitingForHuman+WaitReason)复用MAF HITL(见概念映射)。
  * 验收：任务可创建、按Tag分类、流转状态；卡级流转由看板拖卡驱动且符合白名单(非法迁移回弹)；卡(Feature或BugFix)派工后后台自动按Enum→Entity→Service→View依赖序执行且步骤状态可追溯；跨卡前序未完派工被拦截并提示；需人工输入的任务暂停等待，看板处置后从当前步骤继续；PM无变更任务状态的工具。
* Agent具备编排功能，按指定的开发工作流编排任务，比如订单模块的功能卡由后台编排为实体→服务→视图的步骤链、各步由对口专家处理。
  * 机制：v1卡内两级编排(编排专家解析设计成Plan→确定循环按步骤路由对口专家；简单需求自然一步Plan)；演进为图式Workflow或Handoff/Magentic。
  * 验收：各类型任务与功能卡的Plan各步骤自动路由对口专家Agent处理，Plan逐步状态可追溯。
* 后台管理不同的大语言模型的提供者，PM与每类专家绑定一个提供者(任务不指定)。
  * 机制：提供者注册表+IChatClient抽象+Agent绑定表(PM/各ExpertKind→提供者名，缺省default)；改绑定重建对应Agent单例。
  * 验收：后台可注册多个提供者；PM与各专家类的绑定可配置并对后续运行生效；切换提供者不影响既有会话续用。
* 任务的Memory持久化存储，改变LLM提供者可读入。
  * 机制：AgentSession+官方会话序列化持久化到本地存储(见类结构设计)。
  * 验收：任务会话持久化后，重启或切换提供者可从存储恢复并继续(跨提供者续读兼容有限，属SessionStore已知局限，v1接受)。

## 设计约束
* 校验闭环：Agent产出的模型须经“读取→技能脚本写入→get_model_problems检查→修复”，未通过校验的产物不得标记DONE；卡内编排按步粒度执行该闭环，全部步骤完成后再对TouchedModels终检一轮。
* 写回策略：整体写回优先于diff补丁(PixUI版实践已验证整体写回是最可靠路径，无偏移错误)；此规范适用于Service/View等文档型模型的write_doc脚本——元数据结构化模型(Entity/Enum/Workflow等)经技能库的结构化操作编辑，天然无文本补丁面。
* 写安全：模型删除、批量覆盖类破坏性操作，演进形态为run_skill_script的按脚本审批门(v1卡内写脚本直接执行——卡已经人工派工，读脚本自动放行)；后台自主执行须可控、可取消。

## 类结构设计(v1简单方案)

所有组件运行于AppStudio进程内(设计时)，命名空间AppBoxDesign.AI(与现有文件一致)。v1边界：不依赖AppBox存储，本地JSON持久化；不引入MAF Workflows包(当前依赖未含)，TaskWorkflow为手写管道；单worker串行执行；组装沿用现有静态风格(AIRuntime静态组合根)；看板界面进入v1，以PixUI.KanBan实现(见“看板界面设计”)；本方案新增类型一律internal(AppStudio程序集内部使用，下文代码块中public字样仅示意，需要时经InternalsVisibleTo开放给测试)。

数据流：PM聊天成设计建任务(Todo) → 人工拖拽看板卡片派工回写 → ITaskStore(tasks.json) → BackgroundTaskRunner轮询当前应用的Doing任务 → TaskWorkflow两级编排(编排专家出Plan+步骤专家经技能脚本逐模型编辑+SessionStore分步存会话) → 任务与步骤状态回写 → Changed事件编组回UI线程刷新看板。

### AITask — 看板任务实体
POCO，看板卡片的数据载体，含状态机字段与续跑所需的会话绑定(提供者绑定在Agent层，不落任务)。

```csharp
public sealed class AITask
{
    public int Id { get; set; }                  // 自增整数标识：0=未分配，首次Upsert由存储赋号，全局递增永不复用(计数器随tasks.json持久化)；聊天中可按@Id指向卡片
    public string Title { get; set; } = "";
    public string? Description { get; set; }     // 任务说明(Markdown)：Feature=完整设计文档，BugFix=缺陷复现与期望；Plan即由其解析而来
    public AITaskTag Tag { get; set; }            // 需求性质(Feature=功能需求/BugFix=Bug修复)：仅供分类过滤与著述规范选择；专家路由由Plan步骤承担
    public int AppId { get; set; }                // 所属应用(建卡时取当前应用，看板与查询按此过滤)
    public AITaskStatus Status { get; set; } = AITaskStatus.Todo;
    public List<int> DependsOn { get; set; } = new(); // 前序任务ID，须全部Done方可派工
    public List<ModelId>? TouchedModels { get; set; } // 本任务触达的全部模型(执行期回填；专家为达成目标可能顺带触达上下游模型，供校验与人工审查)
    public List<TaskStep>? Plan { get; set; }    // 卡内执行计划(编排专家解析设计生成，简单需求自然一步)：步骤状态即进度与恢复锚点；卡对目标模型的唯一指向即此处
    public string? SessionId { get; set; }       // 主会话(编排专家)id=task-{id}；步骤会话按task-{id}-s{index}约定，无须入任务字段
    public int Attempt { get; set; }             // 已执行次数
    public int MaxAttempt { get; set; } = 3;
    public WaitReason? Reason { get; set; }      // 待人工原因，进入WaitingForHuman时必填
    public string? Question { get; set; }        // WaitingForHuman时待人工回答的问题
    public string? Result { get; set; }          // 结果摘要
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

public enum AITaskTag { Feature, BugFix } // 需求性质标签，扩展只加枚举值(如Refactor)；不参与专家路由——路由看Plan步骤TargetType
public enum AITaskStatus { Todo, Doing, WaitingForHuman, Done, Failed }

/// 待人工原因：状态名中性，子含义由原因承载，扩展只加枚举值
public enum WaitReason
{
    Review,    // 待审核：v1预留(暂无生产者)，随函数审批门演进启用，看板处置规则已就绪
    Choice,    // 待选择：步骤专家ask_human(AskHumanSkill)提问等待决策(v1主通道)
    Recovery,  // 异常待恢复：执行期未处理异常由管道置入(见RunAsync流程)，人工拖卡决定重试或搁置
}

/// 卡内执行步骤：编排专家解析设计产出，确定性循环逐步执行
public sealed class TaskStep
{
    public int Index { get; set; }                     // 执行序(拓扑：Enum→Entity→Service→View)
    public ModelType TargetType { get; set; }          // 目标模型类型
    public List<string> TargetModels { get; set; } = new(); // 同类目标模型批次(按名定位；规划后模型被重命名由步骤专家读现状自适应、必要时AskHuman兜底)——互相引用的模型必须合入同一步(如Order/OrderItem双向引用无法拆成先后两步)
    public bool IsNew { get; set; }                    // true=创建类步骤 false=修改类(批内新建混合修改时按创建计，细节由DesignPoints承载)
    public string DesignPoints { get; set; } = "";     // 该步设计要点(从卡设计摘录)
    public AITaskStatus Status { get; set; } = AITaskStatus.Todo; // 步骤态，续跑从首个非Done开始
}
```

看板按五状态映射四列展示(Done与Failed合并末列「已完成/失败」，卡头彩字角标区分)；Failed是四个业务态之外的补充终态(重试耗尽/校验不过)，人工拖回Todo/Doing重试(Attempt清零开新一轮，见“看板界面设计”)；异常中止但可恢复的情形用WaitingForHuman(Reason=Recovery)，与Failed不重叠。v1编辑域限于Enum/Entity/Service/View四类——枚举模型归实体专家托管(MapKind(Enum)→Entity，实体枚举字段先建枚举后引用)；报表(ReportModel)与工作流(WorkflowModel)不进入v1(见“简化边界”)，编排确定性校验对域外targetType直接拒绝；目标类型判定不了的步骤落General兜底(仅查询与域内编辑)。

任务依赖分两层。卡内(主流形态)：一卡对应一个需求(功能或Bug修复，如“实现订单模块”“取消订单未扣库存”)，PM在聊天中把设计或缺陷谈清楚并完整写入Description(功能卡：模型清单、命名、字段、服务签名与视图绑定，互引模型标注成组；修复卡：复现步骤、期望行为与疑影响范围)，派工后由编排专家解析生成Plan(按模型依赖链Enum→Entity→Service→View排定步骤——实体枚举字段所需枚举先行，如Person.Gender依赖Gender枚举；互相引用的模型如Order/OrderItem合并进步——循环引用无法由线性序表达；v1编辑域外的模型不进步)，确定性循环逐步执行——已成功步骤跨重试不重做；步骤专家动手前经ReadModelCode读取上游实际产物对齐命名与字段，工作区即步骤间的共享黑板。卡间(跨模块/分期交付场景)：DependsOn约束派工时机(建单校验引用存在且无环，前序已删视为满足)。两层均不新增状态机状态。

### ITaskStore / JsonTaskStore — 任务存储
任务持久化与查询，变更通知看板UI。v1实现为本地tasks.json(整体加载、整体写回、SemaphoreSlim防并发写)，不依赖AppBox存储；文件为包装对象{nextId, tasks}——nextId为任务Id的全局自增计数器，随文件持久化，删卡后编号不复用(防新卡误读旧卡的会话文件与历史@指向)；Id==0为未分配，首次Upsert时由存储赋号。

```csharp
public interface ITaskStore
{
    event Action<AITask>? Changed;   // 任何Upsert/Delete后触发，UI据此刷新看板

    Task<AITask?> GetAsync(int id, CancellationToken ct = default);
    Task<IList<AITask>> QueryAsync(AITaskStatus? status = null, int? appId = null, CancellationToken ct = default);  // Runner轮询当前应用与PM汇报均按appId过滤
    Task UpsertAsync(AITask task, CancellationToken ct = default);
    Task<bool> DeleteAsync(int id, CancellationToken ct = default);
}
```

### LlmProviderConfig / LlmProviderRegistry — 多提供者管理
提供者注册表，按名创建并缓存IChatClient(实现已落AI/LlmProviderRegistry.cs)。静态AIOptions已整体注释停用，首次运行以环境变量APPBOX_AI_URL/APPBOX_AI_KEY/APPBOX_AI_MODEL为种子(凭据不入库)，其后以providers.json为准。实现走既有AI接入代码路径：OpenAIClient → GetResponsesClient().AsIChatClientWithStoredOutputDisabled(model)(store=false无状态模式：适配器不把响应ID回显为ConversationId，MAF不摘除本地历史、每轮全量重放——免疫引擎响应存储过期/重启/换提供者引发的previous_response_not_found 404；注册表不包装，ScreenshotRelayChatClient(适配器丢弃工具结果中的图片DataContent，需以input_image用户消息中转)由ExpertAgentFactory仅对View专家包装——视图专家截图分析功能准备)。兼持Agent绑定表：PM与每类ExpertKind各绑一个提供者名(缺省default)，Bind触发AgentBindingChanged事件供订阅方重建单例——提供者是Agent的配置维度，不再是任务字段。

```csharp
public sealed class LlmProviderConfig
{
    public string Name { get; set; } = "default";
    public string Url { get; set; } = "";        // OpenAI兼容端点
    public string ApiKey { get; set; } = "local";
    public string Model { get; set; } = "";
}

public sealed class LlmProviderRegistry
{
    public void Register(LlmProviderConfig config);
    public void SetDefault(string name);
    public LlmProviderConfig Get(string name);
    public IReadOnlyList<LlmProviderConfig> List();
    public IChatClient GetChatClient(string? providerName);  // null=默认；按名缓存实例
    public void Bind(string agentKey, string providerName);  // agentKey="PM"或ExpertKind名；写绑定表(providers.json)并触发该Agent单例重建
    public string GetBinding(string agentKey);               // 未显式绑定返回默认提供者名
    public string DefaultName { get; }                       // 当前默认提供者名(设置面板展示)
    public void Unregister(string name);                     // 注销；默认提供者与被绑定引用者拒删(带原因抛错)
}
```

### ExpertAgentFactory — 专家Agent工厂
按目标模型类型构建对口专家AIAgent，绑定DesignContext(技能脚本操作Roslyn工作区)；每类ExpertKind单例(Orchestrator/Entity/Service/View/General)，同一实例服务多任务会话；Agent构造时即按注册表绑定表注入对应IChatClient(见LlmProviderRegistry.Bind/GetBinding)，改绑定重建该单例——会话独立存储，重建不丢上下文；不存在按任务或按轮指定提供者。路由与需求标签解耦：Plan每步按TargetType路由对口专家，枚举模型归实体专家(MapKind(Enum)→Entity)；v1编辑域限Enum/Entity/Service/View，目标类型判定不了的落General兜底；报表与工作流不建对口专家(见“简化边界”)。

```csharp
public enum ExpertKind { Orchestrator, Entity, Service, View, General }

public sealed class ExpertAgentFactory(
    DesignContext designContext,
    LlmProviderRegistry registry)
{
    public AIAgent Get(ExpertKind kind);   // 单例：按kind首建后缓存返回，跨任务复用
    public static ExpertKind MapKind(ModelType targetType);   // 目标模型类型→对口专家(Entity/Service/View，Enum→Entity)；域外与判定不了落General
}
```

专家组成(对齐上文设计约束)：
* instructions：步骤专家角色模板+本类模型伪代码规范与正反示例+校验闭环要求(读→写→检查→修复、整体写回优先)+上游对齐规范(动依赖其他模型的构件前，先ReadModelCode读取上游实际产物对齐命名与字段——步骤间以工作区为共享黑板)；
* AIContextProviders：能力层经AgentSkillsProvider挂载Class-based技能包(见“技能库”矩阵)；不加载文件型技能源(语法规范由提示词承载)；会话压缩(ExpertCompaction：ToolResult折叠+Truncation兜底)另经builder级AsBuilder().UseAIContextProviders挂载——agent级提供者每次RunAsync仅执行一次、管不住工具循环内增长(详见变更日志2026-12-25)；
* 能力挂载：AgentSkillsProvider按“技能库”矩阵挂ExpertKind对应技能包(编排专家仅只读三包，不挂写包与ask_human)；
* 配置自定义DeltaChatHistoryProvider(AI/Agents/)：以「引用成员差量」持久化取代官方「排除ChatHistory归属」过滤——治愈压缩会话归档丢用户消息(上游microsoft/agent-framework#6972、#8441未修复，详见变更日志2026-12-25)；State与状态键沿用官方InMemoryChatHistoryProvider，既有档案原样读入，持久化仍经SessionStore。

编排专家(Orchestrator)：每张卡派工后的第一棒(Feature与BugFix同途，一律经编排规划、无旁路)——读设计文档与现状(只读技能包CommonModelSearch/CommonProblems判新建还是修改)，产出结构化Plan；不做任何模型写回，提问与修复由步骤专家承担；Plan须通过确定性校验(步骤类型∈ExpertKind可路由、拓扑有序、无环、互引模型已合入同步、targetType限v1编辑域四类)方可进入步骤循环，校验不过重新生成(限2次)；Plan按Index线性排序即依赖序——类型链Enum→Entity→Service→View承载无环的跨步依赖(实体枚举字段所需枚举先行)，v1不设步骤级依赖字段；循环引用不能由序表达，一律合入单步的TargetModels批次(跨类型无环：Service/View只引用Entity，故同类合批即覆盖)；“先写骨架后补引用”仅是步骤专家会话内的兜底技法，不上升到Plan层。

### SessionStore — 会话持久化
用MAF官方SerializeSessionAsync/DeserializeSessionAsync将AgentSession存为本地JSON(sessions/{sessionId}.json)，实现重启/换提供者可读入。

```csharp
public sealed class SessionStore(string directory)
{
    public Task<AgentSession?> LoadAsync(AIAgent agent, string sessionId, CancellationToken ct = default);
    public Task SaveAsync(AIAgent agent, string sessionId, AgentSession session, CancellationToken ct = default);
    public Task DeleteAsync(string sessionId, CancellationToken ct = default);
}
```

* 存：agent.SerializeSessionAsync(session) → JsonElement → 写文件；取：读文件 → agent.DeserializeSessionAsync(element)。
* 反序列化失败(格式演进等)时删除坏文件、按新会话重建并记日志，不使任务崩溃。
* 已知局限：会话内容含提供者相关的推理项，跨提供者续读兼容性有限，v1接受。
* 迁移清理：历史版本曾把响应ID(resp_...)当conversationId落盘(引发previous_response_not_found 404)，读入时非conv_ ID一律置空恢复本地历史重放(LoadAsync.ClearLegacyConversationId)。

### TaskWorkflow — 轻量编排管道
单卡执行的两级编排：规划(Plan)→逐步执行→分步校验→终检回写；支持待人工状态的暂停与恢复(WaitReason区分原因)，恢复自首个非Done步骤续进。v1不引入MAF Workflows包，用普通异步方法实现；升级触发条件见“简化边界”。提示词中应用引用句一律为"名称(AppId)"(技能脚本appId参数用括号内原值)并要求模型面向人文本(Result/Question/验收步骤)沿用该形式；详情对话框对已落盘文本中的裸应用ID同式归一(见"列与卡片")。

```csharp
public sealed class TaskWorkflow(ITaskStore tasks, ExpertAgentFactory factory, SessionStore sessions)
{
    public event Action<AITask, string>? Progress;   // (任务, 日志)供看板/聊天面板展示

    /// 执行一个Doing任务，返回终态(Done/Failed/WaitingForHuman)
    public Task<AITaskStatus> RunAsync(AITask task, CancellationToken ct);

    /// 待人工处理后恢复：把人工回答作为用户消息续跑当前步骤会话，步毕回到编排循环
    public Task<AITaskStatus> ResumeAsync(AITask task, string humanAnswer, CancellationToken ct);
}
```

RunAsync流程(两级：规划→步骤循环)：
1. Attempt++，超MaxAttempt直接置Failed终止(“重试耗尽”的流程落点)；状态置Doing回写存储；
2. Plan未成形：编排专家(主会话SessionId=task-{id})读工作区判各目标模型存在性(定IsNew)、解析Description(末尾模型清单)生成结构化Plan并回写——简单需求自然就是一步Plan，卡不设指名目标模型的免规划快路(存在性判定本就是编排职责)；
3. 自首个非Done步骤起循环：按步骤TargetType取对口专家单例→恢复/新建步骤会话(task-{id}-s{index})→agent.RunAsync执行该步(提示词=总体设计+本步DesignPoints+已完成步骤产物清单)，Agent经技能脚本编辑模型(结构化操作优先，文档型write_doc兜底)；中断/重试再入本步时结构化操作“先查后改”+文档型先读现状续写，步骤幂等由脚本代码保证；
4. 步骤校验闭环：本步TargetModels全部写完后经CommonProblems整批get_model_problems(互引批次的中间态不单独校验)→有错误→诊断回喂本步专家修复(限3轮)→仍不过则步骤Failed、任务置Failed中止；
5. 任一步骤专家调用ask_human(AskHumanSkill) → 管道于本轮结束检测到登记，抛TaskPausedException → 任务WaitingForHuman+记录Reason与Question(Plan进度冻结于当前步骤，步骤会话已先行保存)；
6. 全部步骤Done → 终检TouchedModels逐个(写脚本已确定性注册，无须解析会话记录) → 编排专家收尾产出Result摘要 → 任务Done；BugFix卡的收尾须对照Description的期望行为复核改动并写明人工验收步骤(v1校验闭环是Roslyn静态诊断，证明修复“合法”不证明“正确”，行为验收留给人工)；
7. 执行期未处理异常(LLM调用失败、工作区异常等) → WaitingForHuman(Reason=Recovery)，人工拖卡定夺(回Doing重试或回Todo搁置)；与“预期失败→Failed”分界清晰；
8. 提供者已在Agent构造时按绑定注入，运行期无per-task provider概念；每步与每轮修复均保存会话，中断后可从首个非Done步骤续跑。

待人工闭环：看板按Reason显示(待审核/待选择/待恢复)与Question → 人工在卡片回答对话框输入PendingAnswer并拖回Doing → Runner检测PendingAnswer经ResumeAsync续跑当前步骤会话，答毕该步完成后编排循环自后续步骤继续，PendingAnswer用后清除。

### BackgroundTaskRunner — 后台执行器
AppStudio进程内的单工作循环，轮询Doing任务逐个交给TaskWorkflow；随设计工具生命周期启停。

```csharp
public sealed class BackgroundTaskRunner(ITaskStore tasks, TaskWorkflow workflow) : IDisposable
{
    public void Start();              // 启动轮询循环(默认间隔5秒，可配)
    public Task StopAsync();          // 优雅停止：取消当前任务、退出循环
    public event Action<AITask>? TaskStarted;
    public event Action<AITask>? TaskFinished;
}
```

单worker串行执行，仅轮询当前应用(ActiveAppId)的Doing任务，其他应用任务不派工；订阅ITaskStore.Changed，执行中任务被拖离Doing即取消本轮(看板取消语义)；进程关闭或应用切换视同优雅停止——取消当前任务，任务保持Doing，下次启动或切回自动续跑(Attempt/MaxAttempt防无限循环)；WaitingForHuman任务不被轮询，等人工在看板按Reason处置；防御性兜底：仅拾取前序任务全部Done的Doing任务(派工已在拖拽层门控，此处只防旁路路径)。

### 技能库(class-based与嵌入资源skills) — 专家能力层
模型编辑不用自由文本粗工具，而是一组C#类技能：每个能力域一个AgentClassSkill<T>类，方法标[AgentSkillScript]即成为带强类型参数的原子操作脚本(描述与JSON schema自动生成，经run_skill_script工具执行)；由AgentSkillsProvider按ExpertKind挂载(组合根注册表)，渐进披露使上下文只常驻技能元数据(约100 tokens/技能)，操作说明书(Instructions)按需load_skill。写操作按模型本质分层：元数据结构化模型(Entity/Enum/Workflow/Permission等)用细粒度结构操作(先查后改、天然幂等，写入即确定性注册TouchedModels)；伪代码/代码文档模型(Service/View/Report)用文档类脚本(read_doc/write_doc整体写回/list_methods)，不把文本编辑硬塞成结构操作。

技能库另含嵌入资源形态(无脚本)：csproj将ext/PixUI/src/skills/pixui-expert技能包(SKILL.md+references组件参考)以AppBoxDesign.AI.Skills.前缀Link嵌入程序集，EmbeddedSkillsLoader.LoadSkills按资源目录名加载为EmbeddedSkill(仅View与General兜底挂载)，经同一AgentSkillsProvider装配，load_skill/read_skill_resource渐进披露。注意SDK生成的清单资源名会把连字符净化为下划线：资源目录名为pixui_expert(即PixUiExpertSkillName)，SKILL.md frontmatter名仍为pixui-expert，模型侧load_skill所见为连字符形式。

技能包与专家挂载矩阵(通用包多类共享同一实现即复用；Orchestrator仅挂只读包；PM不挂任何模型能力)：

| 技能包(类) | 主要脚本 | Entity | Service | View | General | Orchestrator |
| --- | --- | :-: | :-: | :-: | :-: | :-: |
| CommonModelSearch | find_model/list_models/find_referenced_by(反向引用)/list_service_methods(服务方法签名,Roslyn语义扫描)/list_entity_fields(实体成员与类型) | ✓ | ✓ | ✓ | ✓ | ✓ |
| CommonProblems | get_model_problems(复用现有GetProblems.Execute，整批或指定模型) | ✓ | ✓ | ✓ | ✓ | ✓ |
| CommonWorkspace | design_tree概览/list_pending_changes/list_data_stores(数据存储清单，映射询问备选项来源) | ✓ | ✓ | ✓ | ✓ | ✓ |
| AskHumanSkill | ask_human(经AgentRunGates登记暂停请求→管道抛TaskPausedException→WaitingForHuman，Reason=Choice；卡级暂停，Question呈现于看板卡片) | ✓ | ✓ | ✓ | ✓ | — |
| EntityModelOps | create_entity(可携storeName建绑)/add_field(enumModelName先建后引)/add_ref/add_set/bind_sql_store/set_primary_keys/find_relationships(双向)；索引操作待深化 | ✓ | — | — | ✓ | — |
| EnumModelOps | create_enum/add_item/list_items(归实体专家托管：实体枚举字段先建后引) | ✓ | — | — | ✓ | — |
| ServiceModelOps | create_service/read_doc/write_doc/list_methods | — | ✓ | — | ✓ | — |
| ViewModelOps | create_view/read_doc/write_doc/list_binding_targets | — | — | ✓ | ✓ | — |
| ModelDocOps | repair_doc(重建缺失Roslyn文档；Detached代码视图按create_view同款模板写回Staged)/delete_model(删除模型记录，守卫与删除步骤复用设计器DeleteCommand.DeleteModelNode) | — | — | ✓ | ✓ | — |
| PixUIExpert(嵌入资源包，EmbeddedSkillsLoader加载，无脚本) | load_skill/read_skill_resource：SKILL.md手册+references/*组件参考(PixUI构建用户界面用) | — | — | ✓ | ✓ | — |

报表与工作流无技能包——v1移出范围(见“简化边界”)；设计涉及这两类模型时由PM与用户确认剔除或转人工。

实施要点：
* 脚本类均为DesignContext/现有元数据API的薄包装，可脱离LLM单测；步骤再入幂等由操作脚本“先查后改”保证(同名成员已存在返回既成事实)；
* 互引批次纪律(同批全部写完→CommonProblems整批校验，中间态不校验)写入各包Instructions；编排专家靠只读包判新建还是修改，不挂写包与ask_human(设计歧义在聊天审计阶段消除)；
* 审批策略：只读脚本自动放行；写脚本v1在卡内直接执行，按脚本审批门留作演进(run_skill_script天然支持逐工具粒度)；不启用外部脚本沙箱/进程隔离(设计时进程内可信代码)；AgentSkillsProvider以三包全免审批选项装配(DisableLoad/ReadResource/RunScriptApproval)；
* 暂停与登记语义：ask_human与写脚本经AgentRunGates(AsyncLocal运行域门)分别登记暂停请求与TouchedModels——不依赖工具异常穿透中间件，TaskWorkflow在每轮RunAsync后检测并转TaskPausedException；单worker串行下按轮隔离；
* 能力层不侵入知识层——提示词仍承载伪代码语法规范、角色与流程纪律(见待办“系统提示词”)，技能Instructions只写操作手册与使用时机。

### 组合与文件布局
* AIRuntime静态组合根：持有上述实例，生命周期与AI Designer页签严格同呼吸——打开首用时经AIDesignerCommand接线并启动Runner，关闭时经AppDesigner.OnClose触发Shutdown释放(重开再惰性重组，不用AI的会话全程零成本)；壳层不再挂接：退出时若页签仍开则无优雅取消，但步骤会话与Plan状态均随步落盘、卡片保持Doing，重启后靠幂等续做补齐；提供者注册表系配置面懒建(Settings面板先于打开AI Designer也可管理提供者与绑定，仅providers.json落盘、不组装Agent不启Runner，正式组装复用同一实例)；缺省提供者由LlmProviderRegistry首次运行经环境变量种子建立(AIOptions已停用)。
* 实例与会话分离：PM与专家Agent均为单例(专家每ExpertKind一个)，Agent无状态、上下文全部承载于AgentSession，一个实例并发服务多个会话(每卡一组任务会话：主会话+各步骤会话；PM会话每应用一个)；专家任务已由单worker串行，PM多页签并发运行安全。
* 存储目录：%LocalAppData%\AppBox\AI\(tasks.json + sessions\*.json + providers.json含提供者注册与Agent绑定表)，路径可配置。
* 新增文件均放AppStudio/AI/：AITask.cs、TaskStore.cs、LlmProviderRegistry.cs、ExpertAgentFactory.cs、TaskWorkflow.cs、SessionStore.cs、BackgroundTaskRunner.cs；TaskStore/SessionStore为接口+JSON实现，将来可换后端而不动上层。
* 看板视图放AppStudio/AI/View/TaskKanBanView.cs(已实现，见“看板界面设计”)；AppStudio.csproj已增PixUI.KanBan与PixUI.MarkdownEditor项目引用。

### 简化边界(本期不做)
v1编辑域限于枚举/实体/服务/视图四类模型——报表(ReportModel)与工作流(WorkflowModel)暂不纳入(不建对应专家与技能包，编排确定性校验拒绝域外targetType，涉及时由PM与用户确认剔除或转人工)，列为演进项；不引入MAF Workflows包与子Agent内嵌控制流(agent-as-tool，TaskWorkflow为手写管道+Plan数据)；不做自定义ChatHistoryProvider(用官方会话序列化)；不做函数审批HITL(run_skill_script按脚本写审批门，v1只读自动放行+卡内写直执)、结构化输出RunAsync<T>、并发多worker、服务端托管执行——均列为演进项。看板不做卡片在线编辑与新建(任务与设计仅经PM聊天维护)、不做列内排序持久化、不做筛选UI，同样列为演进项。

不引入MAF Workflows的决策要点(防实现期重议)：
* 理由：卡内步骤集由设计在运行时动态决定(Plan是数据不是静态图)，图式表达用不上；步骤链线性、单worker串行，依赖序与检查点用普通循环即可(拓扑序本就是确定性函数)；会话级检查点(AITask状态+Plan步骤态+SessionStore)已覆盖中断恢复，无需图中段节点续跑；工作流引擎自持的图位点状态会与tasks.json+Plan形成双状态源，且该包不在当前依赖内。
* 切换触发条件：卡内步骤扇出并行、服务端托管长任务(跨进程检查点与重放)、Magentic/Handoff动态调度、或红线放宽为卡间自动链式派工——届时以TaskWorkflow接口(RunAsync/ResumeAsync/Progress)为替换边界，看板/PM/Runner上层不受影响。

不引入子Agent(agent-as-tool，专家调用内嵌编排会话)的决策要点(防实现期重议，与上则同源)：
* 理由：控制流将住进编排专家的对话上下文，“执行到哪步”不再是Plan外置状态，恢复语义落空(重启/崩溃续跑/拖卡重试全靠“首个非Done步骤”，而嵌套工具调用中途不可持久化——真要durable就得回头买Workflows)；各步全部产物经tool result回灌父上下文即刻膨胀，而编排者对这些代码内容毫无消费价值；推理集中于单Agent后“提供者按ExpertKind绑定注入”失去着力点；待人工与进度隐于嵌套调用，看板退化为解析消息流，破坏tasks.json唯一真相——换来临场适应性的代价恰是v1刻意不要的。
* 切换触发条件：需要执行期动态改道(探索式重构、多轮试探修复、开放式协作)时转Magentic/Handoff——与Workflows切换同属演进桶，替换边界同为TaskWorkflow接口，上层不动。

## 看板界面设计(v1)

看板是唯一的卡级任务处置界面：派工、取消、待人工处置、重试均由人工拖动卡片完成；派工后卡内步骤由后台按Plan自动执行，人不再逐步操作。以PixUI.KanBan组件实现(KanBanView/KanBanController，内置卡片拖动与插入位置提示)，自演进项提升为v1范围。

### 宿主落位(AI Designer)
* 与DesignTree脱钩：应用节点不再开设计器。新建无模型特殊节点“AI Designer”，沿用DependencyNode同款机制——DesignNode派生的特殊节点+DesignerPad.BuildBody专分支构建AppDesigner，入口挂主菜单Apps第一项(命令参照DependencyCommand，MenuItem.SubMenu("Apps",...)现成)；
* 全局唯一：命令内缓存单例节点(_node ??= new AIDesignerNode())，OpenOrActiveDesigner命中既有页签幂等激活——全进程只允许开一个“AI Designer”；关闭页签不影响存储中的任务状态；
* 顶部工具栏：应用选择器枚举设计树全部ApplicationModel，选中项直接写入DesignStore.ActiveAppId(State，单一来源)，看板与聊天随之重绑当前应用；
* AppDesigner内上下分栏(看板较宽优先横向展开)：上Expanded承载TaskKanBanView(本应用看板)，下固定高约260承载AIChatView(PM聊天)；
* 当前应用：DesignStore.ActiveAppId(State)单源——仅由AI Designer顶部工具栏的应用选择写入(打开面板默认选中首个应用)，未选择/面板关闭为null；Runner仅对ActiveAppId派工，null即不派工(执行中任务取消并保持Doing，重新选择后继续)。原“按激活页签推导”方案已取消：打开模型设计器不再自动触发派工，AI执行域与人工编辑域以AI Designer为唯一交接口。

### 列与卡片
* 四列：Todo(待办)/Doing(进行中)/WaitingForHuman(待人工)/已完成/失败(Done与Failed合并末列，卡片彩字角标区分)，除末列外与AITaskStatus一一对应；
* 卡片摘要统一由AITask.Summary字段承载(管线随生命周期落盘，TaskSummary确定性压平为单行≤200字)：WaitingForHuman显示Reason子标签(待审核/待选择/待恢复)+问题摘要，Done/Failed显示Result摘要，其余状态显示目标小节摘要；旧任务Summary为空按状态回退现算；
* 卡片内容：标题、Tag(功能/修复色彩标签)、Attempt/MaxAttempt、卡片摘要(Summary字段，空则按状态回退现算)、Plan步骤进度(如2/5)；点击卡片弹详情对话框(完整Description/Result、Plan逐步状态、TouchedModels触达模型清单——以"名称(ID)"呈现、已删除模型兜底"ID(模型已删除)"——与删除任务操作、按步骤/模型定位审查；LLM日志按钮(仅待人工/已完成/失败显示)二级弹窗查看该卡编排主会话+Plan步骤会话消息记录(TaskLlmLog拼Markdown：用户/AI文本、思考blockquote、工具调用参数与工具结果代码块、单条超2000字符截断标注、无存档/空历史会话整章跳过)；LLM产出文本(设计文档/设计要点/Question/Result)中的裸应用ID呈现时归一为"名称(AppId)")；
* DependsOn未全Done的卡片显示等待标注(列出未满足前序的标题)；详情对话框列出全部前序任务及其实时状态；
* 列内按CreatedAt升序，唯末列(已完成/失败)按UpdatedAt倒序(最近一次状态变更回写时刻即完成时刻)——最近完成的卡置顶；同列重排在v1不持久化——CardMoved源列==目标列时直接Refresh()还原。

### 拖拽流转与副作用(状态机白名单)
OnAllowDrag禁拖Done卡；OnAllowDrop按下表校验，非法拖拽回弹；依赖检查落在派工时点(Todo→Doing要求DependsOn全部Done，未满足回弹并Notification提示未满足前序)；CardMoved先经ITaskStore.UpsertAsync回写，失败则Refresh()还原——存储是唯一真相，副作用如下：

| 源列→目标列 | 语义 | 副作用 |
| --- | --- | --- |
| Todo→Doing | 派工 | 校验DependsOn全部Done(未满足则回弹提示)；置Status=Doing，Runner轮询经RunAsync执行 |
| Doing→Todo | 取消 | Runner执行中则取消本轮；Attempt保留 |
| WaitingForHuman→Doing | 恢复 | 弹回答对话框写入PendingAnswer(Choice必填；Review/Recovery可空，分别表示通过/重试意向)；PendingAnswer非空Runner经ResumeAsync续跑当前步骤会话、步毕自动推进后续骤，否则视为重新派工走RunAsync(自首个非Done步骤)并清Attempt |
| WaitingForHuman→Todo | 搁置 | 清Question/Reason/PendingAnswer，回到待办排队 |
| Failed→Doing | 立即重试 | Attempt清零开新一轮，自Plan首个非Done步骤续跑(已成功步骤不重做，步骤会话续用) |
| Failed→Todo | 重新排队 | Attempt清零回待办，等待再次派工 |

### 刷新与线程模型
* ITaskStore.Changed由后台Runner线程触发，看板须编组回UI线程再重建受影响列；
* 看板与聊天解耦：PM不参与执行后，进展感知v1兜底为聊天内QueryTasks查询(可念读Question并给处置建议，不代答)；状态变化主动推送聊天留作演进项。

### 实现要点
* AppStudio/AI/View/AppDesigner.cs：View实现IDesigner(无模型挂载，与DependencyDesigner同款；SaveAsync/RefreshAsync空实现，其内容不落模型存储)，上下分栏组合TaskKanBanView(上Expanded)与AIChatView(下约260)，顶部工具栏应用选择器写DesignStore.ActiveAppId(单源)；
* AppStudio/AI/View/TaskKanBanView.cs：构造KanBanController<AITask>(按Status分组列、OnAllowDrag/OnAllowDrop白名单、CardMoved回写与对话框)，cardBuilder按上文内容渲染卡片；回答/详情/LLM日志对话框内置(日志格式化在AI/TaskLlmLog.cs)；构造注入DesignContext——详情对话框触达模型经DesignTree解析为"名称(ID)"，解析不到兜底"ID(模型已删除)"；
* AppStudio.csproj引用..\..\ext\PixUI\src\PixUI.KanBan\PixUI.KanBan.csproj；
* 宿主接线已落地：AIDesignerNode特殊节点与DesignerPad.BuildBody分支、主菜单Apps首项AIDesignerCommand(单例节点幂等激活、全局唯一)、AIRuntime.Shutdown随AppDesigner.OnClose页签关闭触发、ActiveAppId单源由AppDesigner工具栏独占写入。

## 项目主管Agent与聊天设计(v1)

项目主管Agent(ProjectManagerAgent)是对话式入口：与用户对话澄清需求、著成功能设计并建卡、聊天循环审计迭代、只读汇报进展；卡级派工、取消、重试由人工在看板完成，派工后执行由后台按设计依赖自动编排(见“看板界面设计”)；构建于上文v1类结构之上(ITaskStore/BackgroundTaskRunner/TaskWorkflow/ExpertAgentFactory/SessionStore/TaskKanBanView)。

### 定位与边界
* PM是“项目主管”：需求澄清→设计著述→建卡→审计迭代(改Todo卡设计)→汇报进展(只读)；不触发任何任务状态变更——卡级派工/取消/恢复/重试均由人工拖动看板卡片处置(见“看板界面设计”)。
* 不绑定模型能力技能包与Skills：改模型是专家的职责(ExpertAgentFactory+技能库)，PM只持有卡内容工具(建卡/改设计/查询)与只读工作区事实工具(ListDataStores数据存储清单、QueryAppModels模型清单、GetModelDetail模型详情——模型事实先经工作区查证：BugFix疑影响范围点名前先核对清单，设计文档写字段/签名/视图结构前先读详情；查不到的再以用户陈述为准)，无状态与执行类工具，职责分离。
* 聊天界面置于AI Designer(即AI设计面板)的下栏：单例PM Agent+工具栏当前应用的会话(sessionId=pm-chat-{appId})，宿主接线见“看板界面设计”。

### PM工具(PMTools，7个AITool：两写五读)
```csharp
/// 经闭包绑定ITaskStore与当前应用解析器(读DesignStore.ActiveAppId，调用时解析)与DesignContext(解析应用/模型名称为"名称(ID)")，AIFunctionFactory.Create生成AITool；随PM单例整体构造、跨应用复用。写工具仅涉任务内容，不涉状态与执行
public sealed class PMTools(ITaskStore tasks, Func<int?> currentAppProvider, DesignContext designContext)
{
    public Task<AITaskView> CreateTask(string title, string description, AITaskTag tag, int[]? dependsOn = null);
    // 建任务：Status=Todo、AppId=当前应用、dependsOn存前序卡id(校验存在、无环)；返回id。Feature的description=完整设计文档(目标模型清单类型/名/新建或修改、实体字段、服务签名、视图绑定与关系)；BugFix的description=复现步骤+期望行为+疑影响范围；影响面一律由编排专家从描述与工作区现状推断，卡不预指目标模型
    public Task<AITaskView> UpdateTaskDesign(int id, string title, string description);
    // 审计迭代：仅允许Todo卡改标题与设计，其余状态返回错误(派工即冻结，要改先拖回Todo)；不改状态、不触发执行；重写设计同时作废旧Plan并经SessionStore删除本卡主/步骤会话，重新派工时从头规划(防旧设计残留污染)
    public Task<IList<AITaskView>> QueryTasks(AITaskStatus? status = null, AITaskTag? tag = null);
    // 查询当前应用的任务列表(按AppId过滤)，供进展汇报
    public Task<AITaskView?> GetTask(int id);
    // 任务详情(含Reason/Question/Result/Attempt)；PM可念读Question并给处置建议，回答入口在看板卡片对话框
    public string ListDataStores();
    // 只读工作区事实：数据存储清单(名称|类型|缺省标记)——PM询问实体映射至哪个数据库前调用，备选项须来自清单；仅Sql类型可绑定
    public string QueryAppModels(string? type = null, string? nameFilter = null);
    // 只读：当前应用模型清单(每行"类型 名称(ID)"，可按类型与名称部分匹配[大小写不敏感]过滤)——BugFix疑影响范围点名前核对模型名
    public Task<string> GetModelDetail(string name, string? type = null);
    // 只读：模型详情(按名定位，大小写敏感；查无返回相似名候选、跨类型重名以type消歧)——实体输出成员清单+持久化形态(存储名)+被引用来源，枚举输出枚举项，服务与代码视图输出源码(12000字符截断)，Live视图注明无源码；实体成员格式化抽至ModelLookup.FormatEntityMembers与list_entity_fields技能共用
}
```

任务工具一律返回LLM视图AITaskView：AppId/ModelId裸值不下发，替换为"名称(ID)"(AppRef/TouchedModels；已删除模型兜底"ID(模型已删除)")——PM除只读数据存储清单外无模型读取工具，任务工具结果即其工作区事实来源，INSTRUCTIONS要求念读沿用该形式；ListDataStores返回纯文本清单(名称|类型|缺省标记)，供映射询问给备选项。

任务卡以自增整数Id标识(见AITask)：用户可在聊天中按@Id指向具体卡片，PM收到@编号时先经GetTask/QueryTasks取最新状态再作答——Id全局递增且永不复用，历史会话中的@指向不会漂移。

不提供派发/回答类工具：卡级执行入口一律在看板(人工拖卡)，PM职责边界止于设计与建卡改卡；派工后卡内的自动编排由TaskWorkflow承担，与PM无关。

### 聊天成设计、看板派工、卡内自编排闭环
1. 用户提需求(如“实现订单模块，具体要求：xxx”) → PM著成设计并CreateTask(Feature, Todo)，Description即完整设计文档；
2. 用户继续提要求改设计 → PM UpdateTaskDesign重写(Todo期间方可)，Loop直至用户确认设计无误；
3. 用户看板拖Todo→Doing派工 → BackgroundTaskRunner → TaskWorkflow：编排专家解析设计出Plan → 步骤专家按Enum→Entity→Service→View依赖序自动执行(分步校验闭环)；
4. 步骤遇需人工 → 任务WaitingForHuman+Question → 用户看板卡片填回答拖回Doing → 自当前步骤续跑，步毕自动推进后续骤；
5. 取消/重试均拖卡：Doing拖回Todo取消本轮(回Todo后PM方可再改设计)；Failed拖回自首个非Done步骤续跑(清Attempt)；
6. Done → Result+Plan逐步态+TouchedModels呈现审查(仅Todo/Done/Failed卡可删除，执行中与待人工卡须先拖回Todo) → 用户据此与PM重新对话，进入下一轮迭代(新卡)。

### 组装与会话
* ProjectManagerAgent放AppStudio/AI/，沿用ExpertAgentFactory构建路径：builder级chatClient.AsBuilder().UseAIContextProviders(ExpertCompaction).BuildAIAgent + LlmProviderRegistry.GetChatClient(GetBinding("PM"))(绑定提供者，缺省default；会话压缩经builder级挂载——agent级提供者每次RunAsync仅执行一次、管不住工具循环内增长)+options.ChatHistoryProvider=DeltaChatHistoryProvider(引用差量持久化，治愈压缩会话归档丢用户消息——详见变更日志2026-12-25)；
* 单例实例：AIRuntime仅持有一个PM，Agent不携带应用状态；唯一AI Designer页签随工具栏切换应用复用该实例，对话按pm-chat-{appId}会话隔离；
* 工具动态定位当前应用：CreateTask/UpdateTaskDesign/QueryTasks在调用时刻解析DesignStore.ActiveAppId(聊天发送必发生于激活的AppDesigner页签，语义一致)；
* 会话按应用持久化(多份)：sessionId=pm-chat-{appId}，经SessionStore保存，重启后可读入续聊；
* INSTRUCTIONS要点：项目主管角色；标签与著述规范(按需求性质选AITaskTag：Feature—Description须为完整设计文档(目标模型清单含类型/名/新建或修改、实体字段、服务签名、视图绑定与关系，v1范围限枚举/实体/服务/视图四类——涉及报表与工作流的需求须向用户说明并剔除或转人工；末尾按依赖顺序小结并标注互相引用的模型组——如Order与OrderItem双向引用须成组，供编排合并进步)；BugFix—Description须含复现步骤、期望行为与疑影响范围，修复同样展开为Plan步骤连跑校验闭环)；审计循环纪律(用户改需求即UpdateTaskDesign重写，仅Todo卡可改——派工后设计冻结，要改请用户先拖回Todo)；建卡后引导用户核对设计并去看板拖卡派工(PM无派发与回答工具，不得承诺代为执行)；进展汇报规范(QueryTasks/GetTask只读，引用Plan步骤进度与Failed原因)；待人工任务可念读并解释Question、给处置建议(回答仍由用户在看板填写)。

### 对AITask的影响(v1类结构增补)
* 新增字段AppId：所属应用(聊天与看板均宿主于AI Designer面板，任务按应用范围管理，查询按当前应用过滤)；
* 新增字段DependsOn：前序任务id列表，拓扑约束(派工时看板门控、Runner兜底过滤、CreateTask建单时无环校验)；
* 新增字段Plan(TaskStep列表)：卡内执行计划，编排专家从设计解析生成，逐步态承载进度与恢复锚点；不再设GroupId(功能自包含于一卡)；
* 新增字段PendingAnswer：人工回答缓冲，看板回答对话框写入，Runner续跑后清除；
* 状态机不新增状态。

### 聊天界面集成契约(AI Designer下栏)
* AIChatView(放AI/View/)包装PixUI.AIChatBox.ChatBox，以单例PM Agent+按应用sessionId构造；宿主为AI Designer下栏，随工具栏应用切换(ActiveAppId)以新appId重建实例并加载对应会话(pm-chat-{appId})，历史会话经SessionStore留存可回；
* 绑定：ChatBoxController.OnSendMessage → agent.RunStreamingAsync(text, session, options, ct)流式消费：TextContent→AppendAIContent(text)、FunctionCallContent→AppendAIFunctionCall(name, args)、推理内容→AppendAIContent(thinking: true)；
* SessionRunning状态跟随运行；OnCancelSession→取消本轮CancellationTokenSource；Reset按钮(ChatInputView右下角，运行中禁用)→OnResetSession：等上轮保存完成→经SessionStore归档旧会话(重命名pm-chat-{appId}-{时间戳}.json留存，不再读入)→重建新会话；
* 历史按钮(ChatInputView，宿主接OnShowSessionHistory才显示，运行中禁用)→SessionHistoryDialog(AI/View/)列出SessionStore归档件(ListArchives按时间降序)；恢复时先把现行会话归档留存、再把选中归档改回现行会话(RestoreArchive，拒绝非法文件名)；消息区清空并经SessionReplay回放存档历史，会话上下文延续；
* 历史回放(SessionReplay，AI/)：重启读回会话与会话恢复后解析存档stateBag.*.messages($type：text/reasoning/functionCall)回放到消息区——user文本→AppendUserMessage(库新增，不触发发送)、reasoning→thinking渲染、functionCall→FunctionCall元素(参数保留原始JsonElement与在线路径一致)；tool结果默认不回放(由PM下轮文本归纳)，ParseHistory经includeToolResults开关增析role=tool的functionResult为ReplayToolResult(任务LLM日志查阅用，聊天回放不消费)；视图未布局(ChatBoxController.IsWidthReady)或坏档时跳过不阻断；
* 每轮结束经SessionStore保存会话；工具调用以FunctionCall元素呈现，结果由PM下轮文本归纳。

### 与现有代码的关系
* AIGeneratePad(对当前设计器AI生成)与本方案语义不同，保持不动；
* DesignStore旧AI Options静态字段(AIModelName/AIApiUrl)待v1实现时由LlmProviderRegistry取代并清理。

## 待办事项
- [x] 废弃appbox-expert全册技能：系为旧单Agent设想(AppBoxAgent，已移出本方案视野)而设计——SKILL.md占位已删除(csproj通配EmbeddedResource自动失效，无须改引用)；伪代码语法规范由各专家系统提示词承载(见“系统提示词编写”)；本方案不涉文件型技能源与AppBoxAgent自身的去留。
- [x] 设计类结构(v1简单方案，见上文“类结构设计”)。
- [x] 项目主管Agent与聊天设计(v1，见上文“项目主管Agent与聊天设计”)。
- [x] 看板界面设计(v1，见上文“看板界面设计”)。
- [x] 实现类结构，拆分为(15/15全部完成)：
  - [x] AITask：看板任务实体、状态机、待人工原因(WaitReason)与AppId/PendingAnswer/DependsOn/TouchedModels/Plan(TaskStep)字段(已实现：AI/AITask.cs，含会话id约定辅助)
  - [x] ITaskStore/JsonTaskStore：tasks.json持久化、Changed事件通知(已实现：AI/TaskStore.cs，SemaphoreSlim+临时文件原子替换，ModelId以long数值持久化，枚举存字符串)
  - [x] LlmProviderRegistry：多提供者注册与IChatClient缓存+Agent绑定表(已实现：AI/LlmProviderRegistry.cs，Bind/GetBinding/AgentBindingChanged，providers.json落盘，环境变量种子)
  - [x] 提供者管理与绑定UI：SettingsPad扩展(已实现：Pads/SettingsPad.cs重写——提供者列表/添加/编辑/删除/设默认 + PM与各ExpertKind绑定按钮组(✓标记当前，点即Bind即时生效)；配套LlmProviderRegistry增Unregister/DefaultName；绑定下拉以按钮组替代(PixUI无现成ComboBox，提供者数量小，按钮组免弹层依赖))
  - [x] ExpertAgentFactory：按类型构建专家Agent，按ExpertKind单例并按绑定表注入IChatClient(改绑定弃缓存重建)；MapKind=目标模型类型→对口专家，Enum/Report/Permission与判定不了落General(已实现：AI/ExpertAgentFactory.cs，INSTRUCTIONS已成文(通用纪律+角色技能面)；技能包已经SkillMounts挂载注册表接入AgentSkillsProvider全免审批装配)
  - [x] SessionStore：MAF会话序列化持久化(sessions/*.json)(已实现：AI/SessionStore.cs，官方Serialize/DeserializeSessionAsync、坏文件删除自愈、临时文件原子替换、ArchiveSession归档留存[重置会话用，重命名{sessionId}-{时间戳}.json不再读入]、ListArchives/RestoreArchive[会话历史列表与恢复：按sessionId前缀列归档件时间降序；恢复先把现行会话归档留存再改回，拒绝非法文件名]、ReadHistory[只读解析stateBag.*.messages历史条目，提供者键名不硬编码，坏档不删除]；修正——会话序列化必须走agent默认选项保多态契约，自定义排版仅用于文件落盘，由L0测试首跑发现；根治(previous_response_not_found 404)——GetChatClient改AsIChatClientWithStoredOutputDisabled(store=false无状态、本地历史全量重放，免疫引擎响应过期/重启/换提供者)，LoadAsync读入时清理历史resp_ conversationId(非conv_置空；setter为internal仅能在JSON层清理)，L0增迁移回归用例)
  - [x] TaskWorkflow：两级管道(编排专家出Plan→确定循环逐步对口专家+分步校验)，待人工暂停/自首个非Done步骤恢复(已实现：AI/TaskWorkflow.cs，Plan解析校验重发限2、resume不计Attempt、PendingAnswer消费即清、未处理异常→Recovery、TaskPausedException类型就位；分步校验经StepVerifier钩子注入，随技能库接线；提示词应用引用句为名称(AppId)——脚本appId参数用括号内原值，模型面向人文本(Result/Question/验收步骤)须沿用该形式)
  - [x] BackgroundTaskRunner：单worker轮询执行、优雅停止与续跑(已实现：AI/BackgroundTaskRunner.cs，currentAppProvider注入当前应用、Changed拖离Doing即取消、应用切换监控视同优雅停止、PendingAnswer非空走ResumeAsync、DependsOn兜底过滤)
  - [x] 技能库通用包：CommonModelSearch/CommonProblems/CommonWorkspace/AskHumanSkill(已实现：AI/Skills/CommonSkills.cs，含ModelLookup共享工具，均为现有API薄包装)
  - [x] 技能库专家包：EntityModelOps/EnumModelOps/ServiceModelOps/ViewModelOps+SkillMounts挂载注册表(已实现：AI/Skills/ExpertSkills.cs，含DocOps整体读写与TouchedModels登记；v1编辑域四类，workflow/report技能包已随范围移出——原实现仅外壳+参数，删除；持久化绑定落地——create_entity可携storeName建绑(与设计器新建对话框同款原子路径，表名前缀=应用名+点)、bind_sql_store(仅未绑定且无引用/集合成员实体可绑，同存储no-op、换绑拒绝)、set_primary_keys(复用ChangePrimaryKeys.Execute设计器路径，EntityField限定、复合主键多名称、allowChange仅设计明确时传true)、CommonWorkspace增list_data_stores只读脚本)
  - [x] 创建脚本DesignTree挂载：四个create_*(entity/enum/service/view)接收ModelCreator.Make返回值后经TreeMount把新节点挂载至设计树(已实现：AI/Skills/ExpertSkills.cs——后台线程经AIRuntime.Initialize捕获的UI上下文(Shutdown清除)SynchronizationContext.Post编组，UI线程执行与新建对话框同款的ResolveToTree+TreeController.InsertNode，仅插入语义(不展开不选中，不抢占设计器焦点)；无头接线(UiContext=null)跳过挂载。修复：此前Make返回值被弃，AI新建后模型层已生效但UI树须重载才可见)
  - [x] AIRuntime组合根：惰性初始化接线(已实现：AI/AIRuntime.cs——Initialize由AIDesignerCommand在打开AI Designer前调用并启动Runner，幂等重开不重组装，不用AI则全程零成本；Shutdown移至AppDesigner.OnClose随页签关闭触发(未初始化no-op、可重入，重开经Initialize惰性重组)，壳层ProcessExit挂接已移除；配套DesignStore.ActiveAppId(State)——已按新方案简化为单源，仅AI Designer工具栏选择写入，null=不派工，原页签推导链已移除)
  - [x] ProjectManagerAgent：项目主管Agent(INSTRUCTIONS+PMTools五工具含UpdateTaskDesign审计迭代)，单例实例(工具调用时动态解析当前应用)，会话按应用隔离(已实现：AI/Agents/ProjectManagerAgent.cs+AI/Tools/PMTools.cs——ChatClientAgent经GetBinding("PM")注入提供者、绑定变更弃缓存重建；五工具经AIFunctionFactory.Create+Description特性成schema；GetOrCreateSessionAsync/SaveSessionAsync按pm-chat-{appId}读写；Initialize/Shutdown已并入AIRuntime组装与停机链；INSTRUCTIONS已成文(见系统提示词块)；任务工具返回AITaskView——AppRef/TouchedModels以"名称(ID)"呈现(PM除只读ListDataStores外无模型读取工具，任务工具结果即事实来源)，INSTRUCTIONS要求念读沿用；ListDataStores只读列出数据存储清单(名称|类型|缺省标记)供映射询问给备选项)
  - [x] AIChatView：ChatBox绑定与流式渲染(已实现：AI/View/AIChatView.cs——包装PixUI.AIChatBox.ChatBox+ChatBoxController，OnSendMessage→ProjectManagerAgent.RunStreamingAsync逐update分派TextContent/TextReasoningContent(thinking)/FunctionCallContent→AppendAIFunctionCall(fc.Name，Arguments)；SessionRunning跟随+一轮未完不接新话；OnCancelSession取消本轮Cts；每轮finally经SessionStore保存会话；宿主以新appId重建实例并先调CancelRun；Reset按钮经ChatBoxController.Reset清空消息区+OnResetSession归档旧持久化会话[等上轮保存落盘防写回；SessionStore.ArchiveSession重命名pm-chat-{appId}-{时间戳}.json留存不再读入]并重建新会话；历史按钮经OnShowSessionHistory→SessionHistoryDialog列归档件，选中RestoreSession切回现行会话+ClearMessages；重启读回与会话恢复经ProjectManagerAgent.ReplaySessionHistory→SessionReplay回放存档历史到消息区[user/thinking/functionCall映射，tool不回放，未布局或坏档跳过])
  - [x] TaskKanBanView：PixUI.KanBan接线(已实现：AI/View/TaskKanBanView.cs——四列=五态(Done/Failed合并末列「已完成/失败」展示)、卡片含Tag色彩/Attempt/卡片摘要/Plan进度/待人工Reason+Question/待前序标注；OnAllowDrag禁拖Done，OnAllowDrop按白名单矩阵+DependsOn门控(快照同步判定、同目标2秒去重提示)，同列重排Reload还原；CardMoved白名单副作用经UpsertAsync回写(失败还原)，待人工→进行中弹MarkdownEditor回答对话框(Choice必填校验、空答=重派清Attempt)；详情对话框MarkdownEditor渲染Plan逐步态/触达模型(构造注入DesignContext经DesignTree解析为"名称(ID)"，已删除模型兜底"ID(模型已删除)")/前序状态并含删除(状态守卫)；Changed经SynchronizationContext编组刷新；看板卡片与详情/回答对话框对LLM产出文本(Description/设计要点/Question/Result)中的裸应用ID经注入的DesignContext归一为"名称(AppId)"，历史文本同样生效；csproj已加PixUI.KanBan与PixUI.MarkdownEditor引用；卡片摘要改AITask.Summary字段落盘(单行≤200字)：建卡/改设计/拖卡/恢复=目标小节、待人工=Question、Failed/Done=Result，由TaskSummary纯函数生成(目标小节提取/通用压平/按状态回退)，视图渲染空则回退现算，PM视图不下发)
  - [x] AI Designer与宿主接线(已实现：AI/View/AppDesigner.cs含AIDesignerNode单例特殊节点+AppDesigner容器(工具栏应用选择器=ActiveAppId唯一写入方、默认取首个应用，上Expanded看板+下260聊天，切换先Detach/CancelRun，IDesigner.OnClose先Detach再AIRuntime.Shutdown)；AI/AIDesignerCommand.cs挂Commands注册并置于主菜单Apps首项(单例节点幂等激活、全局唯一，开前先AIRuntime.Initialize)；DesignerPad.BuildBody增AIDesignerNode分支；Shutdown随页签关闭触发不再挂ProcessExit，六件套与AI Designer同呼吸)

- [x] 系统提示词(INSTRUCTIONS)编写，共6个Agent(PM 1+ExpertKind 5)——正式提示词已成文并替换脚手架：ExpertAgentFactory(StepDiscipline通用纪律+Entity/Service/View/General角色块+OrchestratorInstructions)与ProjectManagerAgent(INSTRUCTIONS)。设计取向：通用纪律(先查后写/校验闭环/幂等续做/域内自洽/提问纪律/收尾汇总)+角色技能面按类展开；伪代码语法细节留给技能包说明书(load_skill)承载，提示词不重复手册：
  - [x] ProjectManagerAgent：已落AI/Agents/ProjectManagerAgent.cs——对话流程六步(澄清/著述/建卡/审计/汇报/待人工)+著述规范(Feature完整设计文档含互引成组标注、BugFix三要素、v1四类域、依赖写法)+三不纪律(不代执行/不代派工/不代答)+持久化归类著述(实体逐个标注「映射数据库→存储名」或「DTO(不映射)」、关联组同类同存储硬约束、主键字段须指明、映射决策经用户确认方可建卡、存储名须来自ListDataStores清单)，另注明PM除只读ListDataStores外无模型读取工具、事实以用户陈述为准
  - [x] Orchestrator编排专家：已落ExpertAgentFactory.OrchestratorInstructions——只读三包纪律、以工作区实况判新建/修改、Plan JSON schema(index/targetType四类/targetModels/isNew/designPoints)、依赖链排序+互引合批+合批减步+域外剔除一行说明、Feature/BugFix双收尾格式
  - [x] Entity实体专家：已落EntityRole——枚举先行/建模顺序(骨架按持久化归类落定→字段→主键→关系接线)、add_set需子实体back-ref前置、互引批整写后整检、持久化铁序(建绑create_entity携storeName或bind_sql_store→set_primary_keys→接线；SQL与DTO/跨存储不得互引，违则ask_human)、索引v1未覆盖转人工、幂等拒绝的应对
  - [x] Service服务专家：已落ServiceRole——read_doc→全文修改→write_doc整体写回铁律、list_methods查重、对齐上游实况、语义留白保守实现+标注、跨域缺失ask_human不绕开
  - [x] View视图专家：已落ViewRole——list_binding_targets/list_entity_fields/list_service_methods实证绑定(字段与真实方法签名必查，勿凭命名习惯臆造)、isLive按需、整体读写、样式细节不打断人工/结构缺失才提问
  - [x] General兜底专家：已落GeneralRole——先定位再选包、域外只读+转人工、查无模型列候选ask_human

- [x] 无头测试环境(落地：Tests/AI/AIPipelineTest.cs，34用例全绿——沿用现有Tests工程实为NUnit4非xunit，AppStudio的InternalsVisibleTo("Tests")与ProjectReference现成，未新建工程；看板/聊天UI不在无头范围)：
  - [x] 接缝就位：①BackgroundTaskRunner的currentAppProvider委托注入(测试钉常量appId，UI接DesignStore.ActiveAppId)；②白名单/依赖门控/删除守卫提取为TaskTransitions静态纯函数(AI/TaskTransitions.cs)，TaskKanBanView与测试共用同一判定；③LlmProviderRegistry.ChatClientFactory测试接缝注入桩IChatClient(L0全程无真LLM)+Store/SessionStore临时目录构造注入——完整DesignContext设计树fixture桩留待L1
  - [x] L0单元层(无LLM，34用例)：白名单矩阵18+依赖门控1+删除守卫5、JsonTaskStore持久化/过滤/事件/重启加载与Guid及ModelId往返2、TaskWorkflow状态机8(两步全Done/无效重试后成功/始终无效Failed/域外targetType拒绝/重试耗尽零LLM调用/异常→Recovery/Resume消费回答不计Attempt/取消轮不覆盖看板状态)；技能脚本幂等与建单环检测依赖真LLM与设计树，划入L1
  - [x] L1集成层(真LLM，落地Tests/AI/AILiveIntegrationTest.cs，NUnit以[Category("LLM")]隔离——默认CI经三闸门(APPBOX_AI_URL/MODEL环境变量未配置、本机PG5432不通、底座建立失败)自动Ignore，按需执行dotnet test Tests --filter "TestCategory=LLM"；凭据仅环境变量，严禁入库。六个用例覆盖验收场景：PM建卡/订单卡全链路(含规划质量断言：步骤秩非降+互引合批+域纪律+设计树实况)/待人工环(LLM未提问可降级Warn)/失败重试(步骤级失败标记+改设计重规划)/提供者绑定(不联网验证弃缓存重建语义)/中断恢复(进度第二条消息即取消、复跑步骤号≥2，未及中断降级放行)；断言只碰状态机与结构、不比对生成文本；有用例失败则保留temp现场。配套接缝：AIRuntime.InitializeForTests(不建不启Runner、持久化三件套由调用方指临目录、PM随接缝装配)；真机环境=MockDesignContext底座换真实DesignStore+宽容签出/暂存桩。跑前基建复查发现并修复ExpertAgentFactory绑定订阅缺失(仅有Dispose退订而无构造订阅)——改绑定即重建与SettingsPad即时切换自此真正生效
  - [ ] 可选探针：IChatClient记录装饰器(仅测试装配：model名/token用量/耗时/工具调用序列，供绑定断言与复盘)；录制-回放模式留作演进
- [x] Orchestrator编排规则补钉(源自L1用例5现场取证)：OrchestratorInstructions编排规则增「域内缺上游不得剔除」——域内步骤引用目标设计未提供且工作区查无时仍须入Plan，剔除说明仅限域外类型，缺口由执行步诊断失败(Failed)或执行专家ask_human(WaitingForHuman)留痕；堵「域外剔除机制被类推至域内步骤→任务假完成Done」的解释空档。真机效果验证属L1，按Tests红线仅用户明确要求时运行
- [x] DTO实体误判剔除修复(源自@6卡现场取证，2026-12-24)：根因——设计文档目标模型清单把DTO实体的「类型」列误写为「DTO」(规约：类型限四类，DTO(不映射)只是持久化归类标注)，编排专家按字面判域外、剔除出Plan并留痕「已剔除交人工」，服务步骤照痕ask_human挂起待人工；用户坚持DTO方案后PM按原错误格式恢复设计，并据上一轮留痕宣告「DTO不在v1自动编辑域、须人工创建、准备再挂起」——实为假边界：DTO即未绑定存储的EntityModel，模型类型属Entity(域内)，实体专家create_entity不携storeName即建(EntityRole明文「DTO实体(标注不映射)不绑定直接create_entity」)。三处补钉：①PM著述规范持久化归类条目增「DTO(不映射)实体类型列仍写实体，DTO只出现在归类列」；②OrchestratorInstructions编排规则增「DTO(不映射)即Entity——按Entity步骤入Plan，不得当域外剔除」；③PMTools.UpdateTaskDesign设计描述变更时置Plan=null作废旧Plan——TaskWorkflow仅在Plan空时规划，此前改设计后重派复用僵尸Plan(陈旧DesignPoints)，PM「重派会按新设计重规划」的承诺在实现上不成立，自此成立；工具Description同步说明。存量@6数据已同步修正(类型列DTO→实体、Plan清空；旧主编排会话task-6与旧步骤0会话task-6-s0归档/tmp——会话文件按task-{id}[-s{index}]确定性命名复用，不归档则新Plan的Entity步骤0将继承旧服务专家「DTO已剔除交人工」上下文，可能复现挂起)
- [x] 视图专家截图自检(两段落地)：①PixUI渲染路径共享态隔离——SKPaint._shared改[ThreadStatic]每线程共享画笔、PaintContext.Default静态移除改UIApplication.PaintContext每应用实例、AffectsByRelayout.Default静态移除改每InvalidQueue一份(LayoutUtils/ListViewTest两处单测改new实例)，主屏UI线程与无头后台线程并发渲染零共享可变状态；②AppStudio侧——csproj补PixUI.Platform.Headless引用、ViewAssemblyLoader自DesktopPreviewer.cs抽出为共用可回收ALC加载器(独立文件Designers/View/ViewAssemblyLoader.cs)、新增AI/ViewScreenshot.cs(无头截图助手+view-screenshot技能包take_screenshot脚本：ModelLookup定位→BuildViewPreview同源编译→HeadlessApplication离屏渲染至队列安静(上限8帧)→WebP→DataContent经run_skill_script结果原样保留、由ScreenshotRelayChatClient中转input_image；仅代码视图，Live视图留演进)，SkillMounts仅挂View专家(挂载矩阵测试SkillMounts_ViewScreenshot_MountedForViewOnly)，ViewRole增视觉自检纪律；截图全程在后台执行器线程完成、不编组UI线程
- [x] 截图中转静默漏检修复(源自任务6 View步会话取证，2026-12-24)：根因——object返回型工具结果(技能脚本run_skill_script为Task<object?>，须兼容错误字符串)经MAF以带$type标记的JsonElement传给IChatClient，ScreenshotRelayChatClient仅匹配DataContent实例模式而静默空转，截图从未以input_image送达、模型看不到图、自检退化为「工具返回了图片数据」；PixUI.Demo能验证通过是因其ScreenshotTool为强类型Task<DataContent>实例得保留。取证——用任务截图直探本地端点，/v1/responses与/v1/chat/completions均能让模型描述图像内容(排除服务端)；同版本MAF 1.28.0包双层探针(假服务器抓线)确认DataContent路径正常产出input_image、而MAF实际下发JsonElement。修复——relay增ExtractImageData兼办两形态(DataContent实例＋多态JsonElement的data URI解回DataContent)，探针复跑闭合、解决方案构建通过；需重启应用生效。PixUI.Demo同源副本现因强类型返回暂无事，工具签名若改object返回将踩同坑，建议同步
- [x] 视图自检拆分为两个一等AIFunction＋布局树增强(2026-12-24)：背景——中继静默漏检根因修复后评估发现AIFunctionFactory默认把object返回结果JSON序列化为JsonElement(技能路径无法在源头规避)，遂改挂View专家两个一等AIFunction：get_view_layout(无头渲染返回运行期布局树：每节点一行类型+DebugLabel+X/Y/W/H，bounds取布局完成后的Widget.LayoutBounds，遍历与嵌入式预览器ViewOutlinePad/WidgetTreeNode同款VisitChildren缝)与take_screenshot(原样返回DataContent，美化类需求或布局存疑时可选调用)；类基子类绕过工厂结果序列化、结果原样保留——中继只需匹配DataContent实例形态，JsonElement兼容分支随技能路径移除(DataContent为已知多态类型，会话序列化可往返)。自检纪律改为「先布局、可选截图」：一般自检仅get_view_layout(轻量、无图片传输)，亦消除反复截图传输的内存浪费。view-screenshot技能挂载及其挂载矩阵测试移除，ViewRole措辞更新；顺带移除csproj混入的Compile Remove=ViewScreenshot.cs(曾致新文件不参编)。
- [x] PM只读模型上下文工具落地(源自2026-12-24 PM测试现场：BugFix疑影响范围只能"按惯例"点名实体并请用户更正、视图绑定无从查证——此前PM工作区事实仅ListDataStores一项，提示词明文"模型事实以用户陈述为准"，可查证事实被反问用户)：新增两只读工具——①QueryAppModels(type?, nameFilter?)列当前应用模型清单(每行"类型 名称(ID)")，可按类型与名称部分匹配(大小写不敏感)过滤；②GetModelDetail(name, type?)按名定位(大小写敏感；查无返回相似名候选、跨类型重名以type消歧)：实体输出成员清单+持久化形态(DataStoreKind/存储名)+被引用来源，枚举输出枚举项，服务与代码视图输出源码(12000字符截断，DocOps.ReadAsync)、Live视图注明无源码；实体成员格式化自CommonModelSearchSkill.list_entity_fields抽为ModelLookup.FormatEntityMembers共用(输出不变)。系统提示词同步：工作区事实工具只读三项(ListDataStores/QueryAppModels/GetModelDetail)，增"模型事实先查证不反问"纪律——工具可查证的事实不得反问用户、不得凭惯例命名臆造，仅工作区查不到的事实(如界面布局问题的实际现象)才询问用户；PMTools两注释同步(七工具两写五读)。单测Tests/AI/PMToolsTest.cs(非LLM，4例：清单/过滤/实体详情/查无候选)全过，解决方案构建通过
- [x] ViewScreenshot.cs移入Tools目录(2026-12-24)：AI/Skills/ViewScreenshot.cs→AI/Tools/ViewScreenshot.cs——该文件承载无头截图/布局助手ViewScreenshot与两个一等AIFunction(ViewLayoutFunction=get_view_layout、ViewScreenshotFunction=take_screenshot)，view-screenshot技能包已随一等函数化移除，文件不再属技能库，移至Tools与PMTools同目录语义一致；命名空间仍AppBoxDesign.AI、csproj默认通配无需改动，代码与文档现态无路径引用(ExpertAgentFactory按类型名引用)，仅历史变更日志保留旧路径记载
- [x] 看板末列倒序(2026-12-24)：TaskKanBanView.ReloadAsync列内排序按列分化——末列(已完成/失败合并列)改UpdatedAt倒序(最近一次状态变更回写时刻即完成时刻)、最近完成的卡置顶免向下翻找，其余三列保持CreatedAt升序；「列与卡片」约定同步
- [x] 任务LLM日志二级查看(2026-12-24)：任务详情对话框footer加「LLM日志」按钮(位于删除/关闭之前，仅待人工/已完成/失败三态显示——其余状态无会话或会话不完整)→Overlay堆叠二级对话框(MarkdownEditor只读展示)呈现该卡编排主会话与Plan步骤会话的消息记录：新增TaskLlmLog(AI/)按执行序拼Markdown(编排会话→步骤N｜类型｜模型｜步骤态章头；用户/AI文本、思考blockquote、工具调用参数与工具结果代码块——内容含三反引号时fence扩为四反引号防提前闭合；单条参数/结果超2000字符截断标注，防write_doc整篇文档撑爆；无存档/空历史会话整章跳过；formatRefs归一裸应用ID)；SessionReplay.ParseHistory增includeToolResults开关(默认false，PM聊天回放行为不变)增析role=tool的functionResult为ReplayToolResult(聊天ApplyTo不消费)；会话经AIRuntime.Sessions→SessionStore.ReadHistory只读读取，存储不可用时头部注记；新增Tests/AI/SessionReplayTest.cs(非LLM，8例：默认跳过工具结果/include开关/reasoning·text·functionCall映射/按Plan顺序分章与无存档跳章/超长截断/formatRefs归一/空存档跳过/无存储兜底)
- [x] LLM网络超时放宽至10分钟(2026-12-25)：LlmProviderRegistry.GetChatClient构造OpenAIClientOptions时显式设NetworkTimeout=TimeSpan.FromMinutes(10)——System.ClientModel(OpenAI SDK管道)默认100秒对本地推理太紧：非流式RunAsync须在超时内完成整段响应，长生成/大上下文预填充易超时；且超时重试为原样重发同一请求(4次)，连续全超时即整步异常转入待人工(Recovery)、步内会话未落盘进度全失(源自任务10待人工事故分析：View步骤首轮4×100s全超时)。IChatClient按提供者名进程级缓存，重启应用生效；最坏单请求耗时相应变为4×10分钟(重试策略收敛另议)。解决方案构建通过
- [x] 专家Agent会话膨胀治理：会话压缩管线(2026-12-25)：新增ExpertCompaction(AI/Agents/)——ToolResultCompactionStrategy折叠在前(纳入消息数超24后把旧工具调用组折叠为[Tool Calls]摘要：去除整体写回的大头参数、保留工具名与结果记录，硬地板最近16组)+TruncationCompactionStrategy兜底(令牌超96000移除最旧非系统组，硬地板最近12组——SDK默认32对典型步骤会话过大而永不触发，显式收窄；provider建索引时tokenizer为null、令牌按ByteCount/4估算，预算为估算口径)。挂载方式为关键坑(L0实证+官方Agent_Step18示例同法)：必须走builder级chatClient.AsBuilder().UseAIContextProviders(...)包裹内层chat client、每次内层调用(工具循环每轮)前执行；agent级ChatClientAgentOptions.AIContextProviders每次RunAsync仅执行一次(FunctionInvokingChatClient的工具循环在其后内部驱动)，管不住单次运行内增长。ExpertAgentFactory.Build相应改经BuildAIAgent；技能提供者(AgentSkillsProvider)仍挂agent级——其工具经准备阶段进入chatOptions.Tools由FIC执行，与装饰器位置无关。压缩仅作用转发列表、不改写InMemoryChatHistoryProvider存档历史(任务LLM日志仍见全量过程)；CompactionProvider状态按会话存StateBag(PipelineCompactionStrategy键，messagegroups)，不干扰SessionReplay解析(L0钉住)。Compaction系API为[Experimental](AgentsAIExperiments)，MAAI001 pragma与LlmProviderRegistry同口径。新增Tests/AI/SessionCompactionTest.cs(非LLM，9例：管线组成与阈值钉死/ToolResult触发门+硬地板/Truncation预算门/端到端builder挂载工具循环内逐轮压缩/工厂挂载接缝/StateBag新条目回放兼容)全过；AIPipelineTest 43例回归过(Build改BuildAIAgent行为不变)；解决方案构建通过
- [x] PM聊天Agent会话压缩接入(2026-12-25)：ProjectManagerAgent.Build拆出internal BuildAgent(registry, tools)依赖注入接缝(不依赖AIRuntime静态面与DesignContext脚手架，L0可直接驱动)；客户端构建改经builder级chatClient.AsBuilder().UseAIContextProviders(ExpertCompaction.CreateProvider()).BuildAIAgent(options)——与ExpertAgentFactory同模式，避开agent级AIContextProviders每次RunAsync仅执行一次的坑；PM七工具(PMTools一等函数)挂ChatOptions.Tools经FunctionInvokingChatClient执行，与装饰器位置无关；INSTRUCTIONS每轮以系统消息重放、压缩永不截断；复用生产管线与阈值(ToolResult 24消息触发/16组地板+Truncation 96K令牌兜底/12组地板)——PM会话按应用隔离、每轮落盘、跨重启复用(pm-chat-{appId}，全场最长寿)，膨胀源(GetModelDetail 12K字符截断详情、QueryTasks/GetTask明细)正落ToolResult折叠靶面且压缩不触碰用户/助手文本(聊天内容零损失)；压缩状态随会话落盘(messagegroups)，旧归档无此条目恢复时fresh初始化(向后兼容)，SessionReplay(历史回放)不受干扰；「组装与会话」节构建路径已同步。Tests/AI/SessionCompactionTest.cs新增L0(PmAgent_BuilderWiring_ToolLoopCompactsAtProductionThreshold：BuildAgent+PmProbe探针工具脚本化18工具轮——工具每轮照常执行、末轮转发列表最旧两组工具调用组折叠为摘要且最新结果保留、19次调用数钉死；CapturingChatClient泛化toolTurns/doneText参数)10例全过；AIPipelineTest 43例回归过；解决方案构建通过
- [x] 自定义DeltaChatHistoryProvider治愈归档丢用户消息(2026-12-25)：根因核实(源码逐行+L0确定性复现+s3现场印证)：builder级CompactionProvider增量路径对压缩索引内全部消息就地盖ChatHistory来源标记(无法区分存量历史与当轮新输入)，官方InMemoryChatHistoryProvider默认持久化过滤器运行末排除ChatHistory归属消息——凡≥2次LLM调用(工具循环)的运行，用户输入消息必失于内存态与存档(s3历史49条=assistant25+tool24无user，压缩状态User组保有提示词——压缩侧可见、归档侧缺失)。上游核查(2026-12-25)：同根因issue microsoft/agent-framework#6972、#8441均open(官方triage高置信复现、已指派)，修复PR #8461(入索引前克隆消息)停滞3个月待维护者审阅(CI 6过/3取消、作者跟进无回应)；最新NuGet 1.29.0与main(2026-12-21树)均未修复(CompactionProvider.cs最后改动9-29与本案无关)。治愈：新增DeltaChatHistoryProvider(AI/Agents/)以「引用成员差量」取代「归属过滤」——覆写InvokingCoreAsync跳过基类WithAgentRequestMessageSource克隆+盖戳投影(历史消息保持state实例；引用同一性经LoadChatHistoryAsync→AIContextProvider合并(input,null)=>input→运行末通知全程不断；已验证AgentSkillsProvider仅注入Instructions/Tools不碰Messages)，基构造注入no-op请求过滤器，StoreChatHistoryAsync持久化「state中尚不存在的请求消息」(ReferenceEqualityComparer显式——同文本多次合法输入均保留)+全部响应消息；压缩盖戳与其无关、失败运行跳过(基类行为)继承。存档兼容：State复用InMemoryChatHistoryProvider.State、状态键显式=「InMemoryChatHistoryProvider」、官方Serialize/DeserializeSessionAsync——既有档案原样读入，SessionStore.TryGetMessagesArray键名无关，SessionReplay零改动。接线：ExpertAgentFactory.Build与ProjectManagerAgent.BuildAgent的options.ChatHistoryProvider各+1行；压缩管线与builder级挂载不变(PM保留压缩、无需回退)。机制核实：策略折叠不变异共享实例(原组IsExcluded+InsertGroup新摘要组)；CompactionProvider「摘要盖戳ChatHistory」块只影响索引内新摘要、不达运行末通知清单。残余风险：绕过历史盖戳——AppBox组件面内无归属消费者(源码全grep核实)，上游若新增消费者升级时需重评；上游修复(#8461发布)后差量与盖戳正交、行为依旧正确，届时再评估是否回归官方默认提供者(异常表征例变红=翻转信号)。Tests/AI/SessionCompactionTest.cs新增5例L0(压缩下用户消息落盘+压缩状态User组共存/两轮同文本不重复+条目数钉死/官方旧档续跑不重复+状态键契约/重启重载不重复/专家与PM接线断言)17例全过；异常表征例注释更新为根因已核实(断言保留作上游修复翻转信号)；AIPipelineTest 43例回归过；解决方案构建通过、改动文件零告警
- [ ] 演进项(项目主管)：报表与工作流模型支持(对应专家+workflow/report技能包，含节点图编辑)、MAF函数审批门(run_skill_script按脚本写审批，只读包已自动放行)、技能包扩展(Permission专项包、实体索引操作、脚本沙箱隔离)、任务状态变化主动推送聊天(ITaskStore.Changed→系统消息)、看板多选批量派工(仍人工发起)、卡内步骤扇出并行(命中Workflows切换触发条件)、看板增强(卡片在线编辑/排序持久化/筛选UI/依赖图可视化)、PM绑定只读模型上下文工具(已全部落地：ListDataStores+QueryAppModels模型清单+GetModelDetail模型详情)。
