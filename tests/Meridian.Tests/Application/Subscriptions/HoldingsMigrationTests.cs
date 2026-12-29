using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Application.Subscriptions.Services;
using Meridian.Application.UI;
using Meridian.Core.Config;
using Meridian.Core.Subscriptions.Models;

namespace Meridian.Tests.Application.Subscriptions;

/// <summary>
/// File-based holdings migration: mapping, staging, acceptance into the governed account import,
/// reconciliation and round-trip. Expected values are computed by hand from the synthetic fixtures.
/// </summary>
public sealed class HoldingsMigrationTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private const string Header = "schema_version,record_type,account_id,as_of_date,instrument_id_type,instrument_id,asset_class,quantity,currency,cost_basis_per_unit,market_value,amount,source_record_id";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-holdings-migration-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _draftId = Guid.NewGuid();

    // Fixture D: Instrument A 100 shares, Instrument B 250 shares, USD cash 10,000.
    private static string CanonicalFile(string aaplQuantity = "100", string usdCash = "10000.00", string asOf = "2026-11-30") => string.Join('\n',
        Header,
        $"1,position,ACCT-001,{asOf},TICKER,AAPL,us_equity,{aaplQuantity},USD,10.00,1500.00,,src-1",
        $"1,position,ACCT-001,{asOf},TICKER,MSFT,us_equity,250,USD,4.00,1100.00,,src-2",
        $"1,cash,ACCT-001,{asOf},,,,,USD,,,{usdCash},src-3") + "\n";

    [Fact]
    public void CanonicalFile_StagesReadOnlyPreviewWithNativeCurrencyControlTotals()
    {
        var stage = Stage(CanonicalFile());

        stage.Status.Should().Be(HoldingsStageStatus.Ready);
        stage.HistoryClaim.Should().Be("OpeningStateOnly", "a holdings file never claims transaction history");
        stage.AccountId.Should().Be("ACCT-001");
        stage.AsOfDate.Should().Be(new DateOnly(2026, 11, 30));
        stage.Rows.Should().OnlyContain(r => r.Disposition == HoldingsRowDisposition.Accepted);
        var usd = stage.ControlTotals.Currencies.Should().ContainSingle().Subject;
        usd.Currency.Should().Be("USD");
        usd.CashBalance.Should().Be(10_000m);
        usd.KnownCostBasisTotal.Should().Be(2_000m, "100 x 10.00 + 250 x 4.00");
        usd.KnownMarketValueTotal.Should().Be(2_600m);
        stage.ControlTotals.Instruments.Select(i => (i.InstrumentKey, i.Quantity))
            .Should().Equal(("TICKER:AAPL:USD", 100m), ("TICKER:MSFT:USD", 250m));
        stage.OpeningBalanceBlockers.Should().BeEmpty();
    }

    [Fact]
    public void MultiCurrencyCash_IsPreservedPerCurrencyAndNeverSummed()
    {
        var stage = Stage(string.Join('\n', Header,
            "1,cash,ACCT-001,2026-11-30,,,,,USD,,,100,",
            "1,cash,ACCT-001,2026-11-30,,,,,EUR,,,50,"));

        stage.Status.Should().Be(HoldingsStageStatus.Ready);
        stage.ControlTotals.Currencies.Select(c => (c.Currency, c.CashBalance))
            .Should().Equal(("EUR", (decimal?)50m), ("USD", (decimal?)100m));
        stage.ControlTotals.Currencies.Should().NotContain(c => c.CashBalance == 150m);
        stage.OpeningBalanceBlockers.Should().Contain(b => b.Contains("FX evidence"));
        FluentActions.Invoking(() => HoldingsMigrationService.ToSnapshot(stage))
            .Should().Throw<InvalidOperationException>().WithMessage("*multi-currency*");
    }

    [Theory]
    [InlineData("GBp")]
    [InlineData("GBX")]
    [InlineData("ZAr")]
    public void MinorUnitCurrency_IsRefusedInsteadOfReadAsPounds(string currency)
    {
        // 250 GBp a unit is GBP 2.50. Folding the code would open a GBP book at a cost of 250.
        var stage = Stage(string.Join('\n', Header,
            $"1,position,ACCT-001,2026-11-30,TICKER,LSEG,uk_equity,10,{currency},250,2500.00,,src-1"));

        stage.Status.Should().Be(HoldingsStageStatus.Blocked);
        stage.Diagnostics.Should().ContainSingle(d => d.Code == "MinorUnitCurrency").Which.Message.Should().Contain(currency);
        stage.ControlTotals.Currencies.Should().NotContain(c => c.Currency == "GBP" || c.Currency == "ZAR");
    }

    [Fact]
    public async Task ExternalProfile_TranslatesDelimiterDecimalsDatesSidesAndVocabularyExplicitly()
    {
        var service = Service(out _);
        var profile = await service.SaveProfileAsync(Tenant, Company, LegacyProfile(), "operator-a");
        var file = string.Join('\n',
            "Kind;Portfolio;Valued;Symbol;Class;Units;Direction;UnitCost;Cash;Ref;Desk",
            "SEC;ACCT-001;30.11.2026;aapl;Equity;100;L;12,50;;r1;alpha",
            "SEC;ACCT-001;30.11.2026;TSLA;Equity;40;S;200,125;;r2;alpha",
            "CSH;ACCT-001;30.11.2026;;;;;;-25,75;r3;alpha");

        var stage = await service.StageAsync(Tenant, Company, "operator-a", profile.Profile.ProfileId, "legacy.csv", Bytes(file));

        stage.Status.Should().Be(HoldingsStageStatus.Ready);
        stage.ProfileRevision.Should().Be(1);
        stage.SourceSystem.Should().Be("legacy-pms");
        var aapl = stage.Rows.Single(r => r.InstrumentId == "AAPL");
        aapl.Quantity.Should().Be(100m);
        aapl.CostBasisPerUnit.Should().Be(12.50m);
        aapl.Currency.Should().Be("USD", "declared once as an explicit profile constant");
        stage.Rows.Single(r => r.InstrumentId == "TSLA").Quantity.Should().Be(-40m, "S maps to short and flips the unsigned quantity");
        stage.Rows.Single(r => r.RecordType == HoldingsRecordType.Cash).Amount.Should().Be(-25.75m);
        stage.ProfileConstantFields.Should().Equal("currency", "instrument_id_type");
        stage.UnmappedColumns.Should().Equal("Desk");
        stage.Diagnostics.Should().Contain(d => d.Code == "UnmappedColumn" && d.Severity == HoldingsDiagnosticSeverity.Warning);
        stage.ControlTotals.Currencies.Single().KnownCostBasisTotal.Should().Be(100m * 12.50m + -40m * 200.125m);
    }

    [Fact]
    public void MissingCostBasis_StaysUnknownAndBlocksOnlyTheOpening()
    {
        var stage = Stage(string.Join('\n', Header,
            "1,position,ACCT-001,2026-11-30,TICKER,AAPL,us_equity,100,USD,,,,",
            "1,position,ACCT-001,2026-11-30,TICKER,MSFT,us_equity,10,USD,0,,,",
            "1,cash,ACCT-001,2026-11-30,,,,,USD,,,0,"));

        stage.Status.Should().Be(HoldingsStageStatus.Ready);
        stage.Rows.Single(r => r.InstrumentId == "AAPL").CostBasisPerUnit.Should().BeNull();
        var usd = stage.ControlTotals.Currencies.Single();
        usd.UnknownCostBasisCount.Should().Be(1);
        usd.KnownCostBasisTotal.Should().Be(0m, "only MSFT's stated zero cost is known");
        usd.CashBalance.Should().Be(0m, "an explicit zero balance is evidence, unlike a missing one");
        stage.Diagnostics.Should().ContainSingle(d => d.Code == "MissingCostBasis");
        stage.OpeningBalanceBlockers.Should().Contain(b => b.Contains("TICKER:AAPL:USD") && b.Contains("not treated as zero"))
            .And.Contain(b => b.Contains("TICKER:MSFT:USD") && b.Contains("zero cost basis"));
    }

    [Fact]
    public void RepeatedIdentities_AreDuplicatesNotSums_AndBlockTheStage()
    {
        var stage = Stage(string.Join('\n', Header,
            "1,position,ACCT-001,2026-11-30,TICKER,AAPL,us_equity,100,USD,10,,,a",
            "1,position,ACCT-001,2026-11-30,TICKER,AAPL,us_equity,100,USD,10,,,b",
            "1,position,ACCT-001,2026-11-30,TICKER,MSFT,us_equity,5,USD,10,,,b",
            "1,cash,ACCT-001,2026-11-30,,,,,USD,,,5,c"));

        stage.Status.Should().Be(HoldingsStageStatus.Blocked);
        stage.Rows.Where(r => r.Disposition == HoldingsRowDisposition.Duplicate).Select(r => r.RowNumber).Should().Equal(2, 3, 4);
        stage.Diagnostics.Select(d => d.Code).Should().Contain(["DuplicatePositionIdentity", "DuplicateSourceRecordId"]);
        stage.ControlTotals.Instruments.Should().BeEmpty("duplicate rows never reach control totals");
        stage.ControlTotals.Currencies.Single().CashBalance.Should().Be(5m);
    }

    [Fact]
    public void UntrustedAndInvalidValues_AreRejectedPerRowWithFieldDiagnostics()
    {
        var stage = Stage(string.Join('\n', Header,
            "1,position,ACCT-001,2026-11-30,TICKER,\"=HYPERLINK(\"\"http://x\"\")\",us_equity,1,USD,1,,,",
            "1,position,ACCT-001,2026-11-30,TICKER,IBM,us_equity,\"1,000.00\",USD,1,,,",
            "1,position,ACCT-001,30/11/2026,TICKER,ORCL,us_equity,1,USD,1,,,",
            "1,dividend,ACCT-001,2026-11-30,,,,,USD,,,1,",
            "2,position,ACCT-001,2026-11-30,TICKER,SAP,equity,1,EUR,1,,,",
            "1,position,ACCT-001,2026-11-30,TICKER,NVDA,us_equity,1,usdollar,1,,,",
            "1,cash,ACCT-001,2026-11-30,,ABC,,,USD,,,1,",
            "1,position,ACCT-001,2026-11-30,TICKER,AMD,us_equity,1,USD,1,,,",
            "1,position,ACCT-001"));

        stage.Status.Should().Be(HoldingsStageStatus.Blocked);
        Codes(stage, 2).Should().Contain("UntrustedFormulaText");
        Codes(stage, 3).Should().Contain("InvalidNumber");
        Codes(stage, 4).Should().Contain("InvalidDate");
        Codes(stage, 5).Should().Contain("UnsupportedRecordType");
        Codes(stage, 6).Should().Contain("UnsupportedSchemaVersion");
        Codes(stage, 7).Should().Contain("InvalidCurrency");
        Codes(stage, 8).Should().Contain("FieldNotApplicable");
        Codes(stage, 10).Should().Contain("FieldCountMismatch");
        stage.Rows.Single(r => r.RowNumber == 9).Disposition.Should().Be(HoldingsRowDisposition.Accepted,
            "a valid row stays inspectable beside the rejected ones");

        var rejections = HoldingsSnapshotCsvWriter.Rejections(stage);
        rejections.Split('\n')[0].Should().StartWith("row_number,disposition,codes,messages,schema_version");
        rejections.Should().Contain("'=HYPERLINK", "rejected formula text is neutralized when written back out");
        rejections.Should().NotContain(",=HYPERLINK");
    }

    [Fact]
    public async Task ProfileRevisions_AreIdempotent_RejectDefaultedAmounts_AndInvalidateEarlierPreviews()
    {
        var service = Service(out _);
        var first = await service.SaveProfileAsync(Tenant, Company, LegacyProfile(), "operator-a");
        (await service.SaveProfileAsync(Tenant, Company, LegacyProfile(), "operator-b")).Should().BeEquivalentTo(first);
        await FluentActions.Awaiting(() => service.SaveProfileAsync(Tenant, Company, LegacyProfile() with
        {
            Constants = new Dictionary<string, string> { ["quantity"] = "0", ["currency"] = "USD", ["instrument_id_type"] = "TICKER" }
        }, "operator-a")).Should().ThrowAsync<ArgumentException>().WithMessage("*quantity*cannot be a constant*");

        var file = "Kind;Portfolio;Valued;Symbol;Class;Units;Direction;UnitCost;Cash;Ref\nSEC;ACCT-001;30.11.2026;AAPL;Equity;1;L;1,00;;r1\nCSH;ACCT-001;30.11.2026;;;;;;5,00;r2";
        var stage = await service.StageAsync(Tenant, Company, "operator-a", first.Profile.ProfileId, "legacy.csv", Bytes(file));
        stage.Status.Should().Be(HoldingsStageStatus.Ready);

        var second = await service.SaveProfileAsync(Tenant, Company, LegacyProfile() with { DateFormat = "dd.MM.yy" }, "operator-a");
        second.Revision.Should().Be(2);
        (await service.GetProfileAsync(Tenant, Company, first.Profile.ProfileId, 1))!.ProfileHash.Should().Be(first.ProfileHash,
            "earlier revisions remain inspectable evidence");

        await FluentActions.Awaiting(() => service.AcceptAsync(stage, AcceptRequest(stage), Scope(stage.AsOfDate!.Value)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed from revision 1 to 2*restage*");

        var restaged = await service.StageAsync(Tenant, Company, "operator-a", first.Profile.ProfileId, "legacy.csv", Bytes(file));
        restaged.StageId.Should().NotBe(stage.StageId);
        restaged.Status.Should().Be(HoldingsStageStatus.Blocked, "the new date format no longer matches the source");
        restaged.Diagnostics.Should().Contain(d => d.Code == "InvalidDate");
    }

    [Fact]
    public async Task SourceSchemaDrift_BlocksTheStageBeforeInterpretingRows()
    {
        var service = Service(out _);
        var profile = await service.SaveProfileAsync(Tenant, Company, LegacyProfile(), "operator-a");
        var stage = await service.StageAsync(Tenant, Company, "operator-a", profile.Profile.ProfileId, "renamed.csv",
            Bytes("Kind;Account;Valued;Symbol;Class;Units;Direction;UnitCost;Cash;Ref\nSEC;ACCT-001;30.11.2026;AAPL;Equity;1;L;1,00;;r1"));

        stage.Status.Should().Be(HoldingsStageStatus.Blocked);
        stage.Rows.Should().BeEmpty();
        stage.Diagnostics.Should().ContainSingle(d => d.Code == "MissingMappedColumn" && d.Field == "account_id")
            .Which.Message.Should().Contain("no longer matches");
    }

    [Fact]
    public async Task Staging_IsIdempotentAndTamperEvident()
    {
        var service = Service(out _);
        var first = await service.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, "h.csv", Bytes(CanonicalFile()));
        var again = await service.StageAsync(Tenant, Company, "operator-b", HoldingsSnapshotSchema.CanonicalProfileId, "h.csv", Bytes(CanonicalFile()));
        again.Should().BeEquivalentTo(first, "the same bytes through the same profile revision are one retained stage");

        var path = Directory.GetFiles(Path.Combine(_root, "data", "holdings-migrations"), first.StageId + ".json", SearchOption.AllDirectories).Single();
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        json["rows"]![0]!["quantity"] = 1_000_000m;
        await File.WriteAllTextAsync(path, json.ToJsonString());
        await FluentActions.Awaiting(() => service.GetStageAsync(Tenant, Company, first.StageId))
            .Should().ThrowAsync<InvalidDataException>();
        (await service.GetStageAsync("tenant-b", Company, first.StageId)).Should().BeNull("stages are tenant scoped");
    }

    [Fact]
    public void OversizedFile_IsRefusedBeforeParsing()
        => FluentActions.Invoking(() => HoldingsSnapshotStager.Stage(new byte[HoldingsSnapshotStager.MaxSourceBytes + 1], "big.csv",
                HoldingsMigrationProfiles.CanonicalRecord, Tenant, Company, "operator-a", DateTimeOffset.UnixEpoch))
            .Should().Throw<ArgumentException>();

    [Fact]
    public async Task Acceptance_RunsTheGovernedImportOnce_AndBindsOpeningEvidenceToTheFile()
    {
        var service = Service(out var queue);
        var stage = await service.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, "h.csv", Bytes(CanonicalFile()));
        var request = AcceptRequest(stage);
        var scope = Scope(stage.AsOfDate!.Value);

        await FluentActions.Awaiting(() => service.AcceptAsync(stage, request with { ExpectedStageHash = new string('0', 64) }, scope))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*previewed stage*");
        await FluentActions.Awaiting(() => service.AcceptAsync(stage, request, scope with { EffectiveDate = new DateOnly(2026, 12, 1) }))
            .Should().ThrowAsync<ArgumentException>();
        queue.Calls.Should().Be(0);

        var run = await service.AcceptAsync(stage, request, scope);
        run.Status.Should().Be(PortfolioImportRunStatus.Succeeded);
        run.OpeningJournalEntryId.Should().Be(_draftId, "acceptance queues a draft; it never posts");
        run.Request.Broker.Should().Be("file");
        run.Request.FileSource!.StageHash.Should().Be(stage.StageHash);
        run.Snapshot!.CashBalance.Should().Be(10_000m);
        run.Snapshot.RetrievedAt.Should().Be(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));

        var again = await service.AcceptAsync(stage, request, scope);
        again.Should().BeEquivalentTo(run);
        queue.Calls.Should().Be(1, "retrying the same acceptance never repeats its financial effect");

        var draft = PortfolioOpeningBalanceProjector.Build(run, new Dictionary<string, Guid>(StringComparer.Ordinal)
        {
            ["AAPL"] = Guid.Parse("a0a0a0a0-0000-4000-8000-00000000aa01"),
            ["MSFT"] = Guid.Parse("a0a0a0a0-0000-4000-8000-00000000aa02")
        });
        draft.IsBalanced.Should().BeTrue();
        draft.Lines.Where(l => l.account.Name == "Securities").Sum(l => l.debit).Should().Be(2_000m);
        draft.Lines.Single(l => l.account.Name == "Capital Account").credit.Should().Be(12_000m, "10,000 cash + 2,000 cost");
        var evidence = draft.Metadata!.EvidenceReferences!.Single();
        evidence.Kind.Should().Be("HoldingsFileOpeningSnapshot");
        evidence.SourceSystem.Should().Be("file:meridian");
        draft.Metadata.Tags!["import.stageId"].Should().Be(stage.StageId);
        draft.Metadata.Tags["import.sourceContentHash"].Should().Be(stage.SourceContentHash);
        draft.Metadata.Tags["import.profile"].Should().Be("meridian-holdings-snapshot-v1@1");

        var reconciliation = await service.ReconcileAsync(Tenant, Company, stage.StageId, null, run.Request.RunId);
        reconciliation.Status.Should().Be(HoldingsReconciliationStatus.Reconciled);
        reconciliation.MatchedInstruments.Should().Be(2);
    }

    [Fact]
    public async Task BlockedOrNonTickerStages_CannotBeAccepted()
    {
        var service = Service(out var queue);
        var blocked = await service.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, "b.csv",
            Bytes(CanonicalFile() + "1,position,ACCT-001,2026-11-30,TICKER,AAPL,us_equity,1,USD,1,,,dup\n"));
        await FluentActions.Awaiting(() => service.AcceptAsync(blocked, AcceptRequest(blocked), Scope(blocked.AsOfDate!.Value)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*Partial holdings populations*");

        var isin = await service.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, "i.csv", Bytes(string.Join('\n', Header,
            "1,position,ACCT-001,2026-11-30,ISIN,US0378331005,us_equity,1,USD,1,,,",
            "1,cash,ACCT-001,2026-11-30,,,,,USD,,,1,")));
        isin.Status.Should().Be(HoldingsStageStatus.Ready);
        isin.OpeningBalanceBlockers.Should().Contain(b => b.Contains("ISIN"));
        await FluentActions.Awaiting(() => service.AcceptAsync(isin, AcceptRequest(isin), Scope(isin.AsOfDate!.Value)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*not ticker-identified*");
        queue.Calls.Should().Be(0);
    }

    [Fact]
    public void Reconciliation_ReportsValueBreaksEvenWhenRecordCountsMatch()
    {
        var source = Stage(CanonicalFile());
        var destination = Stage(CanonicalFile(aaplQuantity: "90", usdCash: "9500.00"));

        var report = HoldingsReconciler.Reconcile(HoldingsReconciler.FromStage(source), HoldingsReconciler.FromStage(destination));

        report.RecordCountsMatch.Should().BeTrue();
        report.Status.Should().Be(HoldingsReconciliationStatus.Breaks);
        report.QuantityBreaks.Should().ContainSingle().Which.Should().Be(new HoldingsQuantityBreak("TICKER:AAPL:USD", 100m, 90m, -10m));
        report.MonetaryBreaks.Should().Contain(new HoldingsMonetaryBreak("USD", "Cash", 10_000m, 9_500m, -500m, "USD cash balances differ."));
        report.MonetaryBreaks.Should().Contain(b => b.Measure == "CostBasis" && b.Difference == -100m, "100 x 10 vs 90 x 10");
        report.Notes.Should().Contain(n => n.Contains("matching counts are not evidence"));
    }

    [Fact]
    public void Reconciliation_KeepsMissingDistinctFromZero_AndRefusesDifferentDates()
    {
        var source = Stage(CanonicalFile());
        var noCash = Stage(string.Join('\n', Header,
            "1,position,ACCT-001,2026-11-30,TICKER,AAPL,us_equity,100,USD,10.00,,,",
            "1,position,ACCT-001,2026-11-30,TICKER,MSFT,us_equity,250,USD,,,,"));
        var report = HoldingsReconciler.Reconcile(HoldingsReconciler.FromStage(source), HoldingsReconciler.FromStage(noCash));
        report.Status.Should().Be(HoldingsReconciliationStatus.Breaks);
        report.MonetaryBreaks.Should().Contain(new HoldingsMonetaryBreak("USD", "Cash", 10_000m, null, null,
            "The USD cash balance is stated on only one side; a missing balance is not treated as zero."));
        report.MonetaryBreaks.Should().Contain(b => b.Measure == "CostBasis" && b.Difference == null && b.Note.StartsWith("Unverified"));

        var later = Stage(CanonicalFile(asOf: "2026-12-01"));
        HoldingsReconciler.Reconcile(HoldingsReconciler.FromStage(source), HoldingsReconciler.FromStage(later))
            .Status.Should().Be(HoldingsReconciliationStatus.NotComparable);
    }

    [Fact]
    public async Task ExportAndReimport_PreservesIdentityPrecisionAndMissingValues_AndReportsLoss()
    {
        var service = Service(out _);
        var profile = await service.SaveProfileAsync(Tenant, Company, LegacyProfile(), "operator-a");
        var source = await service.StageAsync(Tenant, Company, "operator-a", profile.Profile.ProfileId, "legacy.csv", Bytes(string.Join('\n',
            "Kind;Portfolio;Valued;Symbol;Class;Units;Direction;UnitCost;Cash;Ref;Desk",
            "SEC;ACCT-001;30.11.2026;AAPL;Equity;100,5;L;10,125;;r1;alpha",
            "SEC;ACCT-001;30.11.2026;MSFT;Equity;3;S;;;r2;alpha",
            "CSH;ACCT-001;30.11.2026;;;;;;1000,10;r3;alpha")));

        var export = HoldingsSnapshotCsvWriter.FromStage(source);
        export.OmittedFields.Should().ContainSingle(f => f.Contains("Desk"));
        export.Csv.Should().Contain("100.5").And.Contain("10.125").And.Contain("1000.10");

        var reimported = await service.StageAsync(Tenant, Company, "operator-b", HoldingsSnapshotSchema.CanonicalProfileId, "export.csv",
            new MemoryStream(Encoding.UTF8.GetBytes(export.Csv)));
        reimported.Status.Should().Be(HoldingsStageStatus.Ready);
        reimported.ControlTotals.Should().BeEquivalentTo(source.ControlTotals);
        reimported.Rows.Single(r => r.InstrumentId == "MSFT").CostBasisPerUnit.Should().BeNull("missing cost stays missing across the round trip");
        reimported.Rows.Single(r => r.InstrumentId == "MSFT").Quantity.Should().Be(-3m);
        reimported.Rows.Select(r => r.SourceRecordId).Should().BeEquivalentTo(["r1", "r2", "r3"]);
        HoldingsReconciler.Reconcile(HoldingsReconciler.FromStage(source), HoldingsReconciler.FromStage(reimported))
            .QuantityBreaks.Should().BeEmpty();

        var broker = new PortfolioSummary("alpaca", "ACCT-001", 5000m, 100m, 200m,
            [new PortfolioPosition("AAPL", 2m, 300m, 100m, 100m, "us_equity", "NASDAQ")], new DateTimeOffset(2026, 11, 30, 21, 0, 0, TimeSpan.Zero));
        var brokerExport = HoldingsSnapshotCsvWriter.FromSnapshot(broker);
        brokerExport.OmittedFields.Should().HaveCount(4).And.Contain(f => f.Contains("unrealizedPnL"));
        brokerExport.Csv.Split('\n')[1].Should().Be("1,position,ACCT-001,2026-11-30,TICKER,AAPL,us_equity,2,USD,100,300,,");
    }

    [Fact]
    public void BrokerRunCommandHash_IsUnchangedByTheOptionalFileSource()
    {
        var request = new PortfolioImportRunRequest(Guid.Empty, "alpaca", new(BrokerAccountId: "a"),
            new("t", "c", "f", Guid.Empty, Guid.Empty, Guid.Empty, new DateOnly(2026, 1, 1), "actor"));
        JsonSerializer.Serialize(request).Should().NotContain("FileSource",
            "retained broker runs keep their original command hashes");
    }

    private static IEnumerable<string> Codes(HoldingsMigrationStage stage, int row)
        => stage.Diagnostics.Where(d => d.RowNumber == row).Select(d => d.Code);

    private static HoldingsMigrationProfile LegacyProfile() => new(
        "legacy-pms", "legacy-pms",
        new Dictionary<string, string>
        {
            ["record_type"] = "Kind",
            ["account_id"] = "Portfolio",
            ["as_of_date"] = "Valued",
            ["instrument_id"] = "Symbol",
            ["asset_class"] = "Class",
            ["quantity"] = "Units",
            ["side"] = "Direction",
            ["cost_basis_per_unit"] = "UnitCost",
            ["amount"] = "Cash",
            ["source_record_id"] = "Ref"
        },
        DateFormat: "dd.MM.yyyy",
        DecimalConvention: HoldingsDecimalConvention.Comma,
        QuantityConvention: HoldingsQuantityConvention.UnsignedWithSide,
        Constants: new Dictionary<string, string> { ["currency"] = "USD", ["instrument_id_type"] = "TICKER" },
        RecordTypeValues: new Dictionary<string, string> { ["SEC"] = "position", ["CSH"] = "cash" },
        SideValues: new Dictionary<string, string> { ["L"] = "long", ["S"] = "short" },
        Delimiter: ';');

    private static HoldingsMigrationStage Stage(string csv)
        => HoldingsSnapshotStager.Stage(Encoding.UTF8.GetBytes(csv), "h.csv", HoldingsMigrationProfiles.CanonicalRecord,
            Tenant, Company, "operator-a", DateTimeOffset.UnixEpoch);

    private static MemoryStream Bytes(string csv) => new(Encoding.UTF8.GetBytes(csv));

    private static HoldingsMigrationAcceptRequest AcceptRequest(HoldingsMigrationStage stage)
        => new(Guid.Parse("11111111-2222-4333-8444-555555555555"), stage.StageHash, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            PrepareOpeningBalances: true);

    private static PortfolioImportAccountingScope Scope(DateOnly asOf)
        => new(Tenant, Company, "fund-a", Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"), Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002"),
            Guid.Parse("aaaaaaaa-0000-4000-8000-000000000003"), asOf, "operator-a", Guid.Parse("aaaaaaaa-0000-4000-8000-000000000004"));

    private HoldingsMigrationService Service(out Queue queue)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "appsettings.json");
        if (!File.Exists(path))
            File.WriteAllText(path, JsonSerializer.Serialize(new AppConfig(DataRoot: Path.Combine(_root, "data"))));
        var config = new ConfigStore(path);
        var watchlists = new WatchlistService(config);
        using var offline = new HttpClient(new OfflineHandler());
        queue = new Queue { Id = _draftId };
        var runs = new PortfolioImportRunService(config, new PortfolioImportService(config, watchlists, offline), watchlists, queue);
        return new HoldingsMigrationService(config, runs);
    }

    internal sealed class Queue : IPortfolioOpeningBalanceQueue
    {
        public int Calls { get; private set; }
        public Guid Id { get; init; }
        public Task<Guid> QueueAsync(PortfolioImportRun run, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Id);
        }
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("A file migration never reads a broker.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
