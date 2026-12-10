using System.Text;
using AppBoxClient;
using AppBoxCore;
using AppBoxDesign.CodeGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using PixUI;
using PixUI.CodeEditor.Roslyn;


namespace AppBoxDesign;

partial class DesignContext
{
    //统一AssemblyName,方便ModelProject InternalVisibleTo
    private const string DesignTimeServiceAssemblyName = "DesignTimeService";

    private const string MODEL_BASE_CODE =
        $"using System.Runtime.CompilerServices;[assembly: InternalsVisibleTo(\"{DesignTimeServiceAssemblyName}\")]";

    internal readonly RoslynWorkspace Workspace;

    /// <summary>
    /// 通用模型的虚拟工程标识
    /// </summary>
    internal readonly ProjectId ModelProjectId = ProjectId.CreateNewId();

    /// <summary>
    /// 用于Web的视图模型的虚拟工程标识
    /// </summary>
    internal readonly ProjectId ViewsProjectId = ProjectId.CreateNewId();

    /// <summary>
    /// 服务模型的通用虚拟工程标识
    /// </summary>
    internal readonly ProjectId ServiceBaseProjectId = ProjectId.CreateNewId();

    /// <summary>
    /// 服务代理虚拟工程标识号
    /// </summary>
    internal readonly ProjectId ServiceProxyProjectId = ProjectId.CreateNewId();

    /// <summary>
    /// 工作流模型的虚拟工程标识
    /// </summary>
    internal readonly ProjectId WorkflowProjectId = ProjectId.CreateNewId();

    private static readonly CSharpCompilationOptions DllCompilationOptions =
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithNullableContextOptions(NullableContextOptions.Enable);

    internal static readonly CSharpParseOptions ParseOptions =
        new CSharpParseOptions().WithLanguageVersion(LanguageVersion.CSharp12);

    internal static readonly CSharpParseOptions ServiceParseOptions =
        new CSharpParseOptions().WithLanguageVersion(LanguageVersion.CSharp12)
            .WithPreprocessorSymbols("__RUNTIME__", "__HOSTRUNTIME__");

    internal static readonly CSharpParseOptions ViewParseOptions =
        new CSharpParseOptions().WithLanguageVersion(LanguageVersion.CSharp12)
            .WithPreprocessorSymbols("__RUNTIME__");

    /// <summary>
    /// 初始化虚拟工程
    /// </summary>
    internal void InitWorkspace()
    {
        var modelProjectInfo = ProjectInfo.Create(ModelProjectId, VersionStamp.Create(),
            "ModelProject", "ModelProject", LanguageNames.CSharp, null, null,
            DllCompilationOptions, ParseOptions);
        var serviceProxyProjectInfo = ProjectInfo.Create(ServiceProxyProjectId, VersionStamp.Create(),
            "ServiceProxyProject", "ServiceProxyProject", LanguageNames.CSharp, null, null,
            DllCompilationOptions, ParseOptions);
        var viewsProjectInfo = ProjectInfo.Create(ViewsProjectId, VersionStamp.Create(),
            "ViewsProject", "ViewsProject", LanguageNames.CSharp, null, null,
            DllCompilationOptions, ParseOptions);
        var serviceBaseProjectInfo = ProjectInfo.Create(ServiceBaseProjectId, VersionStamp.Create(),
            "ServiceBaseProject", "ServiceBaseProject", LanguageNames.CSharp, null, null,
            DllCompilationOptions, ParseOptions);
        var workflowProjectInfo = ProjectInfo.Create(WorkflowProjectId, VersionStamp.Create(),
            "WorkflowProject", "WorkflowProject", LanguageNames.CSharp, null, null,
            DllCompilationOptions, ParseOptions);

        var newSolution = Workspace.CurrentSolution
                //通用模型工程
                .AddProject(modelProjectInfo)
                .AddMetadataReference(ModelProjectId, MetadataReferences.CoreLib)
                .AddMetadataReference(ModelProjectId, MetadataReferences.NetstandardLib)
                .AddMetadataReference(ModelProjectId, MetadataReferences.SystemRuntimeLib)
                .AddMetadataReference(ModelProjectId, MetadataReferences.SystemDataLib)
                .AddMetadataReference(ModelProjectId, MetadataReferences.AppBoxCoreLib)
                .AddDocument(DocumentId.CreateNewId(ModelProjectId), "ModelBase.cs", MODEL_BASE_CODE)
                //服务代理工程
                .AddProject(serviceProxyProjectInfo)
                .AddMetadataReference(ServiceProxyProjectId, MetadataReferences.CoreLib)
                .AddMetadataReference(ServiceProxyProjectId, MetadataReferences.NetstandardLib)
                .AddMetadataReference(ServiceProxyProjectId, MetadataReferences.SystemRuntimeLib)
                .AddMetadataReference(ServiceProxyProjectId, MetadataReferences.SystemJsonLib)
                .AddMetadataReference(ServiceProxyProjectId, MetadataReferences.SystemPrivateUriLib)
                .AddMetadataReference(ServiceProxyProjectId, MetadataReferences.SystemNetHttpLib)
                .AddMetadataReference(ServiceProxyProjectId, MetadataReferences.SystemNetHttpJsonLib)
                .AddMetadataReference(ServiceProxyProjectId, MetadataReferences.AppBoxCoreLib)
                .AddProjectReference(ServiceProxyProjectId, new ProjectReference(ModelProjectId))
                .AddDocument(DocumentId.CreateNewId(ServiceProxyProjectId), "ServiceBase.cs",
                    Resources.LoadString("DummyCode.ServiceProxyDummyCode.cs"))
                //服务通用基础工程
                .AddProject(serviceBaseProjectInfo)
                .AddMetadataReference(ServiceBaseProjectId, MetadataReferences.CoreLib)
                .AddMetadataReference(ServiceBaseProjectId, MetadataReferences.NetstandardLib)
                .AddMetadataReference(ServiceBaseProjectId, MetadataReferences.SystemRuntimeLib)
                .AddMetadataReference(ServiceBaseProjectId, MetadataReferences.SystemDataLib)
                .AddMetadataReference(ServiceBaseProjectId, MetadataReferences.AppBoxCoreLib)
                .AddProjectReference(ServiceBaseProjectId, new ProjectReference(ModelProjectId))
                .AddDocument(DocumentId.CreateNewId(ServiceBaseProjectId), "ServiceBase.cs",
                    Resources.LoadString("DummyCode.ServiceBaseDummyCode.cs"))
                //视图模型的工程
                .AddProject(viewsProjectInfo)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.CoreLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.NetstandardLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.SystemRuntimeLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.SystemCollectionsLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.SystemLinqLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.SystemLinqExpressionsLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.SystemJsonLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.SystemObjectModelLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.PixUILib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.PixUIDrawingLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.PixUIWidgetsLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.PixUIChainExtensionsLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.MaterialIconsLib)
                .AddMetadataReference(ViewsProjectId, MetadataReferences.LiveChartsCoreLib) //TODO: 根据需要
                .AddMetadataReference(ViewsProjectId, MetadataReferences.PixUILiveChartsLib) //TODO: 根据需要
                .AddMetadataReference(ViewsProjectId, MetadataReferences.PixUILiveChartsWidgetsLib) //TODO: 根据需要
                .AddMetadataReference(ViewsProjectId, MetadataReferences.AppBoxCoreLib)
                .AddProjectReference(ViewsProjectId, new ProjectReference(ModelProjectId))
                .AddProjectReference(ViewsProjectId, new ProjectReference(ServiceProxyProjectId))
                .AddProjectReference(ViewsProjectId, new ProjectReference(WorkflowProjectId))
                .AddDocument(DocumentId.CreateNewId(ViewsProjectId), "ViewBase.cs",
                    Resources.LoadString("DummyCode.ViewBaseDummyCode.cs"))
                .AddDocument(DocumentId.CreateNewId(ViewsProjectId), "GlobalUsing.cs",
                    CodeUtil.ViewGlobalUsings())
                //工作流模型的工程
                .AddProject(workflowProjectInfo)
                .AddMetadataReference(WorkflowProjectId, MetadataReferences.CoreLib)
                .AddMetadataReference(WorkflowProjectId, MetadataReferences.NetstandardLib)
                .AddMetadataReference(WorkflowProjectId, MetadataReferences.SystemRuntimeLib)
                .AddMetadataReference(WorkflowProjectId, MetadataReferences.SystemDataLib)
                .AddMetadataReference(WorkflowProjectId, MetadataReferences.AppBoxCoreLib)
                .AddProjectReference(WorkflowProjectId, new ProjectReference(ModelProjectId))
                .AddDocument(DocumentId.CreateNewId(WorkflowProjectId), "WorkflowBase.cs",
                    Resources.LoadString("DummyCode.WorkflowBaseDummyCode.cs"))
            ;

        if (!Workspace.TryApplyChanges(newSolution))
            throw new Exception("Can't init workspace");
    }

    #region ====Create/Update/Remove Document====

    /// <summary>
    /// Create model's roslyn document
    /// </summary>
    internal async ValueTask CreateModelDocumentAsync(ModelNode node, string? initSrcCode = null)
    {
        Solution? newSolution = null;
        var appName = node.AppNode.Model.Name;
        var model = node.Model;
        var docId = node.RoslynDocumentId;
        var docName = DocNameUtil.MakeModelDocName(model.Id); //使用模型标识作为文档名称

        switch (model.ModelType)
        {
            case ModelType.Entity:
            {
                var dummyCode = EntityCsGenerator.GenRuntimeCode(node);
                newSolution = Workspace.CurrentSolution.AddDocument(docId!, docName, dummyCode);

                //RxEntity虚拟代码生成
                var rxEntityCode = EntityCsGenerator.GenRxEntityCode(node);
                newSolution = newSolution.AddDocument(node.ExtRoslynDocumentId!, docName, rxEntityCode);
                break;
            }
            case ModelType.View:
            {
                var viewModel = (ViewModel)model;
                if (viewModel.ViewType == ViewModelType.PixUICodeView)
                {
                    var sourceCode = await MakeSourceText(initSrcCode, node);
                    newSolution = Workspace.CurrentSolution.AddDocument(docId!, docName, sourceCode);
                }
                else if (viewModel.ViewType == ViewModelType.PixUILiveView)
                {
                    //动态视图只需要简单生成虚拟代码
                    var sourceCode = $"namespace {appName}.Views; public sealed class {model.Name}: PixUI.Widget {{}}";
                    newSolution = Workspace.CurrentSolution.AddDocument(docId!, docName, sourceCode);
                }

                break;
            }
            case ModelType.Service:
            {
                //服务模型先创建虚拟项目
                CreateServiceProject(node.ServiceProjectId!, (ServiceModel)model, appName);

                var sourceCode = await MakeSourceText(initSrcCode, node);
                newSolution = Workspace.CurrentSolution.AddDocument(docId!, docName, sourceCode);

                //服务代理的代码生成
                var srcDoc = newSolution.GetDocument(docId)!;
                var proxyCode = await ServiceProxyGenerator.GenServiceProxyCode(srcDoc, appName, (ServiceModel)model);
                newSolution = newSolution.AddDocument(node.ExtRoslynDocumentId!, docName, proxyCode);
                break;
            }
            case ModelType.Permission:
            {
                //服务端代码生成
                var dummyCode = PermissionCodeGenerator.GenServerCode((PermissionModel)model, appName);
                newSolution = Workspace.CurrentSolution.AddDocument(docId!, docName, dummyCode);

                //客户端代码生成
                var clientCode = PermissionCodeGenerator.GenClientCode((PermissionModel)model, appName);
                newSolution = newSolution.AddDocument(node.ExtRoslynDocumentId!, docName, clientCode);
                break;
            }
            case ModelType.Enum:
            {
                var enumCode = EnumCodeGenerator.GenEnumCode((EnumModel)model, appName);
                newSolution = Workspace.CurrentSolution.AddDocument(docId!, docName, enumCode);
                break;
            }
            case ModelType.Workflow:
            {
                var workflowCode = WorkflowCodeGenerator.GenProxyCode(node);
                newSolution = Workspace.CurrentSolution.AddDocument(docId!, docName, workflowCode);
                break;
            }
        }

        if (newSolution != null)
        {
            if (!Workspace.TryApplyChanges(newSolution))
                throw new Exception($"Can't add roslyn document for: {model.Name}");
        }
    }

    private async Task<SourceText> MakeSourceText(string? initSrcCode, ModelNode node)
    {
        if (!string.IsNullOrEmpty(initSrcCode))
            return SourceText.From(initSrcCode);

        var tempFile = await LocalFileSystem.CreateTempFile(false);
        try
        {
            await DownloadSourceCode(tempFile.FileStream, node);
            tempFile.FileStream.Seek(0, SeekOrigin.Begin);

            return SourceText.From(tempFile.FileStream, Encoding.UTF8);
        }
        finally
        {
            await tempFile.Close();
            await LocalFileSystem.DeleteTempFile(tempFile.FilePath);
        }
    }

    /// <summary>
    /// 下载模型的代码，如果是已签出的先尝试从Staged中获取，最后从MetaStore获取
    /// </summary>
    internal async Task DownloadSourceCode(Stream toStream, ModelNode node)
    {
        if (node.IsCheckoutByMe) //已签出尝试从Staged中加载
        {
            try
            {
                await StagedService.DownloadCodeAsync(toStream, node.Model.Id);
            }
            catch (Exception)
            {
                // ignored
            }
        }

        if (toStream.Length == 0) //从MetaStore加载
            await MetaStoreService.DownloadModelCodeAsync(toStream, node.Model.Id);
    }

    /// <summary>
    /// 更新模型RoslynDocument，注意：服务模型也会更新，如不需要由调用者忽略
    /// </summary>
    internal ValueTask UpdateModelDocumentAsync(ModelNode node)
    {
        if (node.RoslynDocumentId == null)
            return ValueTask.CompletedTask;

        var appName = node.AppNode.Model.Name;
        var model = node.Model;
        var docId = node.RoslynDocumentId;

        Solution? newSolution = null;
        //TODO: others
        switch (model.ModelType)
        {
            case ModelType.Entity:
            {
                var sourceCode = EntityCsGenerator.GenRuntimeCode(node);
                newSolution = Workspace.CurrentSolution.WithDocumentText(docId, SourceText.From(sourceCode));

                //RxEntity虚拟代码生成
                var rxEntityCode = EntityCsGenerator.GenRxEntityCode(node);
                newSolution = newSolution.WithDocumentText(node.ExtRoslynDocumentId!, SourceText.From(rxEntityCode));
                break;
            }
            case ModelType.Enum:
            {
                var enumCode = EnumCodeGenerator.GenEnumCode((EnumModel)model, appName);
                newSolution = Workspace.CurrentSolution.WithDocumentText(docId, SourceText.From(enumCode));
                break;
            }
            case ModelType.Service:
            {
                throw new NotImplementedException("UpdateModelDocumentAsync with Service model");
                // var sourceCode = await MetaStore.Provider.LoadModelCodeAsync(model.Id);
                // newSolution = Workspace.CurrentSolution.WithDocumentText(docId, SourceText.From(sourceCode));
                //
                // // 更新代理类
                // var srcdoc = newSolution.GetDocument(docId)!;
                // var proxyCode = await ServiceProxyGenerator.GenServiceProxyCode(srcdoc, appName, (ServiceModel)model);
                // newSolution = newSolution.WithDocumentText(node.ExtRoslynDocumentId!, SourceText.From(proxyCode));
                // break;
            }
            case ModelType.Permission:
            {
                var dummyCode = PermissionCodeGenerator.GenServerCode((PermissionModel)model, appName);
                newSolution = Workspace.CurrentSolution.WithDocumentText(docId, SourceText.From(dummyCode));
                break;
            }
            case ModelType.Workflow:
            {
                var code = WorkflowCodeGenerator.GenProxyCode(node);
                newSolution = Workspace.CurrentSolution.WithDocumentText(docId, SourceText.From(code));
                break;
            }
        }

        if (newSolution != null)
        {
            if (!Workspace.TryApplyChanges(newSolution))
                Log.Warn("Cannot update roslyn document for: " + model.Name);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 仅用于保存服务模型时同步更新服务代理
    /// </summary>
    internal async ValueTask UpdateServiceProxyDocumentAsync(ModelNode node)
    {
        var appName = node.AppNode.Model.Name;
        var model = (ServiceModel)node.Model;
        var srcdoc = Workspace.CurrentSolution.GetDocument(node.RoslynDocumentId)!;
        var proxyCode = await ServiceProxyGenerator.GenServiceProxyCode(srcdoc, appName, model);
        var newSolution = Workspace.CurrentSolution.WithDocumentText(node.ExtRoslynDocumentId!,
            SourceText.From(proxyCode));
        if (!Workspace.TryApplyChanges(newSolution))
            Log.Warn("Cannot update service proxy document for: " + model.Name);
    }

    /// <summary>
    /// 用于删除表达式和删除模型时移除相应的RoslynDocument
    /// </summary>
    /// <remarks>
    /// 注意: 如果处于打开状态，则先关闭再移除
    /// </remarks>
    internal void RemoveDocument(DocumentId docId)
    {
        if (Workspace.IsDocumentOpen(docId))
            Workspace.CloseDocument(docId);

        var newSolution = Workspace.CurrentSolution.RemoveDocument(docId);
        if (!Workspace.TryApplyChanges(newSolution))
            Log.Warn($"Cannot remove roslyn document for: {docId}");
    }

    /// <summary>
    /// 删除节点时移除所有Roslyn相关
    /// </summary>
    internal void RemoveAllDocuments(ModelNode node)
    {
        if (node.RoslynDocumentId != null)
            RemoveDocument(node.RoslynDocumentId);
        if (node.ExtRoslynDocumentId != null)
            RemoveDocument(node.ExtRoslynDocumentId);
        if (node.ServiceProjectId != null) //注意：服务模型移除整个虚拟项目
            RemoveProject(node.ServiceProjectId);
    }

    #endregion

    #region ====Service & Expression Project=====

    /// <summary>
    /// 创建服务模型的虚拟项目，即一个服务模型对应一个虚拟项目
    /// </summary>
    private async void CreateServiceProject(ProjectId prjId, ServiceModel model, string appName)
    {
        var prjName = $"{appName}.{model.Name}";

        var serviceProjectInfo = ProjectInfo.Create(prjId, VersionStamp.Create(),
            prjName, DesignTimeServiceAssemblyName, LanguageNames.CSharp, null, null,
            DllCompilationOptions, ServiceParseOptions);

        var deps = new List<MetadataReference> //设计时不加入AppBoxStore引用
        {
            MetadataReferences.CoreLib,
            MetadataReferences.NetstandardLib,
            MetadataReferences.SystemRuntimeLib,
            MetadataReferences.SystemLinqLib,
            MetadataReferences.SystemDataLib,
            MetadataReferences.SystemCollectionsLib,
            MetadataReferences.SystemJsonLib,
            MetadataReferences.SystemPrivateUriLib,
            MetadataReferences.SystemNetHttpLib,
            MetadataReferences.SystemNetHttpJsonLib,
            MetadataReferences.AppBoxCoreLib, //需要解析一些类型
        };

        if (model.HasDependency) //添加其他引用
        {
            foreach (var dependency in model.Dependencies!)
            {
                var metadataReference =
                    await MetadataReferences.TryGet(dependency.Type, dependency.AssemblyName, appName);
                deps.Add(metadataReference);
            }
        }

        var newSolution = Workspace.CurrentSolution
                .AddProject(serviceProjectInfo)
                .AddMetadataReferences(prjId, deps)
                .AddProjectReference(prjId, new ProjectReference(ModelProjectId))
                .AddProjectReference(prjId, new ProjectReference(ServiceBaseProjectId))
                .AddProjectReference(prjId, new ProjectReference(ServiceProxyProjectId))
                .AddProjectReference(prjId, new ProjectReference(WorkflowProjectId))
                .AddDocument(DocumentId.CreateNewId(prjId), "GlobalUsing.cs", CodeUtil.ServiceGlobalUsings())
            ;

        if (!Workspace.TryApplyChanges(newSolution))
            Log.Warn("Cannot create service project.");
    }

    /// <summary>
    /// 创建表达式的虚拟项目
    /// </summary>
    internal void CreateExpressionProject(ProjectId prjId, DocumentId docId, string prjName, string? partialCode,
        ReferencedAppBoxProjects references = ReferencedAppBoxProjects.None)
    {
        var expressionProjectInfo = ProjectInfo.Create(prjId, VersionStamp.Create(),
            prjName, prjName, LanguageNames.CSharp, null, null,
            DllCompilationOptions, ParseOptions);

        var deps = new List<MetadataReference>
        {
            MetadataReferences.CoreLib,
            MetadataReferences.NetstandardLib,
            MetadataReferences.SystemRuntimeLib,
            MetadataReferences.SystemLinqLib,
            MetadataReferences.SystemDataLib,
            MetadataReferences.SystemCollectionsLib,
            MetadataReferences.SystemJsonLib,
            MetadataReferences.SystemPrivateUriLib,
            MetadataReferences.SystemNetHttpLib,
            MetadataReferences.SystemNetHttpJsonLib,
            MetadataReferences.AppBoxCoreLib, //需要解析一些类型
        };

        var globalUsings =
            "global using System;global using System.Linq;global using System.Collections.Generic;global using System.Threading.Tasks;global using AppBoxCore;";
        var newSolution = Workspace.CurrentSolution
            .AddProject(expressionProjectInfo)
            .AddMetadataReferences(prjId, deps)
            .AddDocument(DocumentId.CreateNewId(prjId), "GlobalUsing.cs", globalUsings)
            .AddDocument(docId, DocNameUtil.ExpressionDocName, string.Empty);
        if (references.HasFlag(ReferencedAppBoxProjects.Model))
            newSolution = newSolution.AddProjectReference(prjId, new ProjectReference(ModelProjectId));
        if (!string.IsNullOrEmpty(partialCode))
            newSolution = newSolution.AddDocument(DocumentId.CreateNewId(prjId), "Partial.cs", partialCode);

        if (!Workspace.TryApplyChanges(newSolution))
            Log.Warn("Cannot create expression project.");
    }

    internal void RemoveProject(ProjectId projectId)
    {
        var newSolution = Workspace.CurrentSolution.RemoveProject(projectId);
        if (!Workspace.TryApplyChanges(newSolution))
            Log.Warn("Cannot remove service project.");
    }

    #endregion

    #region ====MetadataReference====

    /// <summary>
    /// 给Project添加MetadataReference，用于设计时添加依赖项后更新
    /// </summary>
    internal async void AddMetadataReference(ProjectId serviceProjectId, ModelDependencyType type,
        string asmName, string? appName = null)
    {
        var metadataReference = await MetadataReferences.TryGet(type, asmName, appName);
        var newSolution = Workspace.CurrentSolution.AddMetadataReference(serviceProjectId, metadataReference);
        if (!Workspace.TryApplyChanges(newSolution))
            Log.Warn("Cannot add service project reference.");
    }

    /// <summary>
    /// 给Project移除MetadataReference，用于设计时更新或删除依赖后更新
    /// </summary>
    internal async void RemoveMetadataReference(ProjectId serviceProjectId, ModelDependencyType type,
        string asmName, string? appName = null)
    {
        var metadataReference = await MetadataReferences.TryGet(type, asmName, appName);
        var newSolution = Workspace.CurrentSolution.RemoveMetadataReference(serviceProjectId, metadataReference);
        if (!Workspace.TryApplyChanges(newSolution))
            Log.Warn("Cannot remove service project reference.");
    }

    #endregion

    #region ====Get Symbol Methods====

    /// <summary>
    /// 根据指定的模型类型及标识号获取相应的虚拟类的类型
    /// </summary>
    internal async Task<INamedTypeSymbol?> GetModelSymbolAsync(ModelNode modelNode)
    {
        var modelId = modelNode.Model.Id;
        var modelName = modelNode.Model.Name;
        var doc = Workspace.CurrentSolution.GetDocument(modelNode.RoslynDocumentId);
        if (doc == null)
            return null;

        var syntaxRootNode = await doc.GetSyntaxRootAsync();
        var semanticModel = await doc.GetSemanticModelAsync();

        if (modelId.Type != ModelType.Enum)
        {
            var classDeclaration = syntaxRootNode!
                .DescendantNodes()
                .OfType<ClassDeclarationSyntax>()
                .Single(c => c.Identifier.ValueText == modelName);
            return semanticModel.GetDeclaredSymbol(classDeclaration);
        }

        //枚举类型区别处理
        var enumDeclaration = syntaxRootNode!
            .DescendantNodes()
            .OfType<EnumDeclarationSyntax>()
            .Single(e => e.Identifier.ValueText == modelName);
        return semanticModel.GetDeclaredSymbol(enumDeclaration);
    }

    /// <summary>
    /// 根据实体成员的名称获取相应的虚拟实体类的PropertySymbol
    /// </summary>
    internal async Task<IPropertySymbol?> GetEntityMemberSymbolAsync(ModelNode modelNode, string memberName)
    {
        var modelSymbol = await GetModelSymbolAsync(modelNode);
        if (modelSymbol == null) return null;

        return modelSymbol.GetMembers(memberName).SingleOrDefault() as IPropertySymbol;
    }

    /// <summary>
    /// 根据服务方法的名称获取相应的服务类的MethodSymbol
    /// </summary>
    internal async Task<IMethodSymbol?> GetServiceMethodSymbolAsync(ModelNode modelNode, string methodName)
    {
        var modelSymbol = await GetModelSymbolAsync(modelNode);
        if (modelSymbol == null) return null;

        return modelSymbol.GetMembers(methodName).FirstOrDefault() as IMethodSymbol;
    }

    /// <summary>
    /// 根据枚举项名称获取相应的类型
    /// </summary>
    internal async Task<IFieldSymbol?> GetEnumItemSymbolAsync(ModelNode modelNode, string enumItemName)
    {
        var modelSymbol = await GetModelSymbolAsync(modelNode);
        if (modelSymbol == null) return null;

        return modelSymbol.GetMembers(enumItemName).FirstOrDefault() as IFieldSymbol;
    }

    #endregion

    #region ====Debug Methods====

    internal async void DumpAllProjectErrors()
    {
        await DumpProjectErrors(ModelProjectId);
        await DumpProjectErrors(ServiceBaseProjectId);
        await DumpProjectErrors(ServiceProxyProjectId);
        await DumpProjectErrors(ViewsProjectId);
        await DumpProjectErrors(WorkflowProjectId);
    }

    private async Task DumpProjectErrors(ProjectId projectId)
    {
        var project = Workspace.CurrentSolution.GetProject(projectId);
        var cu = await project!.GetCompilationAsync();
        var errors = cu!.GetDiagnostics();
        foreach (var err in errors)
        {
            if (err.Severity == DiagnosticSeverity.Error)
            {
                var modelName = string.Empty;
                var filePath = err.Location.SourceTree?.FilePath;
                if (filePath != null)
                {
                    var modelId = DocNameUtil.TryGetModelIdFromDocName(filePath);
                    if (modelId != null)
                    {
                        var modelNode = DesignTree.FindModelNode(modelId.Value);
                        if (modelNode != null)
                            modelName = $"{modelNode.AppNode.Label}.{modelNode.Label}";
                    }
                }

                Console.WriteLine($"项目[{project.Name}][{modelName}]存在错误: {err}");
            }
        }
    }

    #endregion

    /// <summary>
    /// 表达式项目需要引用的AppBox虚拟项目
    /// </summary>
    [Flags]
    public enum ReferencedAppBoxProjects
    {
        None = 0,
        Model = 1,
        ServiceSync = 2,
        ServiceAsync = 4,
        Workflow = 8,
    }
}