using System.ComponentModel;

namespace AppBoxDesign.AI;

internal static class CodeTools
{
    [Description("读取模型的源码, 返回带行号(从1开始)的文本, 默认从头读取最多2000行, 上限5000行")]
    public static string ReadModelCode(
        [Description("模型全名, eg: `sys.Views.DemoView` ")]
        string modelName, 
        [Description("起始行号, **从1开始** (1-based)")]
        int offset = 1, 
        [Description("最多返回的行数, 默认 `2000`, 最大 `5000`")]
        int limit = 2000)
    {
        //"L1: namespace AppBoxDesign.AI;\nL2: \n"
        throw new NotImplementedException();
    }

    public static void WriteModelCode(string modelName, string diff)
    {
        throw new NotImplementedException();
    }
}