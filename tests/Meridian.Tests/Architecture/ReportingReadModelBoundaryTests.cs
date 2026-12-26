using FluentAssertions;
using Meridian.Reporting.ReadModels;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Architecture;

public sealed class ReportingReadModelBoundaryTests
{
    [Theory]
    [InlineData("Debug")]
    [InlineData("Release")]
    public async Task ReaderProject_DoesNotReferenceWorkstationHostOrProviderImplementations(string configuration)
    {
        var repositoryRoot = FindRepositoryRoot();
        var forbiddenProjects = new[]
        {
            "Meridian.Ui.Shared", "Meridian.Ui.Services", "Meridian.Application", "Meridian.Infrastructure", "Meridian.Wpf"
        }.Select(name => Path.Combine(repositoryRoot, "src", name, name + ".csproj")).ToArray();

        // Evaluate all forbidden destinations in one traversal: compiled references
        // alone cannot detect an unused or imported ProjectReference.
        await ProjectReferenceGraph.AssertNoDependencyAsync(
            Path.Combine(repositoryRoot, "src", "Meridian.Reporting.ReadModels", "Meridian.Reporting.ReadModels.csproj"),
            forbiddenProjects,
            configuration);
    }

    [Theory]
    [InlineData(typeof(ReportingIncomeComparisonService))]
    [InlineData(typeof(ReportAccessQueryContext))]
    [InlineData(typeof(ReportAccessPolicyEvaluator))]
    [InlineData(typeof(LedgerDisposalTaxReadService))]
    [InlineData(typeof(LedgerReportingPartnersCapitalSource))]
    [InlineData(typeof(ReportingLedgerPopulationSnapshot))]
    [InlineData(typeof(ReportAmountBindingBuilder))]
    [InlineData(typeof(ReportPeriodRange))]
    [InlineData(typeof(ReportingCertifiedLedgerPresentationInput))]
    [InlineData(typeof(ReportingAuthoritativeSourceCapture))]
    [InlineData(typeof(ReportingAuthoritativeSourceCaptureIntent))]
    [InlineData(typeof(IReportingAuthoritativeSource))]
    [InlineData(typeof(ReportingAuthoritativeSourceUnavailableException))]
    public void LeafReader_IsOwnedByIndependentReportingAssemblyAndRetainsLegacyIdentity(Type reader)
    {
        reader.Assembly.GetName().Name.Should().Be("Meridian.Reporting.ReadModels");
        Type.GetType($"{reader.FullName}, Meridian.Ui.Shared", throwOnError: true).Should().Be(reader);
    }

    [Theory]
    [InlineData(typeof(ReportPackDocumentBuilder))]
    [InlineData(typeof(ReportPackDocument))]
    [InlineData(typeof(ReportPackFile))]
    [InlineData(typeof(ReportWriterGridValidation))]
    public void DocumentProjection_IsOwnedByTheIndependentReaderAssembly(Type reader)
        => reader.Assembly.GetName().Name.Should().Be("Meridian.Reporting.ReadModels");

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Unable to locate Meridian repository root from test output directory.");
    }

    [Fact]
    public void ReaderAssembly_DoesNotReferenceWorkstationHostOrProviderImplementations()
    {
        var dependencies = typeof(ReportingIncomeComparisonService).Assembly.GetReferencedAssemblies()
            .Select(assembly => assembly.Name).ToArray();

        dependencies.Should().NotContain("Meridian.Ui.Shared");
        dependencies.Should().NotContain("Meridian.Ui.Services");
        dependencies.Should().NotContain("Meridian.Application");
        dependencies.Should().NotContain("Meridian.Infrastructure");
        dependencies.Should().NotContain("Meridian.Wpf");
    }
}
