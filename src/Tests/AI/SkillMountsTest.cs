using AppBoxDesign.AI;
using NUnit.Framework;

namespace Tests.AI;

/// <summary>
/// L0嵌入资源技能与挂载矩阵测试(真LLM不参与)：验证pixui-expert嵌入资源接线
/// (资源前缀解析/frontmatter/内容组装/references资源读取)与SkillMounts按ExpertKind挂载(仅View与General兜底)。
/// </summary>
[TestFixture]
internal class SkillMountsTest
{
    [Test]
    public void LoadSkills_ByName_LoadsPixUiExpert()
    {
        var skills = EmbeddedSkillsLoader.LoadSkills(EmbeddedSkillsLoader.PixUiExpertSkillName).ToList();
        Assert.That(skills, Has.Count.EqualTo(1));
        var skill = skills[0];
        //frontmatter名优先于资源目录名：SKILL.md声明pixui-expert(连字符)，资源侧为pixui_expert(下划线，SDK净化所致)
        Assert.That(skill.Frontmatter.Name, Is.EqualTo("pixui-expert"));
        Assert.That(skill.Frontmatter.Description, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void PixUiExpert_ContentAndReferencesReadable()
    {
        var skill = EmbeddedSkillsLoader.LoadSkills(EmbeddedSkillsLoader.PixUiExpertSkillName).Single();
        var content = skill.GetContentAsync().AsTask().GetAwaiter().GetResult();
        Assert.That(content, Does.Contain("<instructions>"));
        Assert.That(content, Does.Contain("<available_resources>"));
        Assert.That(content, Does.Contain("references/button.md"));
        var resource = skill.GetResourceAsync("references/button.md").AsTask().GetAwaiter().GetResult();
        Assert.That(resource, Is.Not.Null);
        var payload = resource!.ReadAsync().GetAwaiter().GetResult() as string;
        Assert.That(payload, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void LoadSkills_MissingSkill_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => EmbeddedSkillsLoader.LoadSkills("no-such-skill").ToList());
    }

    [Test]
    public void SkillMounts_PixUiExpert_MountedForViewAndGeneralOnly()
    {
        var viewNames = SkillMounts.For(ExpertKind.View, null!).Select(s => s.Frontmatter.Name).ToList();
        Assert.That(viewNames, Does.Contain("view-model-ops"));
        Assert.That(viewNames, Does.Contain("pixui-expert"));
        var generalNames = SkillMounts.For(ExpertKind.General, null!).Select(s => s.Frontmatter.Name).ToList();
        Assert.That(generalNames, Does.Contain("pixui-expert"));
        foreach (var kind in new[] { ExpertKind.Entity, ExpertKind.Service, ExpertKind.Orchestrator })
        {
            var names = SkillMounts.For(kind, null!).Select(s => s.Frontmatter.Name).ToList();
            Assert.That(names, Does.Not.Contain("pixui-expert"), "kind=" + kind);
        }
    }

    [Test]
    public void SkillMounts_ModelDocOps_MountedForViewAndGeneralOnly()
    {
        var viewNames = SkillMounts.For(ExpertKind.View, null!).Select(s => s.Frontmatter.Name).ToList();
        Assert.That(viewNames, Does.Contain("model-doc-ops"));
        var generalNames = SkillMounts.For(ExpertKind.General, null!).Select(s => s.Frontmatter.Name).ToList();
        Assert.That(generalNames, Does.Contain("model-doc-ops"));
        foreach (var kind in new[] { ExpertKind.Entity, ExpertKind.Service, ExpertKind.Orchestrator })
        {
            var names = SkillMounts.For(kind, null!).Select(s => s.Frontmatter.Name).ToList();
            Assert.That(names, Does.Not.Contain("model-doc-ops"), "kind=" + kind);
        }
    }

    [Test]
    public void SkillMounts_ViewScreenshot_MountedForViewOnly()
    {
        var viewNames = SkillMounts.For(ExpertKind.View, null!).Select(s => s.Frontmatter.Name).ToList();
        Assert.That(viewNames, Does.Contain("view-screenshot"));
        foreach (var kind in new[]
                     { ExpertKind.Entity, ExpertKind.Service, ExpertKind.General, ExpertKind.Orchestrator })
        {
            var names = SkillMounts.For(kind, null!).Select(s => s.Frontmatter.Name).ToList();
            Assert.That(names, Does.Not.Contain("view-screenshot"), "kind=" + kind);
        }
    }
}