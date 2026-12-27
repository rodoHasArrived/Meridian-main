using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Etl;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Pipeline;
using Meridian.DataIntegration.Etl;
using Meridian.Infrastructure.Etl;
using Meridian.Storage.Etl;

namespace Meridian.Tests.DataIntegration.Etl;

public sealed partial class EtlJobOrchestratorTests
{
    [Theory]
    [InlineData("2026-01-02", "2026-01-03", 3)]
    [InlineData("2026-01-02", null, 4)]
    [InlineData(null, "2026-01-02", 3)]
    [InlineData(null, null, 5)]
    public async Task RunAsync_ImportWithDateRange_StoresOnlyRecordsInsideIt(string? from, string? to, int expected)
    {
        var (result, sourceFile) = await RunDatedImportAsync(from, to, EtlSourcePostProcessingAction.LeaveInPlace);

        result.Outcome.State.Should().Be(OperationTerminalState.Succeeded);
        result.RecordsProcessed.Should().Be(5);
        result.RecordsAccepted.Should().Be(expected);
        result.RecordsRejected.Should().Be(0);
        result.RecordsOutsideDateRange.Should().Be(5 - expected);
        File.Exists(sourceFile).Should().BeTrue();
    }

    [Fact]
    public async Task RunAsync_ImportWithDateRange_RefusesToDeleteTheSource()
    {
        var (result, sourceFile) = await RunDatedImportAsync("2026-01-02", null, EtlSourcePostProcessingAction.Delete);

        result.Outcome.State.Should().Be(OperationTerminalState.Blocked);
        result.Outcome.Issues.Should().Contain(issue => issue.Message.Contains("cannot delete its source files"));
        result.RecordsAccepted.Should().Be(0);
        File.Exists(sourceFile).Should().BeTrue();
    }

    [Fact]
    public async Task RunAsync_ImportWithoutDateRange_StillDeletesTheSource()
    {
        var (result, sourceFile) = await RunDatedImportAsync(null, null, EtlSourcePostProcessingAction.Delete);

        result.RecordsAccepted.Should().Be(5);
        File.Exists(sourceFile).Should().BeFalse();
    }

    private async Task<(EtlRunResult Result, string SourceFile)> RunDatedImportAsync(
        string? from, string? to, EtlSourcePostProcessingAction postProcessing)
    {
        var inputDir = Path.Combine(_root, "input");
        Directory.CreateDirectory(inputDir);
        var sourceFile = Path.Combine(inputDir, "input.csv");
        // The last row is 2 January in New York but 3 January in UTC, and the limits are UTC dates.
        await File.WriteAllTextAsync(sourceFile, """
            timestamp,symbol,price,size,venue,sequence,aggressor
            2026-01-01T23:59:59Z,AAPL,100.1,10,XNAS,1,BUY
            2026-01-02T00:00:00Z,AAPL,100.2,10,XNAS,2,BUY
            2026-01-02T23:59:59Z,AAPL,100.3,10,XNAS,3,BUY
            2026-01-04T00:00:00Z,AAPL,100.4,10,XNAS,4,BUY
            2026-01-02T20:00:00-05:00,AAPL,100.5,10,XNAS,5,BUY

            """);
        await using var fixture = CreateOrchestratorFixture(
            new LocalFileSourceReader(new EtlStagingStore(_root)),
            new CsvPartnerFileParser(new PartnerSchemaRegistry()),
            new RecordingExportService());
        var job = await fixture.Ingestion.CreateJobAsync(IngestionWorkloadType.Historical, ["AAPL"], "partner-a");
        await fixture.DefinitionStore.SaveAsync(new EtlJobDefinition
        {
            JobId = job.JobId,
            FlowDirection = EtlFlowDirection.Import,
            PartnerSchemaId = "partner.trades.csv.v1",
            LogicalSourceName = "partner-a",
            Source = new EtlSourceDefinition
            {
                Kind = EtlSourceKind.Local,
                Location = inputDir,
                FilePattern = "*.csv",
                PostProcessingAction = postProcessing
            },
            Destination = new EtlDestinationDefinition { Kind = EtlDestinationKind.StorageCatalog },
            FromDateUtc = from is null ? null : DateTime.Parse(from, System.Globalization.CultureInfo.InvariantCulture),
            ToDateUtc = to is null ? null : DateTime.Parse(to, System.Globalization.CultureInfo.InvariantCulture)
        });
        await fixture.Ingestion.TransitionAsync(job.JobId, IngestionJobState.Queued);

        return (await fixture.Orchestrator.RunAsync(job.JobId), sourceFile);
    }
}
