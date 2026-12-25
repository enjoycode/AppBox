using AppBoxCore;
using AppBoxDesign;
using AppBoxDesign.CodeGenerator;
using NUnit.Framework;

namespace Tests.Design;

/// <summary>
/// NewEntityMember.NewEntityRef的FKMemberIds时序bug回归：外键成员的MemberId在EntityModel.AddMember中才赋号，
/// 此前EntityRefMember在外键入模前构造，FKMemberIds捕获到0，EntityCsGenerator代码生成时GetMember(0)
/// 抛"Member not exists with id:0"致代码文档再生中断，而模型元数据已保存，形成
/// "设计有成员、编译基线缺失"的不同步状态(任务10 ProductService步骤受阻待人工的根因)。
/// </summary>
public class NewEntityRefTest : DesignContextTestBase
{
    [Test(Description = "回归：Sql实体EntityRef的外键先赋号入模，FKMemberIds不得为0，代码生成不得中断")]
    public void NewEntityRef_SqlStore_FkWiredAndCodeGenPasses()
    {
        //从设计树找一对同存储的Sql实体：目标(须有主键)+源(挂引用)
        var sqlEntities = DesignContext.DesignTree.FindNodesByType(ModelType.Entity)
            .Where(n => n.Model is EntityModel { SqlStoreOptions: not null })
            .ToList();
        var target = sqlEntities.FirstOrDefault(n => ((EntityModel)n.Model).SqlStoreOptions!.HasPrimaryKeys);
        Assert.That(target, Is.Not.Null, "设计树中未找到有主键的实体，无法执行本回归");

        var targetModel = (EntityModel)target!.Model;
        var source = sqlEntities.FirstOrDefault(n => n != target &&
                                                         ((EntityModel)n.Model).SqlStoreOptions!.StoreModelId ==
                                                         targetModel.SqlStoreOptions!.StoreModelId);
        Assert.That(source, Is.Not.Null, "设计树中未找到同存储的第二个实体，无法执行本回归");

        var sourceModel = (EntityModel)source!.Model;
        var expectedFkName = "RegressionRef" +
                             targetModel.GetMember(targetModel.SqlStoreOptions!.PrimaryKeys[0].MemberId).Name;

        //MockCheckoutService不支持真实签出，直接置签出信息以通过Validate的IsCheckoutByMe
        source.CheckoutInfo = new CheckoutInfo(DesignNodeType.ModelNode, source.CheckoutTargetId,
            source.Version, DesignContext.SessionName, DesignContext.LeafOrgUnitId);

        //按调用方(add_ref脚本/EntityDesigner.OnAddMember)的方式调用
        var members = NewEntityMember.NewEntityRef(DesignContext, source, "RegressionRef",
            [target.Model.Id.ToString()], false);

        //外键已在方法内赋号入模，返回值应仅含EntityRef成员——若外键仍随返回值带出，
        //调用方AddMember会因重复赋号抛"Member id has set"
        Assert.That(members, Has.Length.EqualTo(1));
        Assert.That(members[0], Is.InstanceOf<EntityRefMember>());
        foreach (var m in members)
            sourceModel.AddMember(m);

        var refMember = (EntityRefMember)sourceModel.GetMember("RegressionRef");
        Assert.That(refMember.FKMemberIds, Has.Length.EqualTo(1));
        Assert.That(refMember.FKMemberIds[0], Is.Not.EqualTo((short)0),
            "FKMemberIds不得为0(回归点：此前在AddMember赋号前捕获到0)");
        var fkMember = sourceModel.GetMember(refMember.FKMemberIds[0]);
        Assert.That(fkMember, Is.InstanceOf<EntityFieldMember>());
        Assert.That(fkMember.Name, Is.EqualTo(expectedFkName));
        Assert.That(((EntityFieldMember)fkMember).IsForeignKey, Is.True);

        //回归点：代码生成曾在此处因GetMember(0)中断，生成代码应含外键与导航属性
        var code = EntityCsGenerator.GenRuntimeCode(source);
        Assert.That(code, Does.Contain(expectedFkName));
        Assert.That(code, Does.Contain("RegressionRef"));
    }
}
