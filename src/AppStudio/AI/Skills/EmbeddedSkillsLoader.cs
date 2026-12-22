using Microsoft.Agents.AI;

namespace AppBoxDesign.AI;

internal static class EmbeddedSkillsLoader
{
    internal const string SkillsResourcePrefix = "AppBoxDesign.AI.Skills.";

    /// <summary>PixUI界面专家技能包：包目录为pixui-expert(SKILL.md frontmatter名同此)，csproj以Link嵌入至SkillsResourcePrefix下；SDK生成的清单资源名会把连字符净化为下划线，资源目录名实为pixui_expert——本常量即LoadSkills按名筛选所用的资源侧名称</summary>
    internal const string PixUiExpertSkillName = "pixui_expert";

    /// <summary>枚举嵌入技能；指定skillName时仅返回该技能(按目录名Ordinal匹配)，未找到即抛——打包回归在构建专家时立即暴露</summary>
    internal static IEnumerable<AgentSkill> LoadSkills(string? skillName = null)
    {
        var assembly = typeof(EmbeddedSkillsLoader).Assembly;
        var skillFileNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var resourceFileNames = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(SkillsResourcePrefix, StringComparison.Ordinal))
                continue;
            var path = resourceName[SkillsResourcePrefix.Length..];
            var separatorIndex = path.IndexOf('.');
            if (separatorIndex <= 0)
                continue;
            var candidateName = path[..separatorIndex];
            var resourcePath = path[(separatorIndex + 1)..];
            if (resourcePath.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                skillFileNames[candidateName] = resourceName;
                continue;
            }

            if (!resourceFileNames.TryGetValue(candidateName, out var resources))
                resourceFileNames[candidateName] = resources = [];
            resources.Add(resourceName);
        }

        if (skillFileNames.Count == 0)
            throw new InvalidOperationException(
                $"No embedded skills found. Resource names must start with '{SkillsResourcePrefix}'.");

        if (skillName is not null && !skillFileNames.ContainsKey(skillName))
            throw new InvalidOperationException(
                $"Embedded skill '{skillName}' not found. Available: {string.Join(", ", skillFileNames.Keys.Order(StringComparer.Ordinal))}.");

        foreach (var (candidateName, skillFileName) in skillFileNames)
        {
            if (skillName is not null && !string.Equals(candidateName, skillName, StringComparison.Ordinal))
                continue;
            var skillResources = new List<EmbeddedSkillResource>();
            if (resourceFileNames.TryGetValue(candidateName, out var resources))
            {
                foreach (var resourceName in resources)
                    skillResources.Add(new EmbeddedSkillResource(resourceName));
            }

            yield return new EmbeddedSkill(skillFileName, skillResources);
        }
    }

    internal static string GetSkillName(string resourceName)
    {
        var path = resourceName[SkillsResourcePrefix.Length..];
        var separatorIndex = path.IndexOf('.');
        return separatorIndex > 0 ? path[..separatorIndex] : path;
    }

    internal static string GetResourceDisplayName(string resourceName)
    {
        var path = resourceName[SkillsResourcePrefix.Length..];
        var separatorIndex = path.IndexOf('.');
        if (separatorIndex >= 0)
            path = path[(separatorIndex + 1)..];
        var lastDot = path.LastIndexOf('.');
        return lastDot > 0
            ? string.Concat(path[..lastDot].Replace('.', '/'), path[lastDot..])
            : path;
    }
}
