using System.Diagnostics;
using System.Text;
using AppBoxCore;

namespace AppBoxDesign;

/// <summary>
/// 生成实体模型的运行时代码，用于服务模型或桌面端的视图模型
/// </summary>
internal static class EntityCsGenerator
{
    private static readonly long DefaultSqlStoreId = StringUtil.GetHashCode("Default");

    internal static string GenRxEntityCode(ModelNode modelNode)
    {
        var appName = modelNode.AppNode.Model.Name;
        var model = (EntityModel)modelNode.Model;
        var tree = modelNode.DesignTree!;

        var sb = StringBuilderCache.Acquire();
        sb.Append("using System;\n");
        sb.Append("using System.Collections.Generic;\n");
        sb.Append("using System.Threading.Tasks;\n");
        sb.Append("using AppBoxCore;\n\n");
        sb.Append($"namespace {appName}.Entities;\n");

        sb.Append($"public sealed class Rx{model.Name}");
        sb.Append("\n{\n"); //class start

        // Target Property
        sb.Append($"public {model.Name} Target {{get;set;}}\n");

        // 实体成员
        foreach (var member in model.Members)
        {
            switch (member.Type)
            {
                case EntityMemberType.EntityField:
                    GenRxEntityFieldMember((EntityFieldMember)member, sb, tree);
                    break;
                // TODO:
                // case EntityMemberType.EntityRef:
                //     break;
                // case EntityMemberType.EntitySet:
                //     break;
                // default:
                //     throw new NotImplementedException(member.Type.ToString());
            }
        }

        sb.Append("}\n"); //class end
        return StringBuilderCache.GetStringAndRelease(sb);
    }

    private static void GenRxEntityFieldMember(EntityFieldMember field, StringBuilder sb, DesignTree tree)
    {
        sb.Append("public State<");
        sb.Append(GetEntityFieldTypeString(tree, field));
        sb.Append($"> {field.Name} => throw new Exception();\n");
    }

    internal static string GenRuntimeCode(ModelNode modelNode)
    {
        var appName = modelNode.AppNode.Model.Name;
        var model = (EntityModel)modelNode.Model;
        var designTree = modelNode.DesignTree!;

        var sb = StringBuilderCache.Acquire();
        sb.Append("using System;\n");
        sb.Append("using System.Collections.Generic;\n");
        sb.Append("using System.Threading.Tasks;\n");
        sb.Append("using AppBoxCore;\n\n");
        sb.Append($"namespace {appName}.Entities;\n");

        sb.Append($"public sealed class {model.Name} : {GetEntityBaseClass(model)}, IEntity");
        sb.Append("\n{\n"); //class start

        // 实体成员
        foreach (var member in model.Members)
        {
            switch (member.Type)
            {
                case EntityMemberType.EntityField:
                    GenEntityFieldMember((EntityFieldMember)member, sb, designTree);
                    break;
                case EntityMemberType.EntityFieldTracker:
                    GenEntityTrackerMember((EntityTrackerMember)member, sb, designTree);
                    break;
                case EntityMemberType.EntityRef:
                    GenEntityRefMember((EntityRefMember)member, sb, designTree);
                    break;
                case EntityMemberType.EntitySet:
                    GenEntitySetMember((EntitySetMember)member, sb, designTree);
                    break;
                case EntityMemberType.EntityRefField:
                    GenEntityRefFieldMember((EntityRefFieldMember)member, sb, designTree);
                    break;
                default:
                    throw new NotImplementedException(member.Type.ToString());
            }
        }

        // override AcceptTrackerChanges()
        GenOverrideAcceptTrackerChanges(model, sb);

        // override ModelId
        sb.Append($"public static long MODELID=>{model.Id.Value}L;\n");
        sb.Append("public override ModelId ModelId => MODELID;\n");

        // override AllMembers
        sb.Append("private static readonly short[] MemberIds={");
        for (var i = 0; i < model.Members.Count; i++)
        {
            if (i != 0) sb.Append(',');
            sb.Append(model.Members[i].MemberId.ToString());
        }

        sb.Append("};\nprotected override short[] AllMembers => MemberIds;\n");

        // override WriteMember & ReadMember
        GenOverrideWriteMember(model, sb, modelNode.DesignTree!);
        GenOverrideReadMember(model, sb, modelNode.DesignTree!);

        // 存储方法Insert/Update/Delete/Fetch
        GenStoreCRUDMethods(model, sb, designTree);

        sb.Append("}\n"); //class end
        return StringBuilderCache.GetStringAndRelease(sb);
    }

    private static void GenEntityFieldMember(EntityFieldMember field, StringBuilder sb, DesignTree tree)
    {
        var typeString = GetEntityFieldTypeString(tree, field);
        if (field.Owner.DataStoreKind == DataStoreKind.None)
        {
            sb.Append($"\tpublic {typeString} {field.Name} {{get; set;}}\n");
        }
        else
        {
            sb.Append($"\tprivate {typeString} _{field.Name}");
            GenEntityFieldDefaultValue(field, sb, tree); //生成默认值
            sb.Append(";\n");
            sb.Append($"\tpublic {typeString} {field.Name}\n");
            sb.Append("\t{\n"); //prop start
            sb.Append($"\t\tget => _{field.Name};\n");

            sb.Append("\t\tset\n");
            sb.Append("\t\t{\n"); //prop set start

            //判断是主键且不可修改且非新建状态抛异常
            var isPK = field.IsPrimaryKey;
            var isChangeablePK = field.IsChangeablePrimaryKey;
            if (isPK && !isChangeablePK)
            {
                sb.Append(
                    "\t\t\tif (PersistentState != PersistentState.Detached) throw new NotSupportedException(\"不可修改的主键字段\");\n");
            }

            sb.Append($"\t\t\tif (_{field.Name} == value) return;\n");

            //如果存在相应的跟踪值成员，则先跟踪旧值
            var tracker = field.Owner.Members.SingleOrDefault(m =>
                m is EntityTrackerMember tracker && tracker.TargetMemberId == field.MemberId);
            if (tracker != null)
                sb.Append($"\t\t\t{tracker.Name} = _{field.Name};\n");

            sb.Append($"\t\t\t_{field.Name} = value;\n");
            sb.Append($"\t\t\tOnPropertyChanged({field.MemberId});\n");
            sb.Append("\t\t}\n"); //prop set end

            sb.Append("\t}\n"); //prop end
        }
    }

    private static void GenEntityFieldDefaultValue(EntityFieldMember field, StringBuilder sb, DesignTree tree)
    {
        if (field.FieldType == EntityFieldType.Binary) return;
        if (!string.IsNullOrEmpty(field.DefaultValue))
        {
            switch (field.FieldType)
            {
                case EntityFieldType.String:
                    sb.Append($"=\"{field.DefaultValue}\"");
                    break;
                case EntityFieldType.Bool:
                case EntityFieldType.Byte:
                case EntityFieldType.Short:
                case EntityFieldType.Int:
                case EntityFieldType.Double:
                    sb.Append($"={field.DefaultValue}");
                    break;
                case EntityFieldType.Float:
                    sb.Append($"={field.DefaultValue}f");
                    break;
                case EntityFieldType.Long:
                    sb.Append($"={field.DefaultValue}L");
                    break;
                case EntityFieldType.Decimal:
                    sb.Append($"={field.DefaultValue}m");
                    break;
                case EntityFieldType.Guid:
                    if (field.DefaultValue == "Guid.Empty")
                        sb.Append("=Guid.Empty");
                    else
                        sb.Append($"=Guid.Parse(\"{field.DefaultValue}\")");
                    break;
                case EntityFieldType.DateTime:
                    if (field.DefaultValue == "DateTime.Now")
                        sb.Append("=DateTime.Now");
                    else
                        sb.Append($"=DateTime.Parse(\"{field.DefaultValue}\")");
                    break;
                case EntityFieldType.Enum:
                    var enumDefaultValue = int.Parse(field.DefaultValue);
                    var enumModelNode = tree.FindModelNode(field.EnumModelId!.Value)!;
                    var enumModel = (EnumModel)enumModelNode.Model;
                    var enumItem = enumModel.Items.First(t => t.Value == enumDefaultValue);
                    sb.Append($"={enumModelNode.AppName}.Enums.{enumModel.Name}.{enumItem.Name}");
                    break;
            }
        }
        else
        {
            if (field is { FieldType: EntityFieldType.String, AllowNull: false })
                sb.Append("=string.Empty");
        }
    }

    private static void GenEntityTrackerMember(EntityTrackerMember tracker, StringBuilder sb, DesignTree tree)
    {
        var target = tracker.Target;
        var targetTypeString = GetEntityFieldTypeString(tree, target);
        var typeString = targetTypeString;
        if (!target.AllowNull) typeString = targetTypeString + "?"; //始终允许null

        sb.Append($"\tprivate {typeString} _{tracker.Name};\n");
        sb.Append($"\tpublic {targetTypeString} {tracker.Name}\n");
        sb.Append("\t{\n"); //prop start
        sb.Append($"\t\tget => _{tracker.Name} ?? _{target.Name};\n");

        sb.Append("\t\tprivate set\n"); //不允许公开访问
        sb.Append("\t\t{\n"); //prop set start

        //判断新建状态直接退出
        sb.Append("\t\t\tif (PersistentState == PersistentState.Detached) return;\n");
        //判断是否已存在旧值
        sb.Append($"\t\t\tif (_{tracker.Name} != null) return;\n");
        sb.Append($"\t\t\t_{tracker.Name} = value;\n");

        sb.Append("\t\t}\n"); //prop set end
        sb.Append("\t}\n"); //prop end
    }

    private static void GenEntityRefMember(EntityRefMember entityRef, StringBuilder sb, DesignTree tree)
    {
        var refModelNode = tree.FindModelNode(entityRef.RefModelIds[0])!;
        var typeString = entityRef.IsUnionRef
            ? GetEntityBaseClass(entityRef.Owner)
            : $"{refModelNode.AppNode.Model.Name}.Entities.{refModelNode.Model.Name}";

        var fieldName = entityRef.Name;
        sb.Append($"\tprivate {typeString}? _{fieldName};\n");
        sb.Append($"\tpublic {typeString}? {fieldName}\n");
        sb.Append("\t{\n"); //prop start
        sb.Append($"\t\tget => _{fieldName};\n");

        sb.Append("\t\tset\n");
        sb.Append("\t\t{\n"); //prop set start
        if (entityRef.Owner.DataStoreKind == DataStoreKind.None)
        {
            //DTO引用为纯导航属性:无主键概念,从目标对象无从推导外键值,不同步外键及类型成员
            //空值校验在前、引用相等短路在后,避免字段初值null时漏检
            if (!entityRef.AllowNull)
                sb.Append($"\t\t\tif (value == null) throw new ArgumentNullException(nameof(value));\n");
            sb.Append($"\t\t\tif (ReferenceEquals(_{fieldName}, value)) return;\n");
            sb.Append($"\t\t\t_{fieldName} = value;\n");
        }
        else if (entityRef.Owner.DataStoreKind == DataStoreKind.Sql)
        {
            sb.Append($"\t\t\t_{fieldName} = value");
            if (!entityRef.AllowNull) sb.Append(" ?? throw new ArgumentNullException(nameof(value))");
            sb.Append(";\n");

            //同步设置聚合引用类型成员的值及外键成员的值
            if (entityRef.IsUnionRef)
            {
                var typeMember = entityRef.Owner.GetMember(entityRef.TypeMemberId)!;
                if (entityRef.AllowNull)
                {
                    sb.Append("\t\t\tif (value == null) {\n");
                    sb.Append($"\t\t\t\t{typeMember.Name} = null;\n");
                    for (var i = 0; i < entityRef.FKMemberIds.Length; i++)
                    {
                        var fkMember = (EntityFieldMember)entityRef.Owner.GetMember(entityRef.FKMemberIds[i])!;
                        if (fkMember.IsPrimaryKey)
                            continue; //TODO:暂OrgUnit特例——主键FK经属性setter赋值会被不可修改主键守卫拦截(非Detached状态抛异常),待改为backing field赋值+手动OnPropertyChanged以对齐手写OrgUnit.cs
                        sb.Append($"\t\t\t\t{fkMember.Name} = null;\n");
                    }

                    sb.Append("\t\t\t} else {\n");
                }

                sb.Append("\t\t\tswitch (value) {\n");
                foreach (var refModelId in entityRef.RefModelIds)
                {
                    refModelNode = tree.FindModelNode(refModelId)!;
                    var refModelAppName = refModelNode.AppNode.Model.Name;
                    var refModel = (EntityModel)refModelNode.Model;
                    var refSqlStoreOptions = refModel.SqlStoreOptions
                                             ?? throw new Exception(
                                                 $"EntityRef[{entityRef.Owner.Name}.{entityRef.Name}]的目标模型{refModel.Name}没有Sql存储配置");
                    var refPks = refSqlStoreOptions.PrimaryKeys;

                    sb.Append($"\t\t\tcase {refModelAppName}.Entities.{refModel.Name} _{refModel.Name}:\n");
                    sb.Append($"\t\t\t\t{typeMember.Name} = {refModel.Id.Value.ToString()}L;\n");
                    for (var i = 0; i < entityRef.FKMemberIds.Length; i++)
                    {
                        var fkMember = (EntityFieldMember)entityRef.Owner.GetMember(entityRef.FKMemberIds[i])!;
                        if (fkMember.IsPrimaryKey) continue; //TODO:暂OrgUnit特例,同上
                        var pkMember = refModel.GetMember(refPks[i].MemberId)!;
                        sb.Append($"\t\t\t\t{fkMember.Name} = _{refModel.Name}.{pkMember.Name};\n");
                    }

                    sb.Append("\t\t\t\tbreak;\n");
                }

                sb.Append(
                    $"\t\t\tdefault: throw new ArgumentException(\"Invalid ref type for {entityRef.Owner.Name}.{entityRef.Name}: \" + value?.GetType().Name);\n");
                sb.Append("\t\t\t}\n"); //end switch (value)
                if (entityRef.AllowNull)
                    sb.Append("\t\t\t}\n"); //end if (value == null)
            }
            else
            {
                var refModel = (EntityModel)refModelNode.Model;
                var refSqlStoreOptions = refModel.SqlStoreOptions
                                         ?? throw new Exception(
                                             $"EntityRef[{entityRef.Owner.Name}.{entityRef.Name}]的目标模型{refModel.Name}没有Sql存储配置");
                var refPks = refSqlStoreOptions.PrimaryKeys;
                for (var i = 0; i < entityRef.FKMemberIds.Length; i++)
                {
                    var fkMember = entityRef.Owner.GetMember(entityRef.FKMemberIds[i])!;
                    var pkMember = refModel.GetMember(refPks[i].MemberId)!;
                    sb.Append(entityRef.AllowNull
                        ? $"\t\t\t{fkMember.Name} = value?.{pkMember.Name};\n"
                        : $"\t\t\t{fkMember.Name} = value!.{pkMember.Name};\n");
                }
            }
        }
        else
        {
            throw new NotSupportedException(
                $"EntityRef成员[{entityRef.Owner.Name}.{entityRef.Name}]暂不支持存储类型 {entityRef.Owner.DataStoreKind}");
        }

        //通知引用成员自身的值变更(FK/类型成员各自的setter已触发自己的通知)
        sb.Append($"\t\t\tOnPropertyChanged({entityRef.MemberId});\n");
        sb.Append("\t\t}\n"); //prop set end

        sb.Append("\t}\n"); //prop end
    }

    private static void GenEntityRefFieldMember(EntityRefFieldMember refField, StringBuilder sb, DesignTree tree)
    {
        //先获取路径信息
        var path = EntityCodeGenUtils.GetEntityRefFieldPath(refField, tree.DesignContext);
        var field = (EntityFieldMember)path[^1];

        //build code
        var typeString = GetEntityFieldTypeString(tree, field);
        if (!typeString.EndsWith('?')) typeString += '?';

        sb.Append($"\tprivate {typeString} _{refField.Name};\n");
        sb.Append($"\tpublic {typeString} {refField.Name}\n");
        sb.Append("\t{\n"); //prop start
        sb.Append($"\t\tget\n");
        sb.Append("\t\t{\n"); //prop get start
        sb.Append("\t\t\tif (");
        for (var i = 0; i < path.Length - 1; i++)
        {
            Debug.Assert(path[i].Type == EntityMemberType.EntityRef);
            if (i != 0) sb.Append(" && ");
            sb.Append($"{path[i].Name} != null");
        }

        sb.Append(") return ");
        for (var i = 0; i < path.Length; i++)
        {
            if (i != 0) sb.Append('.');
            sb.Append(path[i].Name);
        }

        sb.Append(";\n"); //end if
        sb.Append($"\t\t\treturn _{refField.Name};\n");
        sb.Append("\t\t}\n"); //prop get end

        sb.Append("\t\tset\n");
        sb.Append("\t\t{\n"); //prop set start

        sb.Append("\t\t\tif (");
        for (var i = 0; i < path.Length - 1; i++)
        {
            if (i != 0) sb.Append(" && ");
            sb.Append($"{path[i].Name} != null");
        }

        sb.Append(")\n");
        sb.Append("\t\t\t{\n");
        sb.Append("\t\t\t\t");
        for (var i = 0; i < path.Length; i++)
        {
            if (i != 0) sb.Append('.');
            sb.Append(path[i].Name);
        }

        sb.Append(" = value;\n");
        sb.Append("\t\t\t}\n");
        sb.Append("\t\t\telse\n");
        sb.Append("\t\t\t{\n");
        sb.Append($"\t\t\t\t_{refField.Name} = value;\n");
        sb.Append("\t\t\t}\n");
        sb.Append($"\t\t\tRaisePropertyChanged({refField.MemberId});\n");
        sb.Append("\t\t}\n"); //prop set end
        sb.Append("\t}\n"); //prop end
    }

    private static void GenEntitySetMember(EntitySetMember entitySet, StringBuilder sb, DesignTree tree)
    {
        var refNode = tree.FindModelNode(entitySet.RefModelId)!;
        var refModel = (EntityModel)refNode.Model;
        var typeString = $"{refNode.AppNode.Model.Name}.Entities.{refModel.Name}";
        var fieldName = entitySet.Name;
        var refName = refModel.GetMember(entitySet.RefMemberId)!.Name;

        sb.Append($"\tprivate EntitySet<{typeString}>? _{fieldName};\n");
        sb.Append($"\tpublic EntitySet<{typeString}> {fieldName}\n");
        sb.Append("\t{\n"); //prop start
        sb.Append("\t\tget {\n");
        sb.Append(
            $"\t\t\t_{fieldName} ??= new EntitySet<{typeString}>((t,toNull) => t.{refName} = toNull ? null : this);\n");

        sb.Append($"\t\t\treturn _{fieldName};\n");
        sb.Append("\t\t}\n");

        sb.Append("\t}\n"); //prop end
    }

    private static void GenOverrideAcceptTrackerChanges(EntityModel model, StringBuilder sb)
    {
        var trackers = model.Members
            .Where(m => m.Type == EntityMemberType.EntityFieldTracker)
            .Cast<EntityTrackerMember>().ToArray();
        if (trackers.Length == 0) return;

        sb.Append("protected override void AcceptTrackerChanges(){\n");
        foreach (var tracker in trackers)
        {
            sb.Append($"\t_{tracker.Name} = null;\n");
        }

        sb.Append("}\n"); //end method
    }

    private static void GenOverrideWriteMember(EntityModel model, StringBuilder sb, DesignTree tree)
    {
        sb.Append("protected override void WriteMember<T>(short id, ref T ws, int flags){\n");
        sb.Append("\tswitch(id){\n");
        foreach (var member in model.Members)
        {
            sb.Append("\t\tcase ");
            sb.Append(member.MemberId);
            sb.Append(": ws.Write");
            sb.Append(EntityCodeGenUtils.GetEntityMemberWriteReadType(member, tree.DesignContext));
            sb.Append("Member(id,");
            if (member is EntityFieldMember { FieldType: EntityFieldType.Enum })
                sb.Append("(int)");
            if (model.StoreOptions != null) sb.Append('_');
            sb.Append(member.Name);
            sb.Append(",flags);break;\n");
        }

        sb.Append(
            "\t\tdefault: throw new SerializationException(SerializationError.UnknownEntityMember,nameof(");
        sb.Append(model.Name);
        sb.Append("));\n");
        sb.Append("\t}\n"); //end switch
        sb.Append("}\n"); //end WriteMember
    }

    private static void GenOverrideReadMember(EntityModel model, StringBuilder sb, DesignTree tree)
    {
        sb.Append("protected override void ReadMember<T>(short id, ref T rs, int flags){\n");
        sb.Append("\tswitch(id){\n");
        foreach (var member in model.Members)
        {
            sb.Append("\t\tcase ");
            sb.Append(member.MemberId);
            sb.Append(':');
            if (member.Type != EntityMemberType.EntitySet)
            {
                if (model.StoreOptions != null) sb.Append('_');
                sb.Append(member.Name);
                sb.Append('=');
            }

            if (member is EntityFieldMember { FieldType: EntityFieldType.Enum } enumMember)
                sb.Append($"({GetEnumFullName(tree, enumMember)})");
            sb.Append("rs.Read");
            sb.Append(EntityCodeGenUtils.GetEntityMemberWriteReadType(member, tree.DesignContext));
            sb.Append("Member");
            switch (member.Type)
            {
                case EntityMemberType.EntityField:
                case EntityMemberType.EntityFieldTracker:
                case EntityMemberType.EntityRefField:
                    sb.Append("(flags);break;\n");
                    break;
                case EntityMemberType.EntityRef:
                {
                    var entityRef = (EntityRefMember)member;
                    if (entityRef.IsUnionRef)
                    {
                        var typeMember = model.GetMember(entityRef.TypeMemberId)!;
                        sb.Append($"<{GetEntityBaseClass(model)}>");
                        sb.Append($"(flags, () => _{typeMember.Name} switch {{\n");
                        foreach (var refModelId in entityRef.RefModelIds)
                        {
                            var refNode = tree.FindModelNode(refModelId)!;
                            var refModel = (EntityModel)refNode.Model;
                            var refModelName = $"{refNode.AppNode.Model.Name}.Entities.{refModel.Name}";
                            sb.Append($"\t\t\t{refModel.Id.ToString()}L => new {refModelName}(),\n");
                        }

                        sb.Append("\t\t\t_ => throw new Exception()\n");

                        sb.Append("\t\t\t});break;\n");
                    }
                    else
                    {
                        var refModelId = entityRef.RefModelIds[0];
                        var refNode = tree.FindModelNode(refModelId)!;
                        var refModel = (EntityModel)refNode.Model;
                        var refModelName = $"{refNode.AppNode.Model.Name}.Entities.{refModel.Name}";
                        sb.Append($"(flags, () => new {refModelName}());break;\n");
                    }

                    break;
                }
                case EntityMemberType.EntitySet:
                {
                    //var entitySet = (EntitySetMember)member;
                    //var refNode = tree.FindModelNode(entitySet.RefModelId)!;
                    //var refModel = (EntityModel)refNode.Model;
                    //var refModelName = $"{refNode.AppNode.Model.Name}.Entities.{refModel.Name}";
                    sb.Append($"(flags, {member.Name});break;\n");

                    break;
                }
                default: throw new NotImplementedException(member.Type.ToString());
            }
        }

        sb.Append("\t\tdefault: throw new SerializationException(SerializationError.UnknownEntityMember,nameof(");
        sb.Append(model.Name);
        sb.Append("));\n");
        sb.Append("\t}\n"); //end switch
        sb.Append("}\n"); //end ReadMember
    }

    /// <summary>
    /// 生成服务端运行时的存储方法
    /// </summary>
    private static void GenStoreCRUDMethods(EntityModel model, StringBuilder sb, DesignTree tree)
    {
        if (model.SqlStoreOptions == null) return;

        sb.Append("#if __HOSTRUNTIME__\n");
        // GetSqlStore
        sb.Append("public SqlStore GetSqlStore() =>");
        GenSqlStoreGetMethod(model.SqlStoreOptions, sb);
        sb.Append(";\n\n");

        // InsertAsync
        sb.Append("public Task<int> InsertAsync(System.Data.Common.DbTransaction? txn=null) =>\n");
        GenSqlStoreGetMethod(model.SqlStoreOptions, sb);
        sb.Append(".InsertAsync(this,txn);\n\n");

        // UpdateAsync
        sb.Append("public Task<int> UpdateAsync(System.Data.Common.DbTransaction? txn=null) =>\n");
        GenSqlStoreGetMethod(model.SqlStoreOptions, sb);
        sb.Append(".UpdateAsync(this,txn);\n\n");

        // DeleteAsync
        sb.Append("public Task<int> DeleteAsync(System.Data.Common.DbTransaction? txn=null) =>\n");
        GenSqlStoreGetMethod(model.SqlStoreOptions, sb);
        sb.Append(".DeleteAsync(this,txn);\n\n");

        // FetchAsync
        GenStoreFetchMethod(model, sb, true, tree);

        sb.Append("#else\n");
        //生成internal版本的FetchAsync方法,防止前端工程看见此方法
        GenStoreFetchMethod(model, sb, false, tree);
        sb.Append("#endif\n");
    }

    private static void GenStoreFetchMethod(EntityModel model, StringBuilder sb, bool forRuntime, DesignTree tree)
    {
        if (!model.SqlStoreOptions!.HasPrimaryKeys) return;

        var pks = model.SqlStoreOptions.PrimaryKeys;

        sb.Append(forRuntime ? "public" : "internal");
        sb.Append($" static Task<{model.Name}?> FetchAsync(");
        for (var i = 0; i < pks.Length; i++)
        {
            if (i != 0) sb.Append(',');
            var dfm = (EntityFieldMember)model.GetMember(pks[i].MemberId)!;
            sb.Append(GetEntityFieldTypeString(tree, dfm));
            sb.Append(' ');
            sb.Append(CodeUtil.ToLowCamelCase(dfm.Name));
        }

        sb.Append(", System.Data.Common.DbTransaction? txn=null) => \n");

        if (forRuntime)
        {
            GenSqlStoreGetMethod(model.SqlStoreOptions, sb);
            sb.Append(".FetchAsync(new ");
            sb.Append(model.Name);
            sb.Append('{');
            for (var i = 0; i < pks.Length; i++)
            {
                if (i != 0) sb.Append(',');
                var dfm = (EntityFieldMember)model.GetMember(pks[i].MemberId)!;
                sb.Append($"{dfm.Name} = {CodeUtil.ToLowCamelCase(dfm.Name)}");
            }

            sb.Append("}, txn);\n");
        }
        else
        {
            sb.Append("\tthrow new Exception();\n");
        }
    }

    /// <summary>
    /// 根据实体模型的存储配置获取继承的基类
    /// </summary>
    private static string GetEntityBaseClass(EntityModel model)
    {
        return model.DataStoreKind switch
        {
            DataStoreKind.None => nameof(Entity),
            DataStoreKind.Sql => nameof(SqlEntity),
            _ => throw new NotImplementedException(model.DataStoreKind.ToString())
        };
    }

    private static string GetEntityFieldTypeString(DesignTree tree, EntityFieldMember field)
    {
        var typeString = field.FieldType switch
        {
            EntityFieldType.String => "string",
            EntityFieldType.Bool => "bool",
            EntityFieldType.Byte => "byte",
            EntityFieldType.Short => "short",
            EntityFieldType.Int => "int",
            EntityFieldType.Long => "long",
            EntityFieldType.Float => "float",
            EntityFieldType.Double => "double",
            EntityFieldType.DateTime => "DateTime",
            EntityFieldType.Decimal => "decimal",
            EntityFieldType.Guid => "Guid",
            EntityFieldType.Binary => "byte[]",
            EntityFieldType.Enum => GetEnumFullName(tree, field),
            _ => throw new NotImplementedException(field.FieldType.ToString())
        };
        return field.AllowNull ? typeString + '?' : typeString;
    }

    private static string GetEnumFullName(DesignTree tree, EntityFieldMember field)
    {
        if (field.FieldType != EntityFieldType.Enum)
            throw new NotSupportedException();
        var enumModelId = field.EnumModelId!.Value;
        var enumModelNode = tree.FindModelNode(enumModelId);
        if (enumModelNode == null)
            throw new Exception("Can't find enum model");

        return $"{enumModelNode.AppName}.Enums.{enumModelNode.Model.Name}";
    }

    private static void GenSqlStoreGetMethod(SqlStoreOptions sqlStoreOptions, StringBuilder sb)
    {
        var isDefaultStore = sqlStoreOptions.StoreModelId == DefaultSqlStoreId; //SqlStore.DefaultSqlStoreId;
        if (isDefaultStore)
        {
            sb.Append("\tAppBoxStore.SqlStore.Default");
        }
        else
        {
            sb.Append("\tAppBoxStore.SqlStore.Get(");
            sb.Append(sqlStoreOptions.StoreModelId);
            sb.Append(')');
        }
    }
}