using System.Reflection;
using System.Runtime.Loader;

namespace AppBoxDesign;

/// <summary>
/// 视图临时编译程序集加载器(可回收ALC)：嵌入预览(DesktopPreviewer)与AI无头截图(ViewScreenshot)共用。
/// 可卸载前提：预览widget/截图无头窗口已Dispose且对程序集类型的引用已解除，Unload()后经GC回收。
/// </summary>
internal sealed class ViewAssemblyLoader : AssemblyLoadContext
{
    public ViewAssemblyLoader() : base(true) { } //collectible：支持Unload回收临时程序集

    public Assembly LoadViewAssembly(byte[] asmData)
    {
        if (asmData == null)
            throw new ArgumentNullException(nameof(asmData));

        using var oms = new MemoryStream(asmData);
        return LoadFromStream(oms);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
#if DEBUG
        Console.WriteLine($"ViewAssemblyLoader.Load: {assemblyName.Name}");
#endif
        //目前实现是所有依赖的其他模型已经打包入预览用的程序集
        return null;
    }
}