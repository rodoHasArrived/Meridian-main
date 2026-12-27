using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Reporting;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class ReportingDocumentFormatTests
{
    private static ReportingOutputManifest BrandedRun() => new(
        "run-alpha", "investor-monthly-statement", new DateOnly(2026, 6, 30),
        ReportingRunStatus.Released, [], ["trial-balance.csv"], 1, ReportingRunTrigger.Scheduled,
        ReportWriterGrids: [new("nav", "Net assets", "Detail", "nav.json", 1, 1, 0)],
        RenderedReportWriterGrids:
        [
            new("nav", "Net assets", ReportWriterGridKindDto.Detail,
                [new("net", "Net assets", "Metric")],
                [new("total", new Dictionary<string, string> { ["net"] = "100.00" })],
                [], ValidationChecks: [new("sum", "Passed", "Balances agree")])
        ],
        BrandingTheme: new ReportBrandingThemeDto(
            "alpha", "Alpha theme", "Alpha & Co", "#123456", "#654321", "#111111", "#ffffff",
            Disclaimer: "For <review> only"));

    private static ReportPackDeliveryArtifactContent Download(GovernanceReportArtifactFormatDto format)
    {
        var service = new ReportPackDeliveryService(new ReportPackWorkflowService());
        var delivery = service.DeliverReportingRun(BrandedRun(),
            new ReportingScheduleDeliveryTargetDto("investor-relations", [format], ReportPackDeliveryModeDto.EmailLink),
            "scheduler");
        var package = delivery.Package!;
        var token = package.SecureLink.Split("token=", StringSplitOptions.None)[1];
        return service.GetArtifact(delivery.ReportId, delivery.AttemptId, package.Artifacts.Single().ArtifactName, token);
    }

    [Theory]
    [InlineData(GovernanceReportArtifactFormatDto.Json, "json", "application/json")]
    [InlineData(GovernanceReportArtifactFormatDto.Csv, "csv", "text/csv")]
    [InlineData(GovernanceReportArtifactFormatDto.Html, "html", "text/html")]
    [InlineData(GovernanceReportArtifactFormatDto.Pdf, "pdf", "application/pdf")]
    [InlineData(GovernanceReportArtifactFormatDto.Xlsx, "xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    public void ReleasedCompatibilityDocumentPreservesGridAndBranding(
        GovernanceReportArtifactFormatDto format, string extension, string contentType)
    {
        var file = Download(format);
        file.ArtifactName.Should().Be($"run-alpha-investor-relations.{extension}");
        file.ContentType.Should().Be(contentType);
        file.Content.Should().Equal(Download(format).Content);

        const string cell = "renderedReportWriterGrids[0].rows[0].values.net";
        if (format == GovernanceReportArtifactFormatDto.Xlsx)
        {
            using var workbook = new ClosedXML.Excel.XLWorkbook(new MemoryStream(file.Content));
            workbook.Worksheets.Select(sheet => sheet.Name).Should().Equal(
                "ReportingRun", "ReportWriterGrids", "ReportWriterGridRows", "ReportWriterDictionary", "ReportWriterValidation");
            var total = workbook.Worksheet("ReportWriterGridRows").RowsUsed()
                .Single(row => row.Cell(3).GetString() == "total" && row.Cell(4).GetString() == "net");
            decimal.Parse(total.Cell(5).GetString(), CultureInfo.InvariantCulture).Should().Be(100m);
            workbook.Worksheet("ReportWriterValidation").CellsUsed()
                .Select(item => item.GetString()).Should().Contain("Balances agree");
            return;
        }

        var text = Encoding.UTF8.GetString(file.Content);
        switch (format)
        {
            case GovernanceReportArtifactFormatDto.Json:
                var fields = JsonNode.Parse(text)!;
                fields["brandingFirmName"]!.GetValue<string>().Should().Be("Alpha & Co");
                decimal.Parse(fields[cell]!.GetValue<string>(), CultureInfo.InvariantCulture).Should().Be(100m);
                break;
            case GovernanceReportArtifactFormatDto.Csv:
                var row = text.Split('\n').Single(line => line.Contains(cell, StringComparison.Ordinal));
                decimal.Parse(row.Split(',').Last().Trim().Trim('"'), CultureInfo.InvariantCulture).Should().Be(100m);
                break;
            case GovernanceReportArtifactFormatDto.Html:
                text.Should().Contain("Alpha &amp; Co").And.Contain("For &lt;review&gt; only")
                    .And.Contain($"<td>{cell}</td><td>100.00</td>");
                break;
            case GovernanceReportArtifactFormatDto.Pdf:
                text.Should().StartWith("%PDF-").And.Contain("Alpha & Co").And.Contain("Net assets")
                    .And.Contain("For <review> only");
                text.Split("/Type /Page ", StringSplitOptions.None).Length.Should().BeGreaterThan(2);
                var amount = text.Split($"({cell}: ", StringSplitOptions.None).Single(line => line.StartsWith("100.", StringComparison.Ordinal));
                decimal.Parse(amount.Split(')')[0], CultureInfo.InvariantCulture).Should().Be(100m);
                break;
        }
    }

    [Theory]
    [InlineData(3218, "41F1885E96F872CF7BF133138E133A5C5503714BBB4CA0E5B8E8E740346003AC")]
    [InlineData(3339, "ADDE2F4D229F3EBABB76A1F124DCB396FDA521B64400A1B8FF2E4336A6FD22E4")]
    public void MetadataOnlySnapshotReopensExactLegacyPdfWithEitherLineEnding(long size, string digest)
    {
        var delivery = CreatePdfDelivery();
        var original = delivery.Package!.Artifacts.Single();
        var legacy = original with { ByteSize = size, ChecksumSha256 = digest };
        var content = Reload(delivery, legacy);
        content.LongLength.Should().Be(size);
        Sha256Digest.Compute(content).Should().BeEquivalentTo(digest);
        var altered = () => Reload(delivery, legacy with { ChecksumSha256 = new string('a', 64) });
        altered.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("application/json", "statement.pdf")]
    [InlineData("application/pdf", "statement.csv")]
    public void MismatchedFormatCannotBeDownloaded(string media, string name)
    {
        var delivery = CreatePdfDelivery();
        var altered = delivery.Package!.Artifacts.Single() with { ContentType = media, ArtifactName = name };
        var read = () => Reload(delivery, altered);
        read.Should().Throw<InvalidOperationException>().WithMessage("*declared format*");
    }

    private static ReportPackDeliveryAttemptDto CreatePdfDelivery() =>
        new ReportPackDeliveryService(new ReportPackWorkflowService()).DeliverReportingRun(BrandedRun(),
            new ReportingScheduleDeliveryTargetDto("investor-relations",
                [GovernanceReportArtifactFormatDto.Pdf], ReportPackDeliveryModeDto.EmailLink), "scheduler");

    private static byte[] Reload(ReportPackDeliveryAttemptDto delivery, ReportPackDeliveryArtifactDto artifact)
    {
        var package = delivery.Package! with { Artifacts = [artifact] };
        var store = new MetadataOnlyStore(delivery with { Package = package });
        var service = new ReportPackDeliveryService(new ReportPackWorkflowService(), store);
        var token = package.SecureLink.Split("token=", StringSplitOptions.None)[1];
        return service.GetArtifact(delivery.ReportId, delivery.AttemptId, artifact.ArtifactName, token).Content;
    }

    private sealed class MetadataOnlyStore(ReportPackDeliveryAttemptDto attempt) : IReportPackDeliveryRecordStore
    {
        public IReadOnlyList<ReportPackDeliveryAttemptDto> Load() => [attempt];
        public void Save(IReadOnlyList<ReportPackDeliveryAttemptDto> attempts) => throw new NotSupportedException();
    }

    [Fact]
    public void UnknownCompatibilityFormatCannotCreateAnAttempt()
    {
        var service = new ReportPackDeliveryService(new ReportPackWorkflowService());
        var action = () => service.DeliverReportingRun(BrandedRun(),
            new ReportingScheduleDeliveryTargetDto("investor-relations", [(GovernanceReportArtifactFormatDto)81]), "scheduler");
        action.Should().Throw<ArgumentException>();
        service.ListAttempts().Should().BeEmpty();
    }
}
