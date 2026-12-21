using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AppBoxDesign.AI;

/// <summary>
/// 技能参数编组器：经AgentClassSkill基构造接入全部技能包。
/// 背景：部分本地模型(如Qwen GGUF系)会把run_skill_script的arguments双重编码为JSON字符串，
/// 而MAF默认marshaler只接受JSON对象并直接抛 InvalidOperationException
/// (见microsoft/agent-framework#7989——官方立场：框架不自动修复畸形参数，应用侧经自定义marshaler归一化)。
/// 本实现对字符串参数先解一层JSON再按默认对象语义处理；其余非对象参数仍抛出。
/// </summary>
internal static class SkillArguments
{
    /// <summary>宽容参数编组：null/Undefined回空参数；String解一层；Object按默认语义转字典</summary>
    public static AIFunctionArguments Lenient(JsonElement? arguments)
    {
        if (arguments is not { } el || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return new AIFunctionArguments();

        //部分本地模型把参数对象编码成字符串双重下发，此处解一层再按对象处理
        if (el.ValueKind == JsonValueKind.String)
        {
            try
            {
                el = JsonSerializer.Deserialize<JsonElement>(el.GetString()!);
            }
            catch (JsonException e)
            {
                throw new InvalidOperationException("Skill arguments are not valid JSON: " + e.Message, e);
            }
        }

        if (el.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"Skill arguments expect a JSON object, received {el.ValueKind}.");

        var dict = new Dictionary<string, object?>();
        foreach (var p in el.EnumerateObject())
            dict[p.Name] = p.Value;

        return new AIFunctionArguments(dict);
    }
}