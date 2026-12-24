using Microsoft.CodeAnalysis;
using PixUI;
using PixUI.CodeEditor;

namespace AppBoxDesign;

/// <summary>
/// 用于代码编辑器内重命名
/// </summary>
/// <remarks>
/// 1.Symbol是服务模型类或服务方法,需要走重命名模型的流程
/// 2.Symbol是局部变量或方法参数或非服务方法,走简化流程
/// </remarks>
internal static class RenameSymbol
{
    internal static async Task Execute(DesignContext context, TextEditor editor, DocumentId docId, int position)
    {
        var doc = context.Workspace.CurrentSolution.GetDocument(docId);
        if (doc == null)
            return;

        var symbol = await doc.GetSymbolAtPosition(position);
        if (symbol?.Locations.IsDefaultOrEmpty != false)
            return;

        //只处理有源码的
        if (!symbol.Locations[0].IsInSource) return;
        var loc = symbol.Locations[0];
        //先判断是否在同一文件内
        if (loc.SourceTree!.FilePath != doc.Name)
            return;
        //是否在表达式编辑器内(表达式编辑器禁止重命名除LocalSymbol以外的)
        var isExpressionEditor = doc.Name == DocNameUtil.ExpressionDocName;

        var dlgTitle = string.Empty;
        var canRename = false;
        if (symbol is ILocalSymbol)
        {
            canRename = true;
            dlgTitle = "Rename Local Variable";
        }
        else if (symbol is IParameterSymbol)
        {
            if (!isExpressionEditor)
            {
                dlgTitle = "Rename Parameter";
                canRename = true;
            }
        }
        else
        {
            context.HostWindow.NotifyError( $"暂未实现: {symbol.GetType().Name}");
        }

        if (!canRename)
            return;

        //Show rename dialog and run rename
        var dlg = new RenameDialog(context.HostWindow, dlgTitle, symbol.Name);
        var dlgResult = await dlg.ShowAsync();
        if (dlgResult != DialogResult.OK) return;

        await RenameService.RenameSymbolAsync(context, symbol, editor, dlg.OldName, dlg.NewName);
    }
}