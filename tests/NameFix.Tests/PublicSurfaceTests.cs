using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NameFix.Tests;

public class PublicSurfaceTests
{
    const string Source = """
        public class Dto
        {
            public string strName { get; set; } = "";
            protected int counter;
            internal int hidden;
            private int count;

            public void run(int someArg)
            {
                int localValue = someArg;
                void helper(int x) { }
                helper(localValue);
            }

            private void work(int privateArg) { }
        }

        internal class Hidden
        {
            public int shownButInternalType { get; set; }
            public void callMe(int argOfInternal) { }
        }

        internal interface IAction
        {
            string doIt();
        }

        public record Person(string name);
        """;

    static readonly Lazy<(SemanticModel Model, SyntaxNode Root)> Compiled = new(() =>
    {
        var tree = CSharpSyntaxTree.ParseText(Source);
        var compilation = CSharpCompilation.Create("t", [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return (compilation.GetSemanticModel(tree), tree.GetRoot());
    });

    static ISymbol Declared(string name)
    {
        var (model, root) = Compiled.Value;
        foreach (var node in root.DescendantNodes())
        {
            var symbol = model.GetDeclaredSymbol(node);
            if (symbol?.Name == name) return symbol;
        }
        throw new InvalidOperationException($"No declaration named {name}.");
    }

    [Theory]
    [InlineData("strName")]
    [InlineData("counter")]
    [InlineData("run")]
    [InlineData("someArg")]
    [InlineData("Dto")]
    // Declared public inside an internal type: serializers and reflection still see it by name.
    [InlineData("shownButInternalType")]
    // A record's positional parameter is also a public property.
    [InlineData("name")]
    public void Public_names_are_left_alone(string name) =>
        Assert.True(Runner.IsPublicSurface(Declared(name)));

    [Theory]
    [InlineData("hidden")]
    [InlineData("count")]
    [InlineData("localValue")]
    [InlineData("helper")]
    [InlineData("x")]
    [InlineData("work")]
    [InlineData("privateArg")]
    [InlineData("Hidden")]
    // Methods of internal types: no serializer reads them and only the solution can call them.
    [InlineData("callMe")]
    [InlineData("argOfInternal")]
    [InlineData("doIt")]
    public void Names_only_visible_inside_the_solution_are_renamed(string name) =>
        Assert.False(Runner.IsPublicSurface(Declared(name)));
}
