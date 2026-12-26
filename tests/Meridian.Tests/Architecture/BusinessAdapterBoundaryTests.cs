using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Meridian.Tests.Architecture;

/// <summary>
/// Application also wires adapters. Protect the business features from vendor imports,
/// including unused directives that leave no assembly reference.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class BusinessAdapterBoundaryTests
{
    // Delete an entry with its import. Neither a moved import nor an assembly-wide
    // "global using" in the same file inherits the exception.
    private static readonly string[] ExistingImports =
    [
        "Meridian.Application/SecurityMaster/EdgarIngestOrchestrator.cs: using Meridian.Infrastructure.Adapters.Edgar;",
        "Meridian.Application/SecurityMaster/NullSecurityMasterServices.cs: using Meridian.Infrastructure.Adapters.Polygon;",
        "Meridian.Application/SecurityMaster/PolygonAdmission.cs: using Meridian.Infrastructure.Adapters.Polygon;",
        "Meridian.Application/SecurityMaster/SecurityMasterService.cs: using Meridian.Infrastructure.Adapters.Polygon;",
    ];

    private static readonly string[] ApplicationFeatures =
    [
        "Accounting", "DirectLending", "EntityMaster", "FixedIncome", "FundStructure", "Reconciliation", "SecurityMaster"
    ];

    [Theory]
    [InlineData("Debug")]
    [InlineData("Release")]
    public async Task BusinessFeatures_DoNotAcquireNewVendorDependencies(string configuration)
    {
        var source = ProjectReferenceGraph.SourceDirectory;
        var stale = ExistingImports.ToList();
        var violations = new List<string>();
        foreach (var project in new[] { "Meridian.Application", "Meridian.Instruments", "Meridian.Strategies", "Meridian.FinancialOperations" })
        {
            var projectFile = Path.Combine(source, project, project + ".csproj");
            var inputs = await ProjectReferenceGraph.ReadCSharpInputsAsync(projectFile, configuration);
            Assert.NotEmpty(inputs.Files);
            var options = CSharpParseOptions.Default.WithPreprocessorSymbols(inputs.Symbols);
            var trees = inputs.Files.Select(file => CSharpSyntaxTree.ParseText(
                File.ReadAllText(file), options, Path.GetRelativePath(source, file).Replace('\\', '/')));
            var globals = CSharpSyntaxTree.ParseText(inputs.GlobalUsings, options, $"{project}/{project}.csproj");
            foreach (var reference in VendorReferences(trees.Append(globals)))
            {
                // Consume each exception once. A duplicate is still a new dependency.
                if (!stale.Remove(reference))
                    violations.Add($"New vendor dependency in {reference}");
            }
        }

        violations.AddRange(stale.Select(reference => $"Remove stale exception for {reference}"));
        if (violations.Count > 0)
            Assert.Fail($"Vendor imports ({configuration}){Environment.NewLine}" +
                string.Join(Environment.NewLine, violations.Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("DEBUG", "global using Provider = global::Meridian.Infrastructure.Adapters.Polygon;")]
    [InlineData("RELEASE", "using static Meridian.Infrastructure.Adapters.Edgar.EdgarReferenceDataProvider;")]
    public void Detector_RejectsConditionalImportsAndQualifiedUsesButAllowsCoreAndComposition(
        string configuration, string expected)
    {
        const string feature = "Meridian.Application/SecurityMaster/Example.cs";
        const string composition = "Meridian.Application/Composition/Example.cs";
        var options = CSharpParseOptions.Default.WithPreprocessorSymbols(configuration, "NET10_0_OR_GREATER");
        var business = CSharpSyntaxTree.ParseText("""
            #if DEBUG && NET10_0_OR_GREATER
            global using Provider = global::Meridian.Infrastructure.Adapters.Polygon;
            #elif RELEASE
            using static Meridian.Infrastructure.Adapters.Edgar.EdgarReferenceDataProvider;
            #endif
            using Meridian.Infrastructure.Adapters.Core;
            using Meridian.Infrastructure.Adapters.Core.SymbolResolution;
            // using Meridian.Infrastructure.Adapters.Comment;
            namespace Meridian.Application.SecurityMaster
            {
                using Infrastructure.Adapters.Edgar;
                class Example
                {
                    const string Text = "Meridian.Infrastructure.Adapters.Literal";
                    Infra.Adapters.Polygon.IPolygonCorporateActionFetcher client;
                }
            }
            """, options, feature);
        var wiring = CSharpSyntaxTree.ParseText("""
            global using Infra = Meridian.Infrastructure;
            global using Meridian.Infrastructure.Adapters.Edgar;
            using Meridian.Infrastructure.Adapters.Polygon;
            """, options, composition);

        Assert.Equal([
            $"{feature}: {expected}",
            $"{feature}: using Infrastructure.Adapters.Edgar;",
            $"{feature}: Infra.Adapters.Polygon",
            $"{composition}: global using Meridian.Infrastructure.Adapters.Edgar;"
        ], VendorReferences([business, wiring]));
    }

    private static IEnumerable<string> VendorReferences(IEnumerable<SyntaxTree> trees)
    {
        // Bind just the adapter namespace. This recognizes relative names and aliases,
        // while leaving unrelated namespaces named Adapters alone.
        var compilation = CSharpCompilation.Create("Boundary", trees, [
            MetadataReference.CreateFromFile(typeof(Meridian.Infrastructure.Adapters.Core.ProviderTemplate).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Meridian.Infrastructure.IMarketDataClient).Assembly.Location)
        ]);
        foreach (var tree in compilation.SyntaxTrees)
        {
            var path = tree.FilePath;
            var feature = !path.StartsWith("Meridian.Application/", StringComparison.Ordinal)
                || path.IndexOf('/', "Meridian.Application/".Length) < 0
                || ApplicationFeatures.Any(folder => path.StartsWith($"Meridian.Application/{folder}/", StringComparison.Ordinal));
            var model = compilation.GetSemanticModel(tree);
            foreach (var name in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (name.Identifier.ValueText != "Adapters")
                    continue;

                var directive = name.FirstAncestorOrSelf<UsingDirectiveSyntax>();
                if (!feature && directive?.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) != true)
                    continue;

                if (model.GetSymbolInfo(name).Symbol is not INamespaceSymbol ns ||
                    ns.ToDisplayString() != "Meridian.Infrastructure.Adapters")
                    continue;

                var dot = name.Identifier.GetNextToken();
                if (dot.IsKind(SyntaxKind.DotToken) && dot.GetNextToken().ValueText == "Core")
                    continue;

                yield return $"{path}: {directive?.ToString() ?? name.Parent?.Parent?.ToString()}";
            }
        }
    }
}
