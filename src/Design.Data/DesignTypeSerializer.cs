using AppBoxCore;
using AppBoxDesign.Debugging;

namespace AppBoxDesign;

using static TypeSerializer;

/// <summary>
/// 设计时序列化注册
/// </summary>
public static class DesignTypeSerializer
{
    private static readonly object Sync = new();
    private static bool _registered; //注册完成标志（lock保护：仅成功注册后置位）

    /// <summary>
    /// 注册设计时序列化类型（幂等）：DesignContext/DesignService/测试等静态构造入口各自调用，
    /// 同进程仅首次实际注册，其余直接返回；
    /// 注册失败（如类型冲突）时不置位标志并原样抛出——保持快速失败，下次调用可重试
    /// </summary>
    public static void Register()
    {
        lock (Sync)
        {
            if (_registered)
                return;
            DoRegister();
            _registered = true;
        }
    }

    private static void DoRegister()
    {
        RegisterKnownType<DataStoreModel>(PayloadType.DataStoreModel);
        RegisterKnownType<ApplicationModel>(PayloadType.ApplicationModel);
        RegisterKnownType<ModelFolder>(PayloadType.ModelFolder);
        RegisterPolymorphicType<ModelBase>(PayloadType.ModelBase);
        RegisterKnownType<EntityModel>(PayloadType.EntityModel);
        RegisterKnownType<ServiceModel>(PayloadType.ServiceModel);
        RegisterKnownType<ViewModel>(PayloadType.ViewModel);
        RegisterKnownType<PermissionModel>(PayloadType.PermissionModel);
        RegisterKnownType<ReportModel>(PayloadType.ReportModel);
        RegisterKnownType<EnumModel>(PayloadType.EnumModel);
        RegisterKnownType<WorkflowModel>(PayloadType.WorkflowModel);
        RegisterKnownType<CheckoutInfo>(PayloadType.CheckoutInfo);
        RegisterKnownType<CheckoutResult>(PayloadType.CheckoutResult);
        RegisterKnownType<PublishPackage>(PayloadType.PublishPackage);
        RegisterKnownType<DebugEventArgs>(PayloadType.DebugEventArgs);
        RegisterKnownType<DebugStartRequest>(PayloadType.DebugStartRequest);
    }
}