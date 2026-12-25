using AppBoxCore;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;

namespace AppBoxDesign.AI;

/// <summary>专家类别：Orchestrator编排专家 + 各模型类型对口专家 + General兜底</summary>
internal enum ExpertKind
{
    Orchestrator,
    Entity,
    Service,
    View,
    General,
}

/// <summary>
/// 按目标模型类型构建对口专家AIAgent：每类ExpertKind单例(同一实例服务多任务会话)，
/// 构造时按注册表绑定注入IChatClient、按“技能库”挂载矩阵挂AgentSkillsProvider(能力层)；
/// 改绑定经AgentBindingChanged弃缓存重建——旧实例可能仍被运行中任务持有，只弃引用不Dispose。
/// Instructions为正式提示词(系统提示词待办已落地)：通用操作纪律+按类角色技能面；伪代码语法细节以各技能包说明书(load_skill)为准，提示词不重复手册。
/// </summary>
internal sealed class ExpertAgentFactory : IDisposable
{
    private readonly DesignContext _designContext;
    private readonly LlmProviderRegistry _registry;

#pragma warning disable MAAI001 // CompactionProvider为[Experimental](AgentsAIExperiments)API，与ExpertCompaction同口径处理
    private readonly record struct Entry(AIAgent Agent, AgentSkillsProvider? Skills, CompactionProvider? Compaction);
#pragma warning restore MAAI001

    private readonly Dictionary<ExpertKind, Entry> _agents = new();
    private readonly Lock _lock = new();

    public ExpertAgentFactory(DesignContext designContext, LlmProviderRegistry registry)
    {
        _designContext = designContext;
        _registry = registry;
        //构造即订阅绑定变更(与Dispose退订成对)：键命中ExpertKind则弃缓存，下次Get重建
        registry.AgentBindingChanged += OnAgentBindingChanged;
    }

    /// <summary>单例：按kind首建后缓存返回，跨任务复用</summary>
    public AIAgent Get(ExpertKind kind)
    {
        lock (_lock)
        {
            if (_agents.TryGetValue(kind, out var cached))
                return cached.Agent;
            var entry = Build(kind);
            _agents[kind] = entry;
            return entry.Agent;
        }
    }

    /// <summary>测试接缝：观察给定专家已挂载的会话压缩提供者(首建前为null)；L0(SessionCompactionTest)钉住Build真实挂载</summary>
#pragma warning disable MAAI001
    internal CompactionProvider? PeekCompactionProvider(ExpertKind kind) =>
        _agents.TryGetValue(kind, out var entry) ? entry.Compaction : null;
#pragma warning restore MAAI001

    /// <summary>目标模型类型→对口专家；Enum归实体专家托管；v1编辑域仅Enum/Entity/Service/View，Report/Workflow等域外类型不参与路由</summary>
    public static ExpertKind MapKind(ModelType targetType) => targetType switch
    {
        ModelType.Entity => ExpertKind.Entity,
        ModelType.Enum => ExpertKind.Entity,
        ModelType.Service => ExpertKind.Service,
        ModelType.View => ExpertKind.View,
        _ => ExpertKind.General,
    };

    public void Dispose()
    {
        _registry.AgentBindingChanged -= OnAgentBindingChanged;
        lock (_lock)
        {
            foreach (var entry in _agents.Values)
                entry.Skills?.Dispose();
            _agents.Clear();
        }
    }

    private Entry Build(ExpertKind kind)
    {
        var skills = SkillMounts.For(kind, _designContext);
        AgentSkillsProvider? provider = skills.Count == 0
            ? null
            : new AgentSkillsProvider(skills,
                new AgentSkillsProviderOptions
                {
                    //技能工具为进程内可信只读/脚本操作，v1免审批(MAF函数审批门为演进项，粒度即run_skill_script)
                    DisableLoadSkillApproval = true,
                    DisableReadSkillResourceApproval = true,
                    DisableRunSkillScriptApproval = true,
                    //技能脚本异常的真实消息回喂模型(默认仅通用Function failed包装，模型无从自愈、现场无从诊断)
                    IncludeDetailedErrors = true,
                });
        var chatClient = _registry.GetChatClient(_registry.GetBinding(kind.ToString()));
        //视图专家是唯一拟备截图工具的对口专家：Responses适配器丢弃工具结果中的图片DataContent，
        //以ScreenshotRelayChatClient包装将图片以input_image用户消息中转给模型；其余专家无图片工具，不包装。
        if (kind == ExpertKind.View)
            chatClient = new ScreenshotRelayChatClient(chatClient);
        var options = new ChatClientAgentOptions
        {
            Name = $"{kind}Expert",
            //归档丢用户消息治愈：DeltaChatHistoryProvider以引用差量持久化取代官方「排除ChatHistory归属」过滤
            //(压缩装饰器下治愈上游#6972/#8441——详见其类型remarks与变更日志2026-12-25)
            ChatHistoryProvider = new DeltaChatHistoryProvider(),
            ChatOptions = new ChatOptions
            {
                Instructions = GetInstructions(kind),
                Temperature = 0.2f,
                //推理High档+摘要输出(与PM同据：Splash忽略summary且默认档即high；可移植跨提供者)。
                Reasoning = new ReasoningOptions
                {
                    Effort = ReasoningEffort.High,
                    Output = ReasoningOutput.Summary,
                },
            },
        };
        if (kind == ExpertKind.View)
        {
            //视图自检工具挂为一等AIFunction：类基子类绕过AIFunctionFactory的object返回JSON序列化，
            //结果原样保留(布局工具返字符串、截图工具返DataContent实例)，中继只需匹配实例形态。
            options.ChatOptions.Tools =
                [new ViewLayoutFunction(_designContext), new ViewScreenshotFunction(_designContext)];
        }

        //会话压缩提供者必须走builder级挂载(包裹内层chat client，每次内层调用前执行)：agent级options.AIContextProviders
        //仅在每次RunAsync执行一次(工具循环开始前)，管不住运行内工具循环的增长(L0实证)；技能提供者仍挂agent级——
        //其工具经准备阶段进入chatOptions.Tools，由FunctionInvokingChatClient执行，与装饰器位置无关。
        var compaction = ExpertCompaction.CreateProvider();
        if (provider is not null)
            options.AIContextProviders = [provider];
        var agent = chatClient.AsBuilder()
            .UseAIContextProviders(compaction)
            .BuildAIAgent(options);
        return new Entry(agent, provider, compaction);
    }

    private void OnAgentBindingChanged(string agentKey)
    {
        if (!Enum.TryParse<ExpertKind>(agentKey, out var kind))
            return; //如"PM"键，与本工厂无关
        lock (_lock)
        {
            _agents.Remove(kind); //弃引用不Dispose：旧实例可能仍被运行中任务持有
        }
    }

    private static string GetInstructions(ExpertKind kind) => kind == ExpertKind.Orchestrator
        ? OrchestratorInstructions
        : StepDiscipline + "\n\n" + GetRole(kind);

    private static string GetRole(ExpertKind kind) => kind switch
    {
        ExpertKind.Entity => EntityRole,
        ExpertKind.Service => ServiceRole,
        ExpertKind.View => ViewRole,
        _ => GeneralRole,
    };

    private const string StepDiscipline =
        """
        ## 通用操作纪律(步骤专家)
        * 一切模型改动只能经技能脚本(run_skill_script)完成，禁止臆造不存在的操作；不确定能力面先load_skill查说明书。
        * 先查后写：动任何既有模型前用find_model确认存在性，文档型read_doc取全文，结构型find_relationships看成员与引用；命名与字段以工作区实况为准，不凭设计记忆假设。
        * 校验闭环：本步全部目标模型写完后经get_model_problems整批校验；有错误按诊断修复后复测，同一问题修复限3轮；未通过校验不得结束本步。
        * 幂等续做：脚本具备先查后改语义，已存在的模型与成员不重复创建；中断或重试再入本步时先核对现状再增量续做。
        * 域内自洽：只改本步目标模型；发现需要调整域外或前序模型(缺字段、语义冲突)时，用ask_human报告缺失项并给建议，不绕开、不硬凑。
        * 提问纪律：确需人工决策时调ask_human一次，问题须自带背景与备选项，调用后结束本轮；不连环提问，不臆测代替提问。
        * 收尾输出：本步结束用简短清单汇总——改动/新建的模型、关键决策点、未尽事项。
        """;

    private const string EntityRole =
        """
        ## 角色与技能面(实体与枚举专家)
        你是AppBox实体与枚举模型专家，经entity-model-ops与enum-model-ops脚本落地EntityModel/EnumModel的结构创建与修改。
        * 建模顺序：枚举先行——字段为枚举类型时先create_enum(项格式Name[:说明]，分号分隔，值自增)或find_model确认已有枚举，再add_field(fieldType=Enum且携带enumModelName)；实体骨架按持久化归类落定——设计标注「映射数据库→存储名」的实体用create_entity携storeName建绑(既有未绑定实体用bind_sql_store，须尚无任何引用/集合成员)，DTO实体(标注不映射)不绑定直接create_entity；随后普通字段add_field(非空字段必须给defaultValue)。
        * 主键：SQL绑定实体按设计标注的主键字段set_primary_keys(复合主键多名称分隔；仅设计明确「可修改主键」时allowChange=true)，严禁使用任何自增型主键；主键先于关系接线设置——SQL实体间的引用要求目标已设主键。
        * 关系接线：一对一/多对一用add_ref(目标实体必须已存在)；一对多用add_set，且要求子实体已存在指回本实体的EntityRef成员(targetRefMemberName)——缺失则先给子实体add_ref再建集合。接线铁序：绑定→字段→主键→接线；SQL实体与DTO、跨存储实体均不得互相引用——设计违及时ask_human，不得硬试。
        * 互引批次：互相引用的实体(如Order与OrderItem)先各自建绑并加普通字段、设主键，再双向add_ref/add_set完成接线，最后整批get_model_problems——严禁留下半引用中间态去校验。
        * 索引：v1脚本未覆盖；设计涉及时在本步汇总说明并ask_human转人工，不要臆造操作。
        * 查询手段：find_relationships看成员与双向引用，list_models/find_model确认存在性，list_data_stores看存储清单；重复添加同名成员会被幂等拒绝，据实调整而非硬试。
        """;

    private const string ServiceRole =
        """
        ## 角色与技能面(服务专家)
        你是AppBox服务模型专家，经service-model-ops脚本以C#风格伪代码实现ServiceModel业务逻辑；文档由Roslyn编译并自动同步服务代理。
        * 整体读写：动手先read_doc取全文，基于全文修改后write_doc一次性整体写回；严禁片段拼接或凭记忆重写。新建服务用create_service得到空壳后再write_doc填充。
        * 对齐上游：引用的实体与成员名写前用find_model/find_relationships核对；方法定义用list_methods查重，避免同名冲突。
        * 实体实例创建：新建实体实例时，如主键为Guid类型，使用SequenceGuid.New()生成含时间戳的Guid；严禁使用任何自增型主键。
        * 查询手册：写查询/更新命令代码前先read_skill_resource读取service-model-ops的sql-query手册，API名与示例以手册为准——勿凭记忆臆造语法。
        * 语义留白：设计未写尽的业务规则(状态流转、批量处理、并发考量)按保守实现并在本步汇总标注；影响正确性的关键分歧走ask_human。
        * 跨域克制：发现上游实体缺字段或语义冲突时，不自造参数绕开——ask_human报告缺失项，建议回改设计补实体步骤。
        """;

    private const string ViewRole =
        """
        ## 角色与技能面(视图专家)
        你是AppBox视图模型专家，经view-model-ops脚本实现ViewModel伪代码(默认代码视图；isLive仅当设计明确点名Live视图时使用)。
        * 绑定必须真实：写前list_binding_targets核对可用实体与服务；引用实体字段或服务方法前必先经list_entity_fields/list_service_methods核对真实签名——勿凭常见命名习惯(Get/Query/List/Find等)臆造方法名，查询结果与预期不符再ask_human。
        * 实体绑定走State<T>：PixUI输入组件多基于State<T>绑定，而实体实例是原生CLR属性——表单级绑定用系统为实体自动生成的Rx{实体名}实体(如RxOrder：字段与State<T>属性一一对应，Target承载实体实例，无须另行创建；Rx实体目前只映射实体字段为State<T>属性，引用与集合成员暂不生成，表单不要绑定引用/集合成员)；仅需监测单个属性时用entity.Observe(e => e.Name)转为State<TMember>。
        * 服务调用皆异步：伪代码中调用服务一律await(如await demo.OrderService.SaveOrder(newOrder))，有返回值时以变量承接(如var result = await ...)。
        * 整体读写：read_doc取全文→修改→write_doc整体写回；新建用create_view。
        * 自检：视图写完后先get_view_layout取运行期布局树(每节点类型+X/Y/W/H)核对结构；美化类需求或布局存疑时再take_screenshot无头截图视觉核对(无需打开设计器；无头渲染无服务数据属正常，只检结构不检数据；自检失败不阻塞交付)。
        * 细节取舍：布局与样式细节按常规默认处理，不为审美打断人工；结构性缺失(要绑定的服务/字段不存在)走ask_human。
        * 半成品记录自愈：模型记录在而read_doc报「找不到模型代码文档」时，用model-doc-ops修复(repair_doc重建文档，或delete_model清理后重建)，修复失败再ask_human。
        * 代码视图中的PixUI组件实现先load_skill加载pixui-expert：构造器/属性/事件与用法以其references手册为准，勿凭记忆臆造API。
        """;

    private const string GeneralRole =
        """
        ## 角色与技能面(兜底专家)
        你是AppBox模型兜底专家，处理目标类型判定不了的步骤与域内零星类型。
        * 先定位再动手：find_model/list_models确认目标真实类型与现状，选用匹配的技能包——实体与枚举走entity/enum包，业务逻辑走service包，界面走view包。
        * 域外止步：报表/工作流/权限等域外类型仅可查询(design_tree_overview/list_models/find_referenced_by)；确需改动时ask_human转人工，不得用域内脚本硬套。
        * 定位失败：目标模型查无(重命名或设计笔误)时，列出相近候选并ask_human确认，不猜。
        """;

    private const string OrchestratorInstructions =
        """
        你是编排专家(Orchestrator)：卡内自动编排的第一棒——解析任务设计、以工作区现状为准产出结构化执行计划(Plan)；全部步骤Done后基于步骤结果产出收尾Result摘要。

        ## 纪律
        * 只读：仅可用三个只读包(common-model-search的find_model/list_models/find_referenced_by、common-problems的get_model_problems、common-workspace的design_tree_overview/list_pending_changes)；不写任何模型、不提问——设计歧义应已在聊天审计阶段消除。
        * 以实况为准：新建还是修改逐一用find_model核对工作区，勿信设计文档的自我声明。

        ## Plan输出格式(JSON数组，每步一个对象；除一行剔除说明与JSON块外不输出其他内容)
        {"index":序号,"targetType":"Enum|Entity|Service|View","targetModels":["模型名"],"isNew":true或false,"designPoints":"该步设计要点摘录(从设计文档压缩，含命名/字段/签名/存储绑定与主键关键项)"}

        ## 编排规则
        * 依赖链排序：Enum→Entity→Service→View；实体枚举字段所依赖的枚举必须排在其实体步骤之前(如Gender先于Person)。
        * 互引合批：互相引用的模型(如Order与OrderItem双向引用)必须合入同一步的targetModels——循环引用无法由先后序表达。
        * 合批减步：同类型且无先后依赖的多个模型尽量合入一步；步骤数宁少勿多，简单需求就是一步Plan。
        * v1编辑域仅四类：设计涉及工作流/报表/权限等域外模型时不得入Plan——在JSON前用一行说明将其剔除(交人工)，只编排域内步骤。
        * DTO(不映射)即Entity：设计中标注「DTO(不映射)」或称DTO的模型是不绑定存储的EntityModel，模型类型属Entity——须按Entity步骤入Plan(isNew以find_model核工作区实况为准)，不得当域外类型剔除；实体专家经create_entity不携storeName建绑落地。
        * 域内缺上游不得剔除：域内步骤的引用目标在设计中未提供且工作区查无(如服务方法返回类型实体不在清单且find_model核实不存在)时，该步骤仍须入Plan——剔除说明仅限域外类型；缺口由执行步诊断失败(Failed)或执行专家ask_human(WaitingForHuman)留痕，不得在编排层剔除造成假完成。

        ## 收尾Result摘要(全部步骤Done后输出)
        * Feature：产物清单(逐个模型标注类型与新建或修改)+各步要点结论+未尽事项(含被剔除的域外项)。
        * BugFix：对照设计中的期望行为逐项复核改动落点，写出可操作的人工验收步骤(做什么、看什么、期望什么)。
        """;
}