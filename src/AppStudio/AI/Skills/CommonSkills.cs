using System.ComponentModel;
using System.Text;
using AppBoxCore;
using Microsoft.Agents.AI;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AppBoxDesign.AI;

/// <summary>模型解析与签出的共享小工具(技能脚本内部复用)</summary>
internal static class ModelLookup
{
    public static ModelRootNode GetRoot(DesignContext ctx, int appId, ModelType type) =>
        ctx.DesignTree.FindModelRootNode(appId, type) ?? throw new Exception($"找不到应用{appId}的{type}模型根节点");

    public static ModelNode? Find(DesignContext ctx, int appId, ModelType type, string name) =>
        GetRoot(ctx, appId, type).GetAllModelNodes()
            .FirstOrDefault(n => string.Equals(n.Model.Name, name, StringComparison.Ordinal));

    public static async ValueTask<ModelNode> EnsureCheckedOut(DesignContext ctx, int appId, ModelType type, string name)
    {
        var node = Find(ctx, appId, type, name) ?? throw new Exception($"模型不存在: {type}.{name}");
        if (!node.IsCheckoutByMe && !await node.CheckoutAsync())
            throw new Exception($"签出失败: {type}.{name}");
        return node;
    }

    /// <summary>扫描应用内实体元数据对该模型的引用(EntityRef/EntitySet)</summary>
    public static List<string> FindReferencers(DesignContext ctx, int appId, ModelId target)
    {
        var result = new List<string>();
        var targetLong = (long)target;
        foreach (var node in GetRoot(ctx, appId, ModelType.Entity).GetAllModelNodes())
        {
            var model = (EntityModel)node.Model;
            if (model.Id == target)
                continue;
            foreach (var m in model.Members)
            {
                switch (m)
                {
                    case EntityRefMember rm when rm.RefModelIds.Contains(targetLong):
                        result.Add($"{model.Name}.{m.Name}(EntityRef)");
                        break;
                    case EntitySetMember sm when sm.RefModelId == targetLong:
                        result.Add($"{model.Name}.{m.Name}(EntitySet)");
                        break;
                }
            }
        }

        return result;
    }

    /// <summary>实体成员清单(每行一个：字段含类型/PK/可空标记、引用、子集；枚举/引用/子集目标解析为实体与枚举名)</summary>
    public static string FormatEntityMembers(DesignContext ctx, int appId, EntityModel model)
    {
        if (model.Members.Count == 0)
            return "(no members)";
        var entityNames = GetRoot(ctx, appId, ModelType.Entity).GetAllModelNodes()
            .ToDictionary(n => (long)n.Model.Id, n => n.Model.Name);
        var enumNames = GetRoot(ctx, appId, ModelType.Enum).GetAllModelNodes()
            .ToDictionary(n => (long)n.Model.Id, n => n.Model.Name);
        var sb = new StringBuilder();
        foreach (var m in model.Members)
        {
            switch (m)
            {
                case EntityFieldMember f:
                    var typeName = f.FieldType.ToString();
                    if (f.FieldType == EntityFieldType.Enum && f.EnumModelId is { } enumId &&
                        enumNames.TryGetValue((long)enumId, out var enumName))
                        typeName += "(" + enumName + ")";
                    sb.AppendLine($"{f.Name}: {typeName}{(f.AllowNull ? "?" : "")}{(f.IsPrimaryKey ? " PK" : "")}");
                    break;
                case EntityRefMember r:
                    sb.AppendLine($"{r.Name}: ref {DescribeRefs(r.RefModelIds, entityNames)}");
                    break;
                case EntitySetMember s:
                    sb.AppendLine($"{s.Name}: set of {DescribeRefs([s.RefModelId], entityNames)}");
                    break;
                default:
                    sb.AppendLine($"{m.Name}: {m.Type}");
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>实体引用id列表→名称列表(解析不到兜底裸id)</summary>
    public static string DescribeRefs(IEnumerable<long> ids, Dictionary<long, string> names) =>
        string.Join(",", ids.Select(id => names.TryGetValue(id, out var n) ? n : id.ToString()));
}

/// <summary>代码文档语义扫描(CommonModelSearch查询脚本与ServiceModelOps.list_methods共用)：
/// Roslyn解析C#风格伪代码提取方法签名；解析器容忍语法错误(有错仍成树)</summary>
internal static class DocSyntax
{
    /// <summary>语法树入口：从已解析的语法根提取全部方法的完整声明签名(修饰符+返回类型+方法名+参数列表，多行压单行)，每行一个</summary>
    public static string MethodSignatures(SyntaxNode root)
    {
        var sigs = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Select(SignatureOf)
            .ToList();
        return sigs.Count == 0 ? "(no methods)" : string.Join(Environment.NewLine, sigs);
    }

    /// <summary>文本入口：先解析再扫描(单测与纯文本场景用)</summary>
    public static string MethodSignatures(string code) =>
        MethodSignatures(CSharpSyntaxTree.ParseText(code).GetCompilationUnitRoot());

    private static string SignatureOf(MethodDeclarationSyntax m)
    {
        var parameters = string.Join(", ", m.ParameterList.Parameters.Select(p => Flatten(p.ToString())));
        var sig = string.Join(" ", new[]
        {
            string.Join(" ", m.Modifiers.Select(t => t.Text)),
            m.ReturnType.ToString(),
            m.Identifier.Text + "(" + parameters + ")",
        });
        return Flatten(sig) + ";";
    }

    /// <summary>换行与缩进压为单空格(多行返回类型/参数列表)</summary>
    private static string Flatten(string s) =>
        string.Join(" ", s.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0));
}

/// <summary>模型定位与引用面查询(只读)：find_model/list_models/find_referenced_by/list_service_methods/list_entity_fields</summary>
internal sealed class CommonModelSearchSkill(DesignContext ctx)
    : AgentClassSkill<CommonModelSearchSkill>(SkillArguments.Lenient)
{
    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("common-model-search",
            "AppBox模型定位与引用查询：find_model查存在性、list_models列同类模型、find_referenced_by查实体引用来源、list_service_methods查服务方法签名、list_entity_fields查实体成员。Use when locating models or judging impact scope.");

    protected override string Instructions =>
        "写任何模型前先find_model判存在(新建还是修改的分水岭)；评估改动影响面用find_referenced_by；" +
        "modelType取Entity/Service/View/Workflow/Enum/Permission/Report/DataStore，模型名为应用内唯一名，大小写敏感；" +
        "引用服务方法或实体字段前必先经list_service_methods/list_entity_fields核对真实签名——勿凭记忆或常见命名臆造。";

    [AgentSkillScript("find_model")]
    public string FindModel([Description("应用ID")] int appId,
        [Description("模型类型")] string modelType,
        [Description("模型名")] string modelName)
    {
        if (!Enum.TryParse<ModelType>(modelType, true, out var type))
            return "ERROR: unknown modelType " + modelType;
        var node = ModelLookup.Find(ctx, appId, type, modelName);
        return node is null ? "NOT_FOUND" : $"FOUND modelId={node.Model.Id} state={node.Model.PersistentState}";
    }

    [AgentSkillScript("list_models")]
    public string ListModels([Description("应用ID")] int appId, [Description("模型类型")] string modelType)
    {
        if (!Enum.TryParse<ModelType>(modelType, true, out var type))
            return "ERROR: unknown modelType " + modelType;
        var nodes = ModelLookup.GetRoot(ctx, appId, type).GetAllModelNodes().ToList();
        if (nodes.Count == 0)
            return "(none)";
        var sb = new StringBuilder();
        foreach (var n in nodes)
            sb.AppendLine($"{n.Model.Name} | id={n.Model.Id} | {n.Model.PersistentState}");
        return sb.ToString();
    }

    [AgentSkillScript("find_referenced_by")]
    public string FindReferencedBy([Description("应用ID")] int appId,
        [Description("被查询的目标实体模型名")] string entityName)
    {
        var node = ModelLookup.Find(ctx, appId, ModelType.Entity, entityName);
        if (node is null)
            return "NOT_FOUND entity " + entityName;
        var refs = ModelLookup.FindReferencers(ctx, appId, node.Model.Id);
        return refs.Count == 0 ? "(no references)" : string.Join(Environment.NewLine, refs);
    }

    [AgentSkillScript("list_service_methods")]
    public async Task<string> ListServiceMethods([Description("应用ID")] int appId,
        [Description("服务名")] string serviceName)
    {
        var node = ModelLookup.Find(ctx, appId, ModelType.Service, serviceName);
        if (node is null)
            return "NOT_FOUND service " + serviceName;
        try
        {
            var root = await DocOps.SyntaxRootAsync(ctx, node);
            return DocSyntax.MethodSignatures(root);
        }
        catch (Exception ex)
        {
            return "DOC_MISSING service " + serviceName + ": " + ex.Message +
                   "(半成品/损坏记录：请先修复代码文档，再重试本查询)";
        }
    }

    [AgentSkillScript("list_entity_fields")]
    public string ListEntityFields([Description("应用ID")] int appId,
        [Description("实体名")] string entityName)
    {
        var node = ModelLookup.Find(ctx, appId, ModelType.Entity, entityName);
        if (node is null)
            return "NOT_FOUND entity " + entityName;
        var model = (EntityModel)node.Model;
        return ModelLookup.FormatEntityMembers(ctx, appId, model);
    }
}

/// <summary>Roslyn诊断批校验(只读)：get_model_problems——校验闭环的唯一入口</summary>
internal sealed class CommonProblemsSkill(DesignContext ctx)
    : AgentClassSkill<CommonProblemsSkill>(SkillArguments.Lenient)
{
    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("common-problems",
            "对指定模型批量执行语义诊断：get_model_problems(appId,modelType,modelNames)。Use when verifying written models.");

    protected override string Instructions =>
        "每步的全部目标模型写完(同批含互引实体全部写完)后必须整批校验一次；返回逐行 严重度|消息|位置，NO_ERRORS为通过；" +
        "对返回的错误逐一修复后再次整批校验，禁止只校验改动过的部分模型而跳过互引伙伴。";

    [AgentSkillScript("get_model_problems")]
    public async Task<string> GetModelProblems([Description("应用ID")] int appId,
        [Description("模型类型")] string modelType,
        [Description("模型名列表，逗号或分号分隔")] string modelNames)
    {
        if (!Enum.TryParse<ModelType>(modelType, true, out var type))
            return "ERROR: unknown modelType " + modelType;
        var sb = new StringBuilder();
        foreach (var name in modelNames.Split(new string[] { ",", ";", " " },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var node = ModelLookup.Find(ctx, appId, type, name);
            if (node is null)
            {
                sb.AppendLine($"{name}: MODEL_NOT_FOUND");
                continue;
            }

            var problems = await GetProblems.Execute(ctx, node);
            if (problems.Count == 0)
            {
                sb.AppendLine($"{name}: NO_ERRORS");
                continue;
            }

            foreach (var p in problems)
                sb.AppendLine($"{name}: {(p.IsError ? "ERROR" : "WARN")} {p.Message} @ {p.Position}");
        }

        return sb.ToString();
    }
}

/// <summary>工作区与设计树概览(只读)：design_tree_overview/list_pending_changes/list_data_stores</summary>
internal sealed class CommonWorkspaceSkill(DesignContext ctx)
    : AgentClassSkill<CommonWorkspaceSkill>(SkillArguments.Lenient)
{
    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("common-workspace",
            "设计工作区概览：design_tree_overview按类型列应用内模型清单、list_data_stores列可用数据存储、list_pending_changes查看未保存变更集。Use when surveying app structure, data stores or pending changes.");

    protected override string Instructions =>
        "开始规划或收尾复核时可查全貌；list_pending_changes反映本会话已写入但尚未签入的模型(技能脚本写入即刻进暂存区，用户负责最终保存/签入)；list_data_stores列全局数据存储(名称|类型|缺省标记)——实体映射数据库的备选项须来自该清单。";

    [AgentSkillScript("design_tree_overview")]
    public string DesignTreeOverview([Description("应用ID")] int appId)
    {
        var sb = new StringBuilder();
        foreach (var type in new[]
                 {
                     ModelType.Entity, ModelType.Service, ModelType.View,
                     ModelType.Workflow, ModelType.Enum, ModelType.Permission, ModelType.Report
                 })
        {
            var nodes = ModelLookup.GetRoot(ctx, appId, type).GetAllModelNodes().Select(n => n.Model.Name).ToList();
            sb.AppendLine($"{type}: {(nodes.Count == 0 ? "(none)" : string.Join(", ", nodes))}");
        }

        return sb.ToString();
    }

    [AgentSkillScript("list_pending_changes")]
    public string ListPendingChanges()
    {
        var changes = ctx.GetChanges();
        if (changes.Count == 0)
            return "(none)";
        var sb = new StringBuilder();
        foreach (var c in changes)
            sb.AppendLine($"{c.ChangeType} | {c.DisplayType} | {c.DisplayName}");
        return sb.ToString();
    }

    [AgentSkillScript("list_data_stores")]
    public string ListDataStores()
    {
        var nodes = ctx.DesignTree.GetAllDataStoreNodes();
        if (nodes.Count == 0)
            return "(none)";
        return string.Join(Environment.NewLine, nodes.Select(n =>
            $"{n.Model.Name} | {n.Model.Kind}" +
            (n.Model.Kind == DataStoreKind.Sql && n.Model.Name == "Default" ? " | 缺省" : "")));
    }
}

/// <summary>人工问答：ask_human登记暂停请求(经AgentRunGates)，任务本轮结束后进入待人工</summary>
internal sealed class AskHumanSkill : AgentClassSkill<AskHumanSkill>
{
    public AskHumanSkill() : base(SkillArguments.Lenient) { }

    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("ask-human",
            "需要人类用户决策或补充信息时调用ask_human登记暂停请求，任务将进入待人工(WaitingForHuman)。Use only when blocked on a decision that requires the human.");

    protected override string Instructions =>
        "仅在缺少人类决策时提问一次：语义歧义、破坏性确认、缺少外部信息；问题文本须自带背景与备选项，让人在看板卡片上一次读懂。" +
        "调用后立即用一句话复述该问题并结束本轮输出；严禁连续提问，严禁用臆测代替提问。";

    [AgentSkillScript("ask_human")]
    public string AskHuman([Description("要请人工回答的问题，含背景与备选选项")] string question)
    {
        AgentRunGates.ReportPause(WaitReason.Choice, question);
        return "PAUSED: 暂停请求已登记，本步骤将在本轮结束后进入待人工等待回答。请复述该问题并结束本轮。";
    }
}