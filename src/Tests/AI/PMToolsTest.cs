using AppBoxDesign.AI;
using NUnit.Framework;

namespace Tests.AI;

/// <summary>PM只读模型上下文工具单测(非LLM)：QueryAppModels清单与GetModelDetail详情基于测试元数据底座(demo应用)</summary>
public sealed class PMToolsTest : DesignContextTestBase
{
    private PMTools _tools = null!;
    private int _appId;

    [OneTimeSetUp]
    public void SetUpTools()
    {
        _appId = DesignContext.GetApplications().First(a => a.Name == "demo").Id;
        //任务存储与新工具无关，置null即可
        _tools = new PMTools(null!, () => _appId, DesignContext);
    }

    [Test]
    public void QueryAppModelsListsAppEntities()
    {
        var result = _tools.QueryAppModels(type: "Entity");
        Assert.That(result, Does.Contain("Entity Customer"), "demo应用应列出Customer实体");
    }

    [Test]
    public void QueryAppModelsNameFilterIsCaseInsensitive()
    {
        var result = _tools.QueryAppModels(nameFilter: "CUSTOM");
        Assert.That(result, Does.Contain("Customer"));
    }

    [Test]
    public void GetModelDetailShowsEntityMembers()
    {
        var detail = _tools.GetModelDetail("Customer").GetAwaiter().GetResult();
        Assert.That(detail, Does.StartWith("# 实体 "));
        Assert.That(detail, Does.Contain("持久化:"));
        Assert.That(detail, Does.Contain("成员:"));
        Assert.That(detail, Does.Contain("被引用:"));
    }

    [Test]
    public void GetModelDetailUnknownNameReturnsNotFound()
    {
        var detail = _tools.GetModelDetail("NoSuchModelXyz").GetAwaiter().GetResult();
        Assert.That(detail, Does.StartWith("模型不存在"));
    }
}