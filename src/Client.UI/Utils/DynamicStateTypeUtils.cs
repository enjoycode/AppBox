using AppBoxCore;
using PixUI.Dynamic;
using PixUI.Live;

namespace AppBoxClient.Utils;

internal static class DynamicStateTypeUtils
{
    public static LiveStateType ToDynamicStateType(this DataType flag) => (flag & DataType.TypeMask) switch
    {
        DataType.String => LiveStateType.String,
        DataType.Int => LiveStateType.Int,
        DataType.DateTime => LiveStateType.DateTime,
        DataType.Float => LiveStateType.Float,
        DataType.Double => LiveStateType.Double,
        _ => throw new NotImplementedException(),
    };
}