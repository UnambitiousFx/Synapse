using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Generator.Tests;

[TestSubject(typeof(SynapseGenerator))]
public sealed class GeneratorEventNameTests
{
    private const string Usings = "using UnambitiousFx.Synapse.Abstractions;\n";

    [Theory]
    [InlineData("[EventName(\"shared\")]", "[EventName(\"shared\")]")]
    [InlineData("[EventName(\"shared\")]", "[EventAlias(\"shared\")]")]
    [InlineData("[EventAlias(\"shared\")]", "[EventName(\"other\"), EventAlias(\"shared\")]")]
    public void Generate_WithANameSharedByTwoEvents_ReportsMdg020OnEachDeclaration(string first, string second)
    {
        // Arrange (Given)
        var source = $"{Usings}{first} public sealed record First : IEvent;\n{second} public sealed record Second : IEvent;";

        // Act (When)
        var duplicates = Run(Compile("App", source));

        // Assert (Then)
        Assert.Equal(2, duplicates.Length);
        Assert.All(duplicates, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        Assert.All(duplicates, d => Assert.NotEqual(Location.None, d.Location));
        Assert.Contains("'shared'", duplicates[0].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'First', 'Second'", duplicates[0].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithDistinctNamesOrTheSameNameTwiceOnOneEvent_ReportsNothing()
    {
        // Arrange (Given)
        const string source = Usings +
                              """
                              [EventName("first"), EventAlias("first"), EventAlias("old-first")]
                              public sealed record First : IEvent;
                              [EventName("First")]
                              public sealed record Second : IEvent;
                              public sealed record Third : IEvent;
                              """;

        // Act & Assert (When/Then)
        Assert.Empty(Run(Compile("App", source)));
    }

    [Fact]
    public void Generate_WithANameAlsoUsedInAReferencedAssembly_ReportsMdg020()
    {
        // Arrange (Given)
        using var library = new MemoryStream();
        Assert.True(Compile("Library", Usings + "[EventName(\"shared\")] public sealed record Theirs : IEvent;")
            .Emit(library, cancellationToken: TestContext.Current.CancellationToken).Success);
        var app = Compile("App", Usings + "[EventName(\"shared\")] public sealed record Ours : IEvent;",
            MetadataReference.CreateFromImage(library.ToArray()));

        // Act (When)
        var duplicates = Run(app);

        // Assert (Then) — on the only declaration this compilation can point at
        var duplicate = Assert.Single(duplicates);
        Assert.NotEqual(Location.None, duplicate.Location);
        Assert.Contains("'Theirs'", duplicate.GetMessage(), StringComparison.Ordinal);
    }

    private static CSharpCompilation Compile(string name, string source, params MetadataReference[] references)
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(IEvent).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create(name,
            [CSharpSyntaxTree.ParseText(source, path: $"{name}.cs")],
            [.. platform, .. references],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static Diagnostic[] Run(CSharpCompilation compilation)
    {
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var result = CSharpGeneratorDriver.Create(new SynapseGenerator()).RunGenerators(compilation).GetRunResult();
        return result.Diagnostics.Where(d => d.Id == "MDG020").ToArray();
    }
}
