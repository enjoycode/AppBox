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

    /// <summary>取模型文档的语法根：复用Workspace虚拟文档已解析的树(免「读文本+重解析」双份开销)；
    /// 文档缺失抛「找不到模型代码文档」(与ReadAsync同语义)</summary>
    public static async Task<SyntaxNode> SyntaxRootAsync(DesignContext ctx, ModelNode node)
    {
        var doc = ctx.Workspace.CurrentSolution.GetDocument(node.RoslynDocumentId)
                  ?? throw new Exception("找不到模型代码文档: " + node.Model.Name);
        var tree = await doc.GetSyntaxTreeAsync()
                   ?? throw new Exception("模型代码文档树缺失: " + node.Model.Name);
        return tree.GetRoot();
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

/// <summary>实体结构操作：create_entity(可携storeName建绑)/add_field/add_ref/add_set/bind_sql_store/set_primary_keys/find_relationships。互引实体须在本步批次内先建成后再接线；持久化实体须先绑后接线</summary>
internal sealed class EntityModelOpsSkill(DesignContext ctx)
    : AgentClassSkill<EntityModelOpsSkill>(SkillArguments.Lenient)
{
    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("entity-model-ops",
            "AppBox实体结构操作脚本：create_entity(可携storeName建绑)/add_field/add_ref/add_set/bind_sql_store/set_primary_keys/find_relationships，写入即保存并再生代码文档；实体枚举字段所需枚举先用enum-model-ops创建。Use when creating or modifying EntityModel structure.");

    protected override string Instructions =>
        "顺序纪律：互引实体(如Order与OrderItem)先各自create_entity并加普通字段，再互相add_ref/add_set完成接线；" +
        "同批全部写完后统一调get_model_problems，中间态不校验；幂等：先find_relationships，已存在的成员不重复添加；" +
        "fieldType取EntityFieldType枚举名(Int32/String/Boolean/DateTime/Decimal/Guid/Binary/Enum等)；成员名遵守标识符规则；" +
        "枚举字段纪律：fieldType为Enum时先create_enum(或find_model确认已有枚举)，再add_field携带enumModelName引用之。" +
        "持久化顺序铁律：绑定(create_entity携storeName或bind_sql_store)→字段→set_primary_keys→add_ref/add_set；" +
        "仅Sql存储可绑，表名前缀自动取应用名；已绑定同存储为no-op，换绑或已有引用/集合成员后再绑会被拒绝，据实调整。";

    [AgentSkillScript("create_entity")]
    public async Task<string> CreateEntity([Description("应用ID")] int appId, [Description("实体名")] string name,
        [Description("绑定的数据存储名(仅Sql类型；缺省不绑定=DTO实体)")]
        string? storeName = null)
    {
        DataStoreModel? store = null;
        string? tablePrefix = null;
        if (!string.IsNullOrEmpty(storeName))
        {
            var storeError = ResolveSqlStore(appId, storeName, out store, out tablePrefix);
            if (storeError is not null)
                return storeError;
        }

        var root = ModelLookup.GetRoot(ctx, appId, ModelType.Entity);
        var created = await ModelCreator.Make(ctx, ModelType.Entity, id =>
            {
                var entity = new EntityModel(id, name);
                if (store is not null)
                    entity.BindToSqlStore(store.Id, tablePrefix);
                return entity;
            },
            root.Type, root.Id, name, _ => null);
        TreeMount.Mount(ctx, created);
        var node = ModelLookup.Find(ctx, appId, ModelType.Entity, name)!;
        AgentRunGates.RecordModel(node.Model.Id);
        return store is null
            ? $"CREATED entity modelId={node.Model.Id}"
            : $"CREATED entity modelId={node.Model.Id} store={storeName}";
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

    [AgentSkillScript("bind_sql_store")]
    public async Task<string> BindSqlStore([Description("应用ID")] int appId,
        [Description("实体名")] string entityName,
        [Description("数据存储名(仅Sql类型)")] string storeName)
    {
        var node = await ModelLookup.EnsureCheckedOut(ctx, appId, ModelType.Entity, entityName);
        var model = (EntityModel)node.Model;
        var storeError = ResolveSqlStore(appId, storeName, out var store, out var tablePrefix);
        if (storeError is not null)
            return storeError;
        if (model.StoreOptions is not null)
            return model.SqlStoreOptions!.StoreModelId == store!.Id
                ? $"ALREADY_BOUND entity {entityName} -> {storeName} (no-op)"
                : $"ERROR: 实体 {entityName} 已绑定其他数据存储(v1不支持换绑)";
        if (model.Members.Any(m => m.Type is EntityMemberType.EntityRef or EntityMemberType.EntitySet))
            return "ERROR: 实体 " + entityName +
                   " 已有引用/集合成员(DTO导航属性无外键，不可后绑)；请建绑后再接线关系";
        model.BindToSqlStore(store!.Id, tablePrefix);
        await node.SaveAsync(null);
        await ctx.UpdateModelDocumentAsync(node);
        AgentRunGates.RecordModel(model.Id);
        return $"BOUND entity {entityName} -> {storeName} tablePrefix={tablePrefix}";
    }

    [AgentSkillScript("set_primary_keys")]
    public async Task<string> SetPrimaryKeys([Description("应用ID")] int appId,
        [Description("实体名")] string entityName,
        [Description("主键字段名列表，逗号或分号分隔(须为已存在的EntityField成员)")]
        string pkMemberNames,
        [Description("主键是否允许修改(关联跟踪成员)，仅设计明确要求时传true")]
        bool allowChange = false)
    {
        var node = await ModelLookup.EnsureCheckedOut(ctx, appId, ModelType.Entity, entityName);
        var model = (EntityModel)node.Model;
        var options = model.SqlStoreOptions;
        if (options is null)
            return "ERROR: 实体 " + entityName + " 尚未绑定Sql数据存储，请先绑定(create_entity携storeName或bind_sql_store)";
        var names = SplitNames(pkMemberNames).ToList();
        if (names.Count == 0)
            return "ERROR: 主键字段名列表为空";
        if (names.Count != names.Distinct(StringComparer.Ordinal).Count())
            return "ERROR: 主键字段名重复: " + pkMemberNames;
        var pks = new List<PrimaryKeyField>();
        foreach (var name in names)
        {
            var member = model.GetMember(name, false)
                         ?? throw new Exception("主键字段不存在: " + entityName + "." + name);
            if (member.Type != EntityMemberType.EntityField)
                return "ERROR: 主键仅支持EntityField成员: " + name + " 类型为 " + member.Type;
            pks.Add(new PrimaryKeyField(member.MemberId, allowChange));
        }

        if (options.HasPrimaryKeys && options.PrimaryKeys.Length == pks.Count)
        {
            var same = true;
            for (var i = 0; i < pks.Count; i++)
                if (options.PrimaryKeys[i].MemberId != pks[i].MemberId ||
                    options.PrimaryKeys[i].AllowChange != pks[i].AllowChange)
                    same = false;
            if (same)
                return $"ALREADY_SET primary keys of {entityName} (no-op)";
        }

        ChangePrimaryKeys.Execute(node, pks.ToArray());
        await node.SaveAsync(null);
        await ctx.UpdateModelDocumentAsync(node);
        AgentRunGates.RecordModel(model.Id);
        return "SET primary keys of " + entityName + ": " + string.Join(", ", names) +
               (allowChange ? " (allowChange)" : "");
    }

    private static IEnumerable<string> SplitNames(string csv) =>
        csv.Split(new string[] { ",", ";", " " },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>按名解析Sql存储；成功返回null并输出存储模型与表名前缀(应用名+点，与设计器新建对话框同款)</summary>
    private string? ResolveSqlStore(int appId, string storeName, out DataStoreModel? store, out string? tablePrefix)
    {
        store = null;
        tablePrefix = null;
        var stores = ctx.DesignTree.GetAllDataStoreNodes();
        var node = stores.FirstOrDefault(n => string.Equals(n.Model.Name, storeName, StringComparison.Ordinal));
        if (node is null)
            return "ERROR: 数据存储不存在: " + storeName + " (可用: " + ListDataStoreNames() + ")";
        if (node.Model.Kind != DataStoreKind.Sql)
            return "ERROR: 仅Sql类型存储可绑定实体，存储 " + storeName + " 类型为 " + node.Model.Kind;
        var appNode = ctx.DesignTree.FindApplicationNode(appId)
                      ?? throw new Exception("找不到应用: " + appId);
        store = node.Model;
        tablePrefix = appNode.Model.Name + ".";
        return null;
    }

    private string ListDataStoreNames()
    {
        var nodes = ctx.DesignTree.GetAllDataStoreNodes();
        return nodes.Count == 0
            ? "(none)"
            : string.Join(", ", nodes.Select(n => n.Model.Name));
    }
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
            "AppBox服务模型操作：create_service/read_doc/write_doc/list_methods，附sql-query查询手册资源。伪代码文档整体读写，write_doc同步服务代理。Use when creating or editing ServiceModel.");

    protected override string Instructions =>
        "改服务必先read_doc取最新全文，基于全文修改后write_doc整体写回(严禁片段拼接)；" +
        "引用的实体与成员必须已存在于工作区(先跑find_model/find_relationships核对)；写完统一get_model_problems；" +
        "查询与更新命令语法先经read_skill_resource读sql-query手册——API与示例以手册为准，不得臆造。";

    [AgentSkillResource("sql-query")]
    [Description(
        "SQL查询与更新命令手册：SqlQuery链式查询/过滤/join/Include/GroupBy/子查询/终结器、SqlUpdateCommand/SqlDeleteCommand、事务与完整示例。写任何查询或更新命令代码前必读。")]
    public string SqlQueryManual => SqlQueryReference.Text;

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
        var root = await DocOps.SyntaxRootAsync(ctx, node);
        return DocSyntax.MethodSignatures(root);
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
        //代码视图必须带初始源码模板(对齐设计器NewViewDialog)：null会使CreateModelDocumentAsync落入MakeSourceText→DownloadSourceCode回退，
        //对未签入服务端的新模型抛NRE致文档缺失、记录残留；Live视图本地生成虚拟代码，维持null(与设计器Live分支一致)
        Func<string, object?> initSrcCodeGen = _ => null;
        if (!isLive)
            initSrcCodeGen = appName => BuildCodeViewTemplate(appName, name);
        var created = await ModelCreator.Make(ctx, ModelType.View,
            id => isLive ? new ViewModel(id, name, ViewModelType.PixUILiveView) : new ViewModel(id, name),
            root.Type, root.Id, name, initSrcCodeGen);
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

    /// <summary>代码视图初始源码模板(与设计器NewViewDialog同款)：create_view与model-doc-ops的repair_doc共用；换行统一\n(不随宿主Environment漂移)</summary>
    internal static string BuildCodeViewTemplate(string appName, string name) =>
        "namespace " + appName + ".Views;\n\n" +
        "public sealed class " + name + " : View\n" +
        "{\n" +
        "    public " + name + "()\n" +
        "    {\n" +
        "        Child = new Center()\n" +
        "        {\n" +
        "            Child = new Text(\"Hello World\") { FontSize = 50 };\n" +
        "        };\n" +
        "    }\n" +
        "}";
}

/// <summary>模型文档运维：repair_doc重建缺失的Roslyn代码文档、delete_model删除模型记录——半成品/损坏记录专家侧自愈，不必人工后台处理</summary>
internal sealed class ModelDocOpsSkill(DesignContext ctx)
    : AgentClassSkill<ModelDocOpsSkill>(SkillArguments.Lenient)
{
    public override AgentSkillFrontmatter Frontmatter { get; } =
        new("model-doc-ops",
            "AppBox模型文档运维：repair_doc重建缺失的代码文档、delete_model删除模型记录(未签入记录直接丢弃，已签入记录标记删除待签入)。Use when a model record exists but its code document is missing, or a failed creation needs cleanup.");

    protected override string Instructions =>
        "find_model可查但read_doc/write_doc报「找不到模型代码文档」=半成品损坏记录：先repair_doc重建文档(代码视图按create_view同款模板写回Staged)，" +
        "修复后read_doc/write_doc照常续写；repair_doc不适用(如记录须废弃)时delete_model清理——守卫同设计器(引用/SYS层/签出)，删后即可同名重建；" +
        "已签入模型delete_model仅标记删除(签入/发布才生效)，删除意图不明确时ask_human。";

    [AgentSkillScript("repair_doc")]
    public async Task<string> RepairDoc([Description("应用ID")] int appId,
        [Description("模型类型")] string modelType,
        [Description("模型名")] string modelName)
    {
        if (!Enum.TryParse<ModelType>(modelType, true, out var type))
            return "ERROR: unknown modelType " + modelType;
        var node = ModelLookup.Find(ctx, appId, type, modelName);
        if (node is null)
            return "NOT_FOUND " + type + "." + modelName;
        var docId = node.RoslynDocumentId;
        if (docId is null)
            return "NO_DOC_ID " + type + "." + modelName + "(节点未分配文档标识，无法修复)";
        if (ctx.Workspace.CurrentSolution.GetDocument(docId) is not null)
            return "DOC_EXISTS " + type + "." + modelName + "(文档健在，无需修复)";

        //代码视图的新建记录无Staged/服务端可恢复内容：按create_view同款模板先写回Staged再重建文档(与ModelCreator.Make同序，否则重启后文档再生成仍会失败)；
        //其余类型走既有恢复链：Entity/Enum/Permission/Workflow本地生成器，Service/已签入视图经Staged或MetaStore下载
        string? initSrc = null;
        if (type == ModelType.View && node.Model.PersistentState == PersistentState.Detached &&
            ((ViewModel)node.Model).ViewType == ViewModelType.PixUICodeView)
        {
            initSrc = ViewModelOpsSkill.BuildCodeViewTemplate(node.AppNode.Model.Name, modelName);
            await node.SaveAsync(new MemoryStream(Encoding.UTF8.GetBytes(initSrc)));
        }

        try
        {
            await ctx.CreateModelDocumentAsync(node, initSrc);
        }
        catch (Exception ex)
        {
            return "REPAIR_FAILED " + type + "." + modelName + ": " + ex.Message;
        }

        return "REPAIRED " + type + "." + modelName;
    }

    [AgentSkillScript("delete_model")]
    public async Task<string> DeleteModel([Description("应用ID")] int appId,
        [Description("模型类型")] string modelType,
        [Description("模型名")] string modelName)
    {
        if (!Enum.TryParse<ModelType>(modelType, true, out var type))
            return "ERROR: unknown modelType " + modelType;
        var node = ModelLookup.Find(ctx, appId, type, modelName);
        if (node is null)
            return "NOT_FOUND " + type + "." + modelName;
        var modelId = node.Model.Id;
        var wasDetached = node.Model.PersistentState == PersistentState.Detached;
        try
        {
            //守卫与删除步骤完全复用设计器DeleteCommand(签出/SYS层/引用检查/Staged分流/Roslyn清理)，避免两套语义
            await DeleteCommand.DeleteModelNode(ctx, node);
        }
        catch (Exception ex)
        {
            return "DELETE_FAILED " + type + "." + modelName + ": " + ex.Message;
        }

        //UI树同步(与TreeMount同款post)：关闭设计器页签并移除树节点
        var ui = TreeMount.UiContext;
        if (ui is not null)
        {
            var store = (DesignStore)ctx.DesignUIService;
            ui.Post(_ =>
            {
                var treeNode = store.TreeController.FindNode(n => n is ModelNode mn && mn.Model.Id == modelId);
                if (treeNode is not null)
                    store.OnDeleteNode(treeNode, null);
            }, null);
        }

        return wasDetached
            ? "DELETED " + type + "." + modelName + "(未签入记录已丢弃，可同名重建)"
            : "DELETED " + type + "." + modelName + "(已签入模型已标记删除，签入/发布后生效)";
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
                skills.Add(new ModelDocOpsSkill(ctx));
                skills.Add(new ViewScreenshotSkill(ctx));
                skills.AddRange(EmbeddedSkillsLoader.LoadSkills(EmbeddedSkillsLoader.PixUiExpertSkillName));
                break;
            default: //General兜底：全量专业包
                skills.Add(new EntityModelOpsSkill(ctx));
                skills.Add(new EnumModelOpsSkill(ctx));
                skills.Add(new ServiceModelOpsSkill(ctx));
                skills.Add(new ViewModelOpsSkill(ctx));
                skills.Add(new ModelDocOpsSkill(ctx));
                skills.AddRange(EmbeddedSkillsLoader.LoadSkills(EmbeddedSkillsLoader.PixUiExpertSkillName));
                break;
        }

        return skills;
    }
}