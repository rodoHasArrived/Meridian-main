using System.Text;
using FluentAssertions;
using Meridian.DataIntegration.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Alpaca;
using Meridian.FinancialOperations.Reconciliation.Connectors.Bai2;
using Meridian.FinancialOperations.Reconciliation.Connectors.Camt;
using Meridian.FinancialOperations.Reconciliation.Connectors.IbFlex;
using Meridian.FinancialOperations.Reconciliation.Connectors.Ofx;
using Meridian.Storage.Archival;
using Meridian.Storage.Reconciliation;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests
{
    private const string Header = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency,externalTransactionId";
    private static StatementSourceDocument Csv(params string[] rows) =>
        new("batch.csv", Encoding.UTF8.GetBytes(string.Join('\n', new[] { Header }.Concat(rows))));
    private static DateOnly June(int day) => new(2026, 6, day);

    private StatementImportService Connectors(StatementIngressLimits? limits = null, IFinancialImportStore? store = null,
        IFetchingStatementConnector? provider = null, IStatementRunWorkflowService? runs = null)
    {
        var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root));
        var registry = new StatementConnectorRegistry(
        [
            new Camt053StatementConnector(), new Bai2StatementConnector(), new CsvStatementConnector(catalog),
            new OfxStatementConnector(catalog), new IbFlexStatementConnector(catalog),
            new AlpacaActivityStatementConnector(catalog, [], []),
            .. (provider is null ? Array.Empty<IStatementConnector>() : [provider])
        ]);
        return new StatementImportService(registry, catalog, runs ?? CreateRuns(), _root, limits, financialImports: store);
    }

    private IStatementRunWorkflowService CreateRuns()
    {
        var statements = new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter());
        return StatementRunWorkflowService.CreateEphemeralForTesting(statements,
            new JsonReconciliationCaseStore(_root, new AtomicFileWriterAdapter()),
            new JsonReconciliationBreakStore(_root, new AtomicFileWriterAdapter()),
            new CsvBrokerStatementService(statements),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()));
    }

    private FinancialImportBatchService OpenBatch(IFinancialImportStore? store = null, StatementIngressLimits? limits = null) =>
        new(store ?? new FileFinancialImportStore(_root), _authority, _authority, Connectors(limits, store ?? new FileFinancialImportStore(_root)));

    private static Task<FinancialImportBatch> Stage(FinancialImportBatchService service, FinancialImportBatch batch,
        StatementSourceDocument document, int start = 1, int end = 30, string? replace = null) =>
        service.StageAsync(batch.Subject, batch.BatchId, batch.Version, document, null,
            June(start), June(end), replace, "operator");

    [Theory]
    [InlineData("csv-mixed-kinds.csv", "FUND-A", 6)]
    [InlineData("ofx-102-bank.ofx", "FUND-A-CASH", 6)]
    [InlineData("bai2-sample.bai", "0975312468", 5)]
    [InlineData("camt053-sample.xml", "DE89370400440532013000", 5)]
    [InlineData("ib-flex-sample.xml", "U1234567", 6)]
    public async Task ConnectorsRetainSourceCanonicalRowsAndMapping(string name, string account, int month)
    {
        var start = new DateOnly(2026, month, 1);
        var subject = _subject with { ExternalAccountId = account, Start = start, End = start.AddMonths(1).AddDays(-1) };
        var store = new FileFinancialImportStore(_root);
        var service = OpenBatch(store);
        var batch = await service.CreateAsync(subject, Guid.NewGuid(), null, "operator");
        var bytes = StatementConnectorTestData.ReadFixture(name);
        var staged = await service.StageAsync(subject, batch.BatchId, batch.Version,
            new(name, bytes), null, subject.Start, subject.End, null, "operator");
        staged.Status.Should().Be(FinancialBatchStatus.Staged);
        var segment = (await FinancialImportBatchService.ReadSegmentsAsync(store, staged, default)).Single();
        segment.Evidence.Parse.Records.Should().NotBeEmpty();
        segment.Evidence.SourceRows.Should().HaveCount(segment.Segment.Records);
        segment.Segment.MappingRevision.Should().HaveLength(64);
        (await store.EvidenceAsync(subject.AccountKey, segment.Segment.SourceDigest, default)).Should().Equal(bytes);
    }

    [Fact]
    public async Task OpeningBalanceInPenceIsRefusedInsteadOfBeingLeftOutOfTheOpeningCheck()
    {
        var start = new DateOnly(2026, 5, 1);
        var subject = _subject with { ExternalAccountId = "DE89370400440532013000", Start = start, End = new DateOnly(2026, 5, 31) };
        var service = OpenBatch();
        var batch = await service.CreateAsync(subject, Guid.NewGuid(), null, "operator");
        var text = System.Text.Encoding.UTF8.GetString(StatementConnectorTestData.ReadFixture("camt053-sample.xml"))
            .Replace("<Amt Ccy=\"EUR\">10000.00</Amt>", "<Amt Ccy=\"GBp\">10000.00</Amt>", StringComparison.Ordinal);
        text.Should().Contain("GBp");

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => service.StageAsync(subject, batch.BatchId, batch.Version,
            new("camt053-sample.xml", System.Text.Encoding.UTF8.GetBytes(text)), null, subject.Start, subject.End, null, "operator"));

        refused.Message.Should().Contain("opening balance");
    }

    [Fact]
    public async Task FourOutOfOrderDeliveriesCoverOnlyTheirExactPeriodAndPreserveRows()
    {
        var store = new FileFinancialImportStore(_root);
        var service = OpenBatch(store);
        var batch = await service.CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        foreach (var (start, end) in new[] { (16, 22), (1, 7), (23, 30), (8, 15) })
        {
            var source = Csv($"FUND-A,,0,0,-1,fee,2026-06-{start:00},USD,F-{start}");
            batch = await Stage(service, batch, source, start, end);
            (await Stage(service, batch, source, start, end)).Version.Should().Be(batch.Version);
        }
        var segments = await FinancialImportBatchService.ReadSegmentsAsync(store, batch, default);
        segments.Select(s => s.Segment.Start.Day).Should().Equal(1, 8, 16, 23);
        FinancialImportBatchService.ValidateCoverage(_subject, segments).Should().BeEmpty();
        FinancialImportBatchService.ValidateCoverage(_subject, segments.Skip(1).ToArray())
            .Should().ContainSingle(f => f.Code == "Gap");
        segments.Select(s => s.Evidence.SourceRows.Single()).Should().OnlyContain(r => r == 2);
    }

    [Fact]
    public async Task RejectsConflictingAccountDatesCurrencyMalformedFilesAndAggregateLimit()
    {
        var service = OpenBatch(limits: StatementIngressLimits.Default with { MaxRecords = 1 });
        var batch = await service.CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        await Assert.ThrowsAsync<InvalidDataException>(() => Stage(service, batch, Csv("FOREIGN,,0,0,-1,fee,2026-06-02,USD,1")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Stage(service, batch, Csv("FUND-A,,0,0,-1,fee,2026-06-02,ZZZ,1")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Stage(service, batch, Csv("FUND-A,,0,0,-1,fee,2026-06-02,USD,1"), 4));
        await Assert.ThrowsAsync<InvalidDataException>(() => Stage(service, batch, Csv("malformed")));
        var first = await Stage(service, batch, Csv("FUND-A,,0,0,-1,fee,2026-06-02,USD,1"), 1, 10);
        await Assert.ThrowsAsync<InvalidDataException>(() => Stage(service, first, Csv("FUND-A,,0,0,-4,fee,2026-06-12,USD,2"), 11, 30));
        var amended = await Stage(service, first, Csv("FUND-A,,0,0,-2,fee,2026-06-02,USD,1"), replace: first.Segments[0].Id);
        amended.Segments[0].ReplacedBy.Should().Be(amended.Segments[1].Id);
    }
}
