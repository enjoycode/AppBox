using AppBoxDesign.AI;
using NUnit.Framework;

namespace Tests.AI;

/// <summary>
/// DocSyntax方法签名扫描的L0纯函数测试(真LLM与DesignContext不参与)：
/// 签名完整性(修饰符/返回类型/泛型/多行参数列表压单行)、空文档占位、伪代码语法错误容忍。
/// </summary>
[TestFixture]
internal class DocSyntaxTest
{
    [Test]
    public void MethodSignatures_ExtractsFullSignatures()
    {
        const string code = """
                            public sealed class ProductService
                            {
                                // 注释行：public Fake()
                                public async Task<List<Product>> GetProductsAsync(string keyword)
                                {
                                    return null;
                                }

                                public Task SaveProduct(
                                    Product product,
                                    bool isNew = false)
                                {
                                    return null;
                                }
                            }
                            """;
        var result = DocSyntax.MethodSignatures(code);
        Assert.That(result, Does.Contain("public async Task<List<Product>> GetProductsAsync(string keyword);"));
        Assert.That(result, Does.Contain("public Task SaveProduct(Product product, bool isNew = false);"));
        Assert.That(result, Does.Not.Contain("Fake"));
        Assert.That(result.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries),
            Has.Length.EqualTo(2));
    }

    [Test]
    public void MethodSignatures_NoMethods_ReturnsPlaceholder()
    {
        const string code = "public sealed class EmptyService { }";
        Assert.That(DocSyntax.MethodSignatures(code), Is.EqualTo("(no methods)"));
    }

    [Test]
    public void MethodSignatures_BrokenSyntax_Tolerated()
    {
        const string code = "public sealed class Broken { public Task Foo( { ";
        Assert.DoesNotThrow(() => DocSyntax.MethodSignatures(code));
    }
}