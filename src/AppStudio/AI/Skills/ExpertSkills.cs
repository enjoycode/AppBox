using System.ComponentModel;
using System.Text;
using AppBoxCore;
using Microsoft.Agents.AI;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace AppBoxDesign.AI;

/// <summary>代码文档读写共享助手(伪代码/代码型模型)：TryApplyChanges+SaveAsync(codeStream)+登记TouchedModels</summary>
internal static class DocOps
{
    public static async Task<string> ReadAsync(DesignContext ctx, ModelNode node)
    {
        var doc = ctx.Workspace.CurrentSolution.GetDocument(node.RoslynDocumentId)
                  ?? throw new Exception("找不到模型代码文档: " + node.Model.Name);
        var text = await doc.GetTextAsync();
        return text.ToString();
    }

    public static async Task WriteAsync(DesignContext ctx, ModelNode node, string newCode, bool refreshServiceProxy)
    {
        var doc = ctx.Workspace.CurrentSolution.GetDocument(node.RoslynDocumentId)
                  ?? throw new Exception("找不到模型代码文档: " + node.Model.Name);
        var newSolution = doc.Project.Solution.WithDocumentText(doc.Id, SourceText.From(newCode));
        if (!ctx.Workspace.TryApplyChanges(newSolution))
            throw new Exception("工作区拒绝写回：请重新读取最新文本后基于其修改再写(整体写回纪律)");
        await node.SaveAsync(new MemoryStream(Encoding.UTF8.GetBytes(newCode)));
        if (refreshServiceProxy)
            await ctx.UpdateServiceProxyDocumentAsync(node);
        AgentRunGates.RecordModel(node.Model.Id);
    }
}

/// <summary>四个create_*脚本共用：ModelCreator.Make返回后按新建对话框同款路径把新节点挂载至DesignTree(仅重定位父节点+插入，不展开不选中)</summary>
internal static class TreeMount
{
    /// <summary>UI线程上下文：AIRuntime.Initialize接线时捕获(AIDesignerCommand在UI线程调用)；无头接线为null，跳过挂载</summary>
    internal static SynchronizationContext? UiContext { get; set; }

    public static void Mount(DesignContext ctx, NewNodeResult result)
    {
        var ui = UiContext;
        if (ui is null)
            return; //无头/测试接线：模型层已生效，跳过UI挂载
        var store = (DesignStore)ctx.DesignUIService;
        ui.Post(_ =>
        {
            //与新建对话框同款第一步：UI控制器中重新定位父节点(自动签出可能已重载父节点)
            result.ResolveToTree(store);
            //仅插入：不展开不选中，避免抢占当前设计器焦点
            store.TreeController.InsertNode(result.NewNode, result.ParentNode, result.InsertIndex, false);
        }, null);
    }
}

/// <summary>实体结构操作：create_entity/add_field/add_ref/add_set/find_relationships。互引实体须在本步批次内先建成后再接线</summary>
internal sealed class EntityModelOpsSkill(DesignContext ctx)
    : AgentClassSkill<EntityModelOpsSkill>(SkillArguments.Lenient)
{
    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("entity-model-ops",
            "AppBox实体结构操作脚本：create_entity/add_field/add_ref/add_set/find_relationships，写入即保存并再生代码文档；实体枚举字段所需枚举先用enum-model-ops创建。Use when creating or modifying EntityModel structure.");

    protected override string Instructions =>
        "顺序纪律：互引实体(如Order与OrderItem)先各自create_entity并加普通字段，再互相add_ref/add_set完成接线；" +
        "同批全部写完后统一调get_model_problems，中间态不校验；幂等：先find_relationships，已存在的成员不重复添加；" +
        "fieldType取EntityFieldType枚举名(Int32/String/Boolean/DateTime/Decimal/Guid/Binary/Enum等)；成员名遵守标识符规则；" +
        "枚举字段纪律：fieldType为Enum时先create_enum(或find_model确认已有枚举)，再add_field携带enumModelName引用之。";

    [AgentSkillScript("create_entity")]
    public async Task<string> CreateEntity([Description("应用ID")] int appId, [Description("实体名")] string name)
    {
        var root = ModelLookup.GetRoot(ctx, appId, ModelType.Entity);
        var created = await ModelCreator.Make(ctx, ModelType.Entity, id => new EntityModel(id, name),
            root.Type, root.Id, name, _ => null);
        TreeMount.Mount(ctx, created);
        var node = ModelLookup.Find(ctx, appId, ModelType.Entity, name)!;
        AgentRunGates.RecordModel(node.Model.Id);
        return $"CREATED entity modelId={node.Model.Id}";
    }

    [AgentSkillScript("add_field")]
    public async Task<string> AddField([Description("应用ID")] int appId,
        [Description("实体名")] string entityName,
        [Description("成员名")] string memberName,
        [Description("字段类型(EntityFieldType枚举名)")]
        string fieldType,
        [Description("是否可空")] bool allowNull,
        [Description("枚举模型名(fieldType为Enum时必填，须已创建)")]
        string? enumModelName = null,
        [Description("默认值，非空字段必填，可省")] string? defaultValue = null)
    {
        var node = await ModelLookup.EnsureCheckedOut(ctx, appId, ModelType.Entity, entityName);
        if (!Enum.TryParse<EntityFieldType>(fieldType, true, out var type))
            return "ERROR: invalid fieldType " + fieldType;
        ModelId? enumModelId = null;
        if (type == EntityFieldType.Enum)
        {
            if (string.IsNullOrWhiteSpace(enumModelName))
                return "ERROR: fieldType=Enum 必须提供enumModelName(不存在则先create_enum)";
            var enumNode = ModelLookup.Find(ctx, appId, ModelType.Enum, enumModelName!)
                           ?? throw new Exception("枚举模型不存在: " + enumModelName);
            enumModelId = enumNode.Model.Id;
        }

        var model = (EntityModel)node.Model;
        var field = NewEntityMember.NewEntityField(ctx, node, memberName, type, allowNull, enumModelId, defaultValue);
        model.AddMember(field);
        await node.SaveAsync(null);
        await ctx.UpdateModelDocumentAsync(node);
        AgentRunGates.RecordModel(model.Id);
        return
            $"ADDED field {memberName}:{fieldType}{(enumModelName is null ? "" : "->" + enumModelName)} id={field.MemberId}";
    }

    [AgentSkillScript("add_ref")]
    public async Task<string> AddRef([Description("应用ID")] int appId,
        [Description("源实体名")] string entityName,
        [Description("引用成员名")] string name,
        [Description("目标实体名列表，逗号或分号分隔")] string targetEntityNames,
        [Description("是否可空")] bool allowNull)
    {
        var node = await ModelLookup.EnsureCheckedOut(ctx, appId, ModelType.Entity, entityName);
        var ids = new List<string>();
        foreach (var t in SplitNames(targetEntityNames))
        {
            var target = ModelLookup.Find(ctx, appId, ModelType.Entity, t)
                         ?? throw new Exception("EntityRef目标实体不存在: " + t);
            ids.Add(target.Model.Id.ToString());
        }

        var members = NewEntityMember.NewEntityRef(ctx, node, name, ids.ToArray(), allowNull);
        var model = (EntityModel)node.Model;
        foreach (var m in members)
            model.AddMember(m);
        await node.SaveAsync(null);
        await ctx.UpdateModelDocumentAsync(node);
        AgentRunGates.RecordModel(model.Id);
        return $"ADDED ref {name} -> {targetEntityNames}";
    }

    [AgentSkillScript("add_set")]
    public async Task<string> AddSet([Description("应用ID")] int appId,
        [Description("父实体名")] string entityName,
        [Description("集合成员名")] string name,
        [Description("子实体名")] string targetEntityName,
        [Description("子实体上指回父实体的EntityRef成员名")]
        string targetRefMemberName)
    {
        var node = await ModelLookup.EnsureCheckedOut(ctx, appId, ModelType.Entity, entityName);
        var targetNode = ModelLookup.Find(ctx, appId, ModelType.Entity, targetEntityName)
                         ?? throw new Exception("EntitySet目标实体不存在: " + targetEntityName);
        var targetModel = (EntityModel)targetNode.Model;
        var backRef = targetModel.GetMember(targetRefMemberName, false)
                      ?? throw new Exception($"子实体须先有指回本实体的EntityRef成员: {targetEntityName}.{targetRefMemberName}");
        var set = NewEntityMember.NewEntitySet(ctx, node, name, targetModel.Id, backRef.MemberId);
        var model = (EntityModel)node.Model;
        model.AddMember(set);
        await node.SaveAsync(null);
        await ctx.UpdateModelDocumentAsync(node);
        AgentRunGates.RecordModel(model.Id);
        return $"ADDED set {name} of {targetEntityName} id={set.MemberId}";
    }

    [AgentSkillScript("find_relationships")]
    public string FindRelationships([Description("应用ID")] int appId, [Description("实体名")] string entityName)
    {
        var node = ModelLookup.Find(ctx, appId, ModelType.Entity, entityName);
        if (node is null)
            return "NOT_FOUND entity " + entityName;
        var model = (EntityModel)node.Model;
        var sb = new StringBuilder();
        sb.AppendLine($"members of {entityName}:");
        foreach (var m in model.Members)
            sb.AppendLine($"{m.Name} | {m.Type} | id={m.MemberId}");
        sb.AppendLine("referenced-by:");
        var refs = ModelLookup.FindReferencers(ctx, appId, model.Id);
        if (refs.Count == 0)
            sb.AppendLine("(none)");
        else
            foreach (var r in refs)
                sb.AppendLine(r);
        return sb.ToString();
    }

    private static IEnumerable<string> SplitNames(string csv) =>
        csv.Split(new string[] { ",", ";", " " },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>枚举模型操作：create_enum/add_item/list_items</summary>
internal sealed class EnumModelOpsSkill(DesignContext ctx) : AgentClassSkill<EnumModelOpsSkill>(SkillArguments.Lenient)
{
    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("enum-model-ops",
            "AppBox枚举模型操作(实体专家托管)：create_enum(name,items)/add_item/list_items，items格式为 Name[:说明] 分号分隔。实体枚举字段前须先建对应枚举。Use when creating or modifying EnumModel.");

    protected override string Instructions => "先create_enum再按需add_item；值自动递增(1起)且唯一，成员名遵守标识符规则；幂等：list_items确认后不重复添加。";

    [AgentSkillScript("create_enum")]
    public async Task<string> CreateEnum([Description("应用ID")] int appId,
        [Description("枚举名")] string name,
        [Description("项列表：Name[:comment] 用分号分隔")]
        string items)
    {
        var root = ModelLookup.GetRoot(ctx, appId, ModelType.Enum);
        var created = await ModelCreator.Make(ctx, ModelType.Enum, id => new EnumModel(id, name),
            root.Type, root.Id, name, _ => null);
        TreeMount.Mount(ctx, created);
        var node = ModelLookup.Find(ctx, appId, ModelType.Enum, name)!;
        var model = (EnumModel)node.Model;
        var next = 1;
        foreach (var raw in items.Split(new string[] { ";", "；", ",", " " },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = raw.Split(new string[] { ":", "：" }, StringSplitOptions.TrimEntries);
            model.Items.Add(new EnumItem
                { Name = parts[0], Value = next++, Comment = parts.Length > 1 ? parts[1] : null });
        }

        await node.SaveAsync(null);
        await ctx.UpdateModelDocumentAsync(node);
        AgentRunGates.RecordModel(model.Id);
        return $"CREATED enum {name} items={model.Items.Count} modelId={model.Id}";
    }

    [AgentSkillScript("add_item")]
    public async Task<string> AddItem([Description("应用ID")] int appId,
        [Description("枚举名")] string enumName,
        [Description("项名")] string itemName,
        [Description("项说明，可省")] string? comment = null)
    {
        var node = await ModelLookup.EnsureCheckedOut(ctx, appId, ModelType.Enum, enumName);
        var model = (EnumModel)node.Model;
        if (model.Items.Any(t => string.Equals(t.Name, itemName, StringComparison.Ordinal)))
            return "EXISTS item " + itemName + " (no-op)";
        var value = model.Items.Count == 0 ? 1 : model.Items.Max(t => t.Value) + 1;
        model.Items.Add(new EnumItem { Name = itemName, Value = value, Comment = comment });
        await node.SaveAsync(null);
        await ctx.UpdateModelDocumentAsync(node);
        AgentRunGates.RecordModel(model.Id);
        return $"ADDED item {itemName}={value}";
    }

    [AgentSkillScript("list_items")]
    public string ListItems([Description("应用ID")] int appId, [Description("枚举名")] string enumName)
    {
        var node = ModelLookup.Find(ctx, appId, ModelType.Enum, enumName);
        if (node is null)
            return "NOT_FOUND enum " + enumName;
        var model = (EnumModel)node.Model;
        return model.Items.Count == 0
            ? "(empty)"
            : string.Join(Environment.NewLine,
                model.Items.Select(t =>
                    $"{t.Name}={t.Value}{(string.IsNullOrEmpty(t.Comment) ? "" : " // " + t.Comment)}"));
    }
}

/// <summary>服务模型文档操作：create_service/read_doc/write_doc/list_methods——伪代码整体读写</summary>
internal sealed class ServiceModelOpsSkill(DesignContext ctx)
    : AgentClassSkill<ServiceModelOpsSkill>(SkillArguments.Lenient)
{
    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("service-model-ops",
            "AppBox服务模型操作：create_service/read_doc/write_doc/list_methods。伪代码文档整体读写，write_doc同步服务代理。Use when creating or editing ServiceModel.");

    protected override string Instructions =>
        "改服务必先read_doc取最新全文，基于全文修改后write_doc整体写回(严禁片段拼接)；" +
        "引用的实体与成员必须已存在于工作区(先跑find_model/find_relationships核对)；写完统一get_model_problems。";

    [AgentSkillScript("create_service")]
    public async Task<string> CreateService([Description("应用ID")] int appId, [Description("服务名")] string name)
    {
        var root = ModelLookup.GetRoot(ctx, appId, ModelType.Service);
        var template = "public sealed class " + name + Environment.NewLine +
                       "{" + Environment.NewLine + "}";
        var created = await ModelCreator.Make(ctx, ModelType.Service, id => new ServiceModel(id, name),
            root.Type, root.Id, name, _ => template);
        TreeMount.Mount(ctx, created);
        var node = ModelLookup.Find(ctx, appId, ModelType.Service, name)!;
        AgentRunGates.RecordModel(node.Model.Id);
        return $"CREATED service modelId={node.Model.Id}";
    }

    [AgentSkillScript("read_doc")]
    public async Task<string> ReadDoc([Description("应用ID")] int appId, [Description("服务名")] string serviceName)
    {
        var node = await ModelLookup.EnsureCheckedOut(ctx, appId, ModelType.Service, serviceName);
        return await DocOps.ReadAsync(ctx, node);
    }

    [AgentSkillScript("write_doc")]
    public async Task<string> WriteDoc([Description("应用ID")] int appId,
        [Description("服务名")] string serviceName,
        [Description("完整新文本(整体写回)")] string newCode)
    {
        var node = await ModelLookup.EnsureCheckedOut(ctx, appId, ModelType.Service, serviceName);
        await DocOps.WriteAsync(ctx, node, newCode, refreshServiceProxy: true);
        return $"WROTE service {serviceName} chars={newCode.Length}";
    }

    [AgentSkillScript("list_methods")]
    public async Task<string> ListMethods([Description("应用ID")] int appId, [Description("服务名")] string serviceName)
    {
        var node = ModelLookup.Find(ctx, appId, ModelType.Service, serviceName);
        if (node is null)
            return "NOT_FOUND service " + serviceName;
        var text = await DocOps.ReadAsync(ctx, node);
        var hits = text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.TrimStart().StartsWith("public ", StringComparison.Ordinal) &&
                        l.Contains("(", StringComparison.Ordinal)).ToList();
        return hits.Count == 0 ? "(no methods)" : string.Join(Environment.NewLine, hits.Select(h => h.Trim()));
    }
}

/// <summary>视图模型文档操作：create_view/read_doc/write_doc/list_binding_targets——伪代码整体读写</summary>
internal sealed class ViewModelOpsSkill(DesignContext ctx) : AgentClassSkill<ViewModelOpsSkill>(SkillArguments.Lenient)
{
    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("view-model-ops",
            "AppBox视图模型操作：create_view(name,isLive)/read_doc/write_doc/list_binding_targets。Use when creating or editing ViewModel.");

    protected override string Instructions =>
        "默认建代码视图(isLive=false)；绑定数据源前先list_binding_targets核对实体与服务真实存在(find_relationships查字段)；" +
        "改视图必先read_doc取全文再整体write_doc；写完统一get_model_problems。";

    [AgentSkillScript("create_view")]
    public async Task<string> CreateView([Description("应用ID")] int appId,
        [Description("视图名")] string name,
        [Description("是否Live视图，默认false")] bool isLive = false)
    {
        var root = ModelLookup.GetRoot(ctx, appId, ModelType.View);
        var created = await ModelCreator.Make(ctx, ModelType.View,
            id => isLive ? new ViewModel(id, name, ViewModelType.PixUILiveView) : new ViewModel(id, name),
            root.Type, root.Id, name, _ => null);
        TreeMount.Mount(ctx, created);
        var node = ModelLookup.Find(ctx, appId, ModelType.View, name)!;
        AgentRunGates.RecordModel(node.Model.Id);
        return $"CREATED view modelId={node.Model.Id} live={isLive}";
    }

    [AgentSkillScript("read_doc")]
    public async Task<string> ReadDoc([Description("应用ID")] int appId, [Description("视图名")] string viewName)
    {
        var node = await ModelLookup.EnsureCheckedOut(ctx, appId, ModelType.View, viewName);
        return await DocOps.ReadAsync(ctx, node);
    }

    [AgentSkillScript("write_doc")]
    public async Task<string> WriteDoc([Description("应用ID")] int appId,
        [Description("视图名")] string viewName,
        [Description("完整新文本(整体写回)")] string newCode)
    {
        var node = await ModelLookup.EnsureCheckedOut(ctx, appId, ModelType.View, viewName);
        await DocOps.WriteAsync(ctx, node, newCode, refreshServiceProxy: false);
        return $"WROTE view {viewName} chars={newCode.Length}";
    }

    [AgentSkillScript("list_binding_targets")]
    public string ListBindingTargets([Description("应用ID")] int appId)
    {
        var entities = ModelLookup.GetRoot(ctx, appId, ModelType.Entity).GetAllModelNodes().Select(n => n.Model.Name);
        var services = ModelLookup.GetRoot(ctx, appId, ModelType.Service).GetAllModelNodes().Select(n => n.Model.Name);
        return "entities: " + string.Join(", ", entities) + Environment.NewLine + "services: " +
               string.Join(", ", services);
    }
}

/// <summary>组合根挂载注册表：ExpertKind→技能包清单(对应AGENTS.md挂载矩阵)；改挂载只需改此处</summary>
internal static class SkillMounts
{
    public static List<AgentSkill> For(ExpertKind kind, DesignContext ctx)
    {
        var skills = new List<AgentSkill>
        {
            new CommonModelSearchSkill(ctx),
            new CommonProblemsSkill(ctx),
            new CommonWorkspaceSkill(ctx),
        };
        if (kind == ExpertKind.Orchestrator)
            return skills; //编排专家仅只读三包：无写包、无ask_human

        skills.Add(new AskHumanSkill());
        switch (kind)
        {
            case ExpertKind.Entity:
                skills.Add(new EntityModelOpsSkill(ctx));
                skills.Add(new EnumModelOpsSkill(ctx));
                break;
            case ExpertKind.Service:
                skills.Add(new ServiceModelOpsSkill(ctx));
                break;
            case ExpertKind.View:
                skills.Add(new ViewModelOpsSkill(ctx));
                break;
            default: //General兜底：全量专业包
                skills.Add(new EntityModelOpsSkill(ctx));
                skills.Add(new EnumModelOpsSkill(ctx));
                skills.Add(new ServiceModelOpsSkill(ctx));
                skills.Add(new ViewModelOpsSkill(ctx));
                break;
        }

        return skills;
    }
}