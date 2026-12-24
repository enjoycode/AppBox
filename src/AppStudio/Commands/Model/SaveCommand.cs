using PixUI;

namespace AppBoxDesign;

internal sealed class SaveCommand : DesignCommand
{
    public SaveCommand(DesignContext context) : base(context) { }

    public async void Execute()
    {
        try
        {
            var designer = DesignStore.ActiveDesigner;
            if (designer == null) return;

            await designer.SaveAsync();
            Context.HostWindow.NotifySuccess( "保存成功");
        }
        catch (Exception ex)
        {
            Context.HostWindow.NotifyError( $"保存失败: {ex.Message}");
        }
    }
}