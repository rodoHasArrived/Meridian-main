using System.Text;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Archival;
using FluentAssertions;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Tests.TestHelpers;
using Xunit;
using Status = Meridian.FinancialOperations.Reconciliation.Connectors.StatementTransactionLineageStatus;

namespace Meridian.Tests.Reconciliation.Connectors;

/// <summary>
/// Transaction lineage across statement deliveries: repeats add nothing, a changed source record
/// is a revision of the same transaction (not a new one), rows without a source id are never
/// deduplicated, currencies stay separate, and preview changes no retained evidence.
/// Expected values are worked out by hand from the synthetic rows, not from the code under test.
/// </summary>
public sealed class StatementTransactionLineageTests : IDisposable
{
    private const string Header = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency,feesCommission,externalTransactionId\n";

    private readonly string _root = StatementConnectorTestData.CreateTempRoot("mdc_stmt_lineage");
    private readonly StatementImportService _service;
    private readonly IStatementRunWorkflowService _workflow;

    public StatementTransactionLineageTests()
    {
        var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root));
        var registry = new StatementConnectorRegistry([new CsvStatementConnector(catalog)]);
        var statementStore = new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter());
        _workflow = StatementRunWorkflowService.CreateEphemeralForTesting(
            statementStore,
            new JsonReconciliationCaseStore(_root, new AtomicFileWriterAdapter()),
            new JsonReconciliationBreakStore(_root, new AtomicFileWriterAdapter()),
            new CsvBrokerStatementService(statementStore),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()));
        _service = new StatementImportService(registry, catalog, _workflow, _root);
    }

    // Fixture A: buy 100 EXAMPLE-EQUITY at 10 with a 5 commission settles as a 1,005 cash outflow.
    private const string Purchase = "FUND-A,EXAMPLE-EQUITY,100,10.00,-1005.00,BUY,2026-06-02,2026-06-04,USD,5.00,T-1\n";

    [Fact]
    public async Task RepeatedDelivery_IsClassifiedAsRepeat_AndAddsNoCashOrQuantity()
    {
        await CommitAsync("june.csv", Header + Purchase);

        // Same transaction delivered again (overlapping statement), with the price written at a
        // different scale; 10 and 10.00 are the same price.
        var report = await LineageAsync("june-again.csv",
            Header + "FUND-A,EXAMPLE-EQUITY,100,10,-1005,BUY,2026-06-02,2026-06-04,USD,5,T-1\n");

        report.Rows.Should().ContainSingle().Which.Status.Should().Be(Status.Repeat);
        report.RequiresReview.Should().BeFalse();
        var usd = report.CurrencyEffects.Should().ContainSingle().Subject;
        usd.Currency.Should().Be("USD");
        usd.NewRows.Should().Be(0);
        usd.NewCash.Should().Be(0m);
        usd.RepeatRows.Should().Be(1);
        usd.RepeatCashExcluded.Should().Be(-1005m);
        var quantity = report.QuantityEffects.Should().ContainSingle().Subject;
        quantity.NewQuantity.Should().Be(0m);
        quantity.RepeatQuantityExcluded.Should().Be(100m);
        report.OverlappingDeliveries.Should().ContainSingle().Which.RepeatedTransactions.Should().Be(1);
    }

    [Fact]
    public async Task NewDelivery_ReportsGrossCommissionAndCashSeparately()
    {
        var report = await LineageAsync("june.csv", Header + Purchase);

        var row = report.Rows.Should().ContainSingle().Subject;
        row.Status.Should().Be(Status.New);
        row.Quantity.Should().Be(100m);
        row.FeesCommission.Should().Be(5m);
        row.CashAmount.Should().Be(-1005m);
        var usd = report.CurrencyEffects.Single();
        usd.NewCash.Should().Be(-1005m);
        usd.NewFeesKnown.Should().Be(5m);
        report.QuantityEffects.Single().NewQuantity.Should().Be(100m);
        report.PriorDeliveries.Should().Be(0);
    }

    [Fact]
    public async Task ChangedSourceRecord_IsARevisionOfTheSameTransaction_AndTheOriginalStaysRetained()
    {
        // Fixture I: a dividend first reported as 100, then corrected to 120 under the same id.
        var first = await CommitAsync("div-1.csv", Header + "FUND-A,EXAMPLE-EQUITY,0,0,100.00,DIV,2026-06-10,,USD,,D-1\n");
        var originalEvidence = await File.ReadAllBytesAsync(Path.Combine(_root, first.RetainedCanonicalEvidencePath!));
        var corrected = Header + "FUND-A,EXAMPLE-EQUITY,0,0,120.00,DIV,2026-06-10,,USD,,D-1\n";

        var report = await LineageAsync("div-2.csv", corrected);

        var row = report.Rows.Single();
        row.Status.Should().Be(Status.Revision);
        row.CurrentRevision.Should().Be(1);
        row.Changes.Should().ContainSingle().Which.Should().Be(new StatementLineageFieldChange("cashAmount", "100.00", "120.00"));
        var usd = report.CurrencyEffects.Single();
        usd.NewRows.Should().Be(0, "a correction is not a second dividend");
        usd.NewCash.Should().Be(0m);
        usd.RevisedRows.Should().Be(1);
        usd.RevisionCashDelta.Should().Be(20m);
        report.RequiresReview.Should().BeTrue();

        await CommitAsync("div-2.csv", corrected);
        var history = await _service.GetTransactionHistoryAsync("FUND-A", "FUND-A");
        var entry = history.Transactions.Should().ContainSingle().Subject;
        entry.Status.Should().Be(StatementTransactionHistoryStatus.Revised);
        entry.CurrentRevision.Should().Be(2);
        entry.Revisions.Select(revision => revision.Record.CashAmount).Should().Equal(100m, 120m);
        entry.Revisions[0].IsCurrent.Should().BeFalse();
        (await File.ReadAllBytesAsync(Path.Combine(_root, first.RetainedCanonicalEvidencePath!)))
            .Should().Equal(originalEvidence, "the original observation is never overwritten");

        // The source then re-sends the original 100: that is a reversion to a replaced version.
        var reverted = await LineageAsync("div-3.csv", Header + "FUND-A,EXAMPLE-EQUITY,0,0,100.00,DIV,2026-06-10,,USD,,D-1\n");
        reverted.Rows.Single().Status.Should().Be(Status.MatchesSupersededRevision);
        reverted.CurrencyEffects.Single().RevisionCashDelta.Should().Be(-20m);
    }

    [Fact]
    public async Task NativeCurrencies_AreNeverAddedTogether()
    {
        // Fixture C: USD 100 and EUR 50 must stay 100 USD and 50 EUR, never 150 of anything.
        var report = await LineageAsync("multi.csv", Header
            + "FUND-A,EXAMPLE-EQUITY,0,0,100.00,DIV,2026-06-10,,USD,,D-USD\n"
            + "FUND-A,EXAMPLE-EUR,0,0,50.00,DIV,2026-06-10,,EUR,,D-EUR\n");

        report.CurrencyEffects.Select(effect => (effect.Currency, effect.NewCash))
            .Should().Equal(("EUR", 50m), ("USD", 100m));
    }

    [Fact]
    public async Task RowsWithoutSourceId_AreFlaggedButNeverTreatedAsRepeats()
    {
        const string fee = "FUND-A,,0,0,-25.00,fee,2026-06-28,,USD,,\n";
        await CommitAsync("fee-1.csv", Header + fee);

        var report = await LineageAsync("fee-2.csv", Header + fee);

        var row = report.Rows.Single();
        row.Status.Should().Be(Status.UnidentifiedMatchesPrior);
        report.RequiresReview.Should().BeTrue();
        var usd = report.CurrencyEffects.Single();
        usd.RepeatRows.Should().Be(0, "equal amount, date and type do not prove the same transaction");
        usd.UnidentifiedRows.Should().Be(1);
        usd.UnidentifiedCash.Should().Be(-25m);
    }

    [Fact]
    public async Task SameIdTwiceInOneDelivery_IdenticalIsAnInFileRepeat_DifferentIsAConflict()
    {
        var report = await LineageAsync("dupes.csv", Header
            + "FUND-A,EXAMPLE-EQUITY,0,0,10.00,DIV,2026-06-10,,USD,,D-SAME\n"
            + "FUND-A,EXAMPLE-EQUITY,0,0,10.00,DIV,2026-06-10,,USD,,D-SAME\n"
            + "FUND-A,EXAMPLE-EQUITY,0,0,10.00,DIV,2026-06-11,,USD,,D-CLASH\n"
            + "FUND-A,EXAMPLE-EQUITY,0,0,12.00,DIV,2026-06-11,,USD,,D-CLASH\n");

        report.Rows.Select(row => row.Status).Should().Equal(Status.New, Status.InFileRepeat, Status.InFileConflict, Status.InFileConflict);
        var usd = report.CurrencyEffects.Single();
        usd.NewCash.Should().Be(10m, "only the first D-SAME is new; neither D-CLASH is chosen");
        usd.RepeatRows.Should().Be(1);
        usd.ConflictRows.Should().Be(2);
        report.RequiresReview.Should().BeTrue();
    }

    [Fact]
    public async Task MissingCommission_IsCountedAsUnknown_NotAsZero()
    {
        var report = await LineageAsync("nofee.csv", Header
            + "FUND-A,EXAMPLE-EQUITY,10,10.00,-100.00,BUY,2026-06-02,,USD,,T-NOFEE\n"
            + "FUND-A,EXAMPLE-EQUITY,10,10.00,-101.00,BUY,2026-06-03,,USD,1.00,T-FEE\n");

        var usd = report.CurrencyEffects.Single();
        usd.NewFeesKnown.Should().Be(1m);
        usd.NewRowsWithUnknownFees.Should().Be(1);
        report.Rows.Single(row => row.ExternalTransactionId == "T-NOFEE").FeesCommission.Should().BeNull();
    }

    [Fact]
    public async Task Snapshots_HaveNoLineage()
    {
        var report = await LineageAsync("positions.csv", Header
            + "FUND-A,EXAMPLE-EQUITY,100,10.00,1000.00,position,2026-06-30,,USD,,\n"
            + "FUND-A,,0,0,5000.00,cash,2026-06-30,,USD,,\n");

        report.Rows.Should().OnlyContain(row => row.Status == Status.Snapshot);
        report.CurrencyEffects.Should().BeEmpty();
        report.QuantityEffects.Should().BeEmpty();
    }

    [Fact]
    public async Task EvidenceOfAnotherFundAccount_IsNotPartOfThisAccountsLineage()
    {
        await CommitAsync("other.csv", Header + Purchase, fundAccountId: "FUND-B");

        var report = await LineageAsync("june.csv", Header + Purchase);

        report.PriorDeliveries.Should().Be(0);
        report.Rows.Single().Status.Should().Be(Status.New);
        (await _service.GetTransactionHistoryAsync("FUND-A", "FUND-A")).Transactions.Should().BeEmpty();
    }

    [Fact]
    public async Task DeliveryForAnotherExternalAccount_IsRefused()
    {
        var act = () => _service.PreviewLineageAsync(
            Document("wrong.csv", Header + Purchase.Replace("FUND-A", "FUND-Z", StringComparison.Ordinal)),
            CsvStatementConnector.ConnectorId, "FUND-A", "FUND-A");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*ACCOUNT_SCOPE_MISMATCH*");
    }

    [Fact]
    public async Task Preview_ChangesNoRetainedEvidenceOrRuns()
    {
        await CommitAsync("june.csv", Header + Purchase);
        var runsBefore = (await _workflow.ListImportsAsync()).Count;
        var filesBefore = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Length;

        await LineageAsync("july.csv", Header + "FUND-A,EXAMPLE-EQUITY,-40,11.00,439.00,SELL,2026-07-01,,USD,1.00,T-2\n");

        (await _workflow.ListImportsAsync()).Should().HaveCount(runsBefore);
        Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Should().HaveCount(filesBefore);
    }

    [Fact]
    public async Task HistoryExport_CarriesEveryRevision_KeepsScaleAndMissingFees_AndGuardsFormulas()
    {
        await CommitAsync("div-1.csv", Header + "FUND-A,EXAMPLE-EQUITY,0,0,100.00,DIV,2026-06-10,,USD,,D-1\n");
        await CommitAsync("div-2.csv", Header + "FUND-A,EXAMPLE-EQUITY,0,0,120.00,DIV,2026-06-10,,USD,,D-1\n");

        var csv = StatementTransactionHistoryCsvWriter.Write(await _service.GetTransactionHistoryAsync("FUND-A", "FUND-A"));
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        lines[0].Should().Be("# schema=meridian.statement-transaction-history/v1");
        lines.Should().Contain(line => line.StartsWith("# omitted=", StringComparison.Ordinal) && line.Contains("providerActivityCode"));
        var header = lines.Single(line => line.StartsWith("account,", StringComparison.Ordinal)).Split(',');
        var rows = lines.Where(line => line.StartsWith("FUND-A,", StringComparison.Ordinal))
            .Select(line => line.Split(',')).ToArray();
        rows.Should().HaveCount(2);
        string Cell(string[] row, string column) => row[Array.IndexOf(header, column)];
        rows.Select(row => (Cell(row, "revision"), Cell(row, "isCurrent"), Cell(row, "cashAmount"), Cell(row, "historyStatus")))
            .Should().Equal(("1", "false", "100.00", "Revised"), ("2", "true", "120.00", "Revised"));
        rows.Select(row => Cell(row, "feesCommission")).Should().OnlyContain(fees => fees.Length == 0);

        var injected = new StatementTransactionHistory(StatementTransactionHistory.SchemaId, "FUND-A", "FUND-A", 1, 0,
        [
            new StatementTransactionHistoryEntry("FUND-A", "=HYPERLINK(\"x\")", StatementTransactionHistoryStatus.Stable, 1,
            [
                new StatementTransactionRevision(1, true, "p", DateTimeOffset.UnixEpoch, "p", DateTimeOffset.UnixEpoch, 1,
                    new StatementCanonicalRecord(StatementRecordKind.Transaction, "FUND-A", "@SUM(A1)", 1m, 1m, -1m, "trade",
                        new DateOnly(2026, 6, 1), Description: "+cmd"))
            ])
        ]);
        var guarded = StatementTransactionHistoryCsvWriter.Write(injected);
        guarded.Should().Contain("\"'=HYPERLINK(\"\"x\"\")\"").And.Contain("'@SUM(A1)").And.Contain("'+cmd");
        guarded.Should().Contain(",-1,", "a negative amount is a number, not a formula");
    }

    private Task<StatementTransactionLineageReport> LineageAsync(string fileName, string csv)
        => _service.PreviewLineageAsync(Document(fileName, csv), CsvStatementConnector.ConnectorId, "FUND-A", "FUND-A");

    private async Task<StatementImportCommitResultDto> CommitAsync(string fileName, string csv, string fundAccountId = "FUND-A")
    {
        var result = await _service.CommitAsync(new StatementImportCommitRequest(
            Document(fileName, csv),
            CsvStatementConnector.ConnectorId,
            SourceKind: "broker",
            SourceInstitution: "Sample Broker",
            FundAccountId: fundAccountId,
            ExternalAccountId: "FUND-A",
            PeriodStart: new DateOnly(2026, 6, 1),
            PeriodEnd: new DateOnly(2026, 6, 30),
            ToleranceProfileId: null,
            ImportedBy: "test-operator"));
        result.Duplicate.Should().BeFalse();
        // Deliveries are ordered by retention time; keep successive commits strictly ordered.
        await Task.Delay(20);
        return result;
    }

    private static StatementSourceDocument Document(string fileName, string csv)
        => new(fileName, Encoding.UTF8.GetBytes(csv));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
