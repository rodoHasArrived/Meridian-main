using System.Globalization;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Reporting;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed partial class ReportingRunCertificationServiceTests
{
    [Fact]
    public async Task RestartRequiresTheOriginalScheduleDefinitionAndCanonicalParameters()
    {
        var original = await BuildCertifiedManifestAsync("scheduled-report", ReportingOutputFormatDto.Pdf);
        var manifest = original with { Trigger = ReportingRunTrigger.Scheduled, ScheduleId = "month-end" };
        var parameters = manifest.ResolvedParameters!;
        var request = new ReportingJobContract(
            "job-1", manifest.TemplateId, manifest.AsOfDate, ReportingRunTrigger.Scheduled, 1,
            "controller", DateTimeOffset.UnixEpoch, ScheduleId: manifest.ScheduleId,
            BrandingThemeId: manifest.BrandingThemeId, BrandingTheme: manifest.BrandingTheme,
            ResolvedTemplate: manifest.ResolvedTemplate,
            ResolvedParameters: parameters with { TemplateParameters = new Dictionary<string, string>(parameters.TemplateParameters) });
        bool Matches(ReportingJobContract job) => ReportingSchedulePreparation.MatchesScheduleDefinition(manifest, job);

        Matches(request).Should().BeTrue();
        Matches(request with { ResolvedTemplate = manifest.ResolvedTemplate! with { Version = int.MaxValue } }).Should().BeFalse();
        Matches(request with { AsOfDate = manifest.AsOfDate.AddDays(1) }).Should().BeFalse();
        Matches(request with { BrandingThemeId = "changed" }).Should().BeFalse();
        Matches(request with { ResolvedParameters = parameters with { OutputFormat = ReportingOutputFormatDto.Xlsx } })
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(ReportingOutputFormatDto.Pdf)]
    [InlineData(ReportingOutputFormatDto.Xlsx)]
    [InlineData(ReportingOutputFormatDto.Csv)]
    [InlineData(ReportingOutputFormatDto.ClientPackage)]
    [InlineData(ReportingOutputFormatDto.EvidenceVault)]
    public async Task GovernedOutputHasOnlyDeclaredFilesWithRepeatableBytes(ReportingOutputFormatDto format)
    {
        var manifest = await BuildCertifiedManifestAsync("run-formats", format);
        var producer = new DeterministicReportingCertifiedArtifactProducer(new DocumentsReportingPrimaryDocumentRenderer());
        var declarations = ReportingArtifactDeclaration.Build(manifest);
        var first = await producer.ProduceAsync(manifest);
        var repeated = await producer.ProduceAsync(manifest);
        first.Artifacts.Select(file => file.ArtifactId).Should().Equal(manifest.Artifacts);
        foreach (var declaration in declarations)
        {
            var file = first.Artifacts.Single(item => item.ArtifactId == declaration.ArtifactId);
            file.FileName.Should().Be(declaration.FileName);
            file.ContentType.Should().Be(declaration.ContentType);
            file.Content.ToArray().Should().Equal(
                repeated.Artifacts.Single(item => item.ArtifactId == file.ArtifactId).Content.ToArray());
        }

        var primary = declarations.Where(item => item.Kind == ReportingDeclaredArtifactKind.PrimaryOutput).ToArray();
        var pdf = ("run-formats.pdf", "application/pdf");
        var xlsx = ("run-formats.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        (string Name, string ContentType)[] expected = format switch
        {
            ReportingOutputFormatDto.Pdf => [pdf],
            ReportingOutputFormatDto.Xlsx => [xlsx],
            ReportingOutputFormatDto.ClientPackage => [pdf, xlsx],
            ReportingOutputFormatDto.Csv => [("run-formats.csv", "text/csv")],
            ReportingOutputFormatDto.EvidenceVault => [("run-formats.evidence-vault.json", "application/vnd.meridian.reporting-evidence+json")],
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
        primary.Select(file => (file.FileName, file.ContentType)).Should().Equal(expected);
        if (format == ReportingOutputFormatDto.EvidenceVault)
        {
            var vault = first.Artifacts.Single(item => item.FileName == primary.Single().FileName);
            var rows = JsonNode.Parse(vault.Content.Span)!["certifiedDatasetRows"]!.AsArray();
            rows.Sum(row => decimal.Parse(row!["netAmount"]!.GetValue<string>(), CultureInfo.InvariantCulture))
                .Should().Be(100m);
        }
    }

    [Fact]
    public async Task UnknownFormatAndUndeclaredArtifactAreRejected()
    {
        var manifest = await BuildCertifiedManifestAsync("run-protected", ReportingOutputFormatDto.Pdf);
        var unknown = () => ReportingArtifactDeclaration.Build(manifest with
        {
            ResolvedParameters = manifest.ResolvedParameters! with { OutputFormat = (ReportingOutputFormatDto)83 }
        });
        unknown.Should().Throw<ReportingGovernanceException>();
        var producer = new DeterministicReportingCertifiedArtifactProducer();
        var altered = () => producer.ProduceAsync(manifest with { Artifacts = manifest.Artifacts.Add("run-protected.html") }).AsTask();
        await altered.Should().ThrowAsync<ReportingGovernanceException>();
    }
}
