using AppBoxCore;
using PixUI.Dynamic;
using PixUI.Live;

namespace AppBoxClient.Dynamic.Events;

/// <summary>
/// 视图参数的来源
/// </summary>
public interface IViewParameterSource : IBinSerializable
{
    string TypeName { get; }

    ValueTask Run(ILiveContext current, ILiveContext target, string targetName);
}