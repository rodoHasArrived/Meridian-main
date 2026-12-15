using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Application.Subscriptions.Services;
using Meridian.Application.UI;
using Meridian.Core.Config;

namespace Meridian.Tests.Application.Subscriptions;

/// <summary>
/// Account-activity exchange (<c>meridian.account-activity</c> v1): financial translation, stable
/// identity and corrections across imports, hash-bound retention, round-trip, and the hybrid
/// migration roll-forward (opening holdings + activity = closing holdings). Every expected value is
/// computed by hand from the synthetic fixtures in the comments, never by the code under test.
/// </summary>
public sealed class AccountActivityExchangeTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private const string Header = "schema_version,activity_type,account_id,trade_date,settlement_date,instrument_id_type,instrument_id,quantity,price,gross_amount,fees,net_cash_amount,currency,source_transaction_id,source_revision";
    private const string HoldingsHeader = "schema_version,record_type,account_id,as_of_date,instrument_id_type,instrument_id,asset_class,quantity,currency,cost_basis_per_unit,market_value,amount,source_record_id";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-activity-exchange-" + Guid.NewGuid().ToString("N"));

    // Fixture A: buy 100 EXAMPLE @ 10 with a 5 commission: gross 1,000, cash out 1,005, +100 units.
    private const string FixtureABuy = "1,buy,ACCT-001,2026-12-02,2026-12-04,TICKER,EXAMPLE,100,10,1000.00,5.00,-1005.00,USD,T-1,1";

    private static string File(params string[] rows) => string.Join('\n', new[] { Header }.Concat(rows)) + "\n";

    [Fact]
    public void FixtureA_KeepsQuantityPriceGrossFeesAndCashDistinct()
    {
        var stage = Stage(File(FixtureABuy));

        stage.Status.Should().Be(ActivityStageStatus.Ready);
        stage.HistoryClaim.Should().Be("SuppliedActivityOnly");
        var row = stage.Rows.Should().ContainSingle().Subject;
        row.ActivityType.Should().Be(AccountActivityType.Buy);
        row.Quantity.Should().Be(100m);
        row.Price.Should().Be(10m);
        row.GrossAmount.Should().Be(1_000m);
        row.Fees.Should().Be(5m);
        row.NetCashAmount.Should().Be(-1_005m, "a buy pays the gross consideration plus the commission");
        row.PositionDelta.Should().Be(100m);
        var usd = stage.ControlTotals.Currencies.Should().ContainSingle().Subject;
        (usd.Outflows, usd.Inflows, usd.NetCash, usd.KnownFees).Should().Be((1_005m, 0m, -1_005m, 5m));
        stage.ControlTotals.Instruments.Should().ContainSingle().Which.Should().Be(new ActivityInstrumentTotal("TICKER:EXAMPLE:USD", 100m, 0m, 100m));
    }

    [Fact]
    public void CashArithmetic_RejectsInconsistentRowsAndNeverTreatsMissingFeesAsZero()
    {
        var stage = Stage(File(
            "1,buy,ACCT-001,2026-12-02,,TICKER,EXAMPLE,100,10,1000.00,5.00,-1000.00,USD,T-1,1",
            "1,buy,ACCT-001,2026-12-02,,TICKER,OTHER,100,10,1000.00,,-1005.00,USD,T-2,1",
            "1,sell,ACCT-001,2026-12-03,,TICKER,OTHER,10,10,100.00,,-1.00,USD,T-3,1"));

        stage.Status.Should().Be(ActivityStageStatus.ReadyWithExclusions);
        stage.Rows[0].Disposition.Should().Be(ActivityRowDisposition.Rejected);
        stage.Diagnostics.Should().Contain(d => d.RowNumber == 2 && d.Code == "CashArithmeticMismatch" && d.Message.Contains("-1005"));
        var unknownFees = stage.Rows[1];
        unknownFees.Disposition.Should().Be(ActivityRowDisposition.Accepted);
        unknownFees.Fees.Should().BeNull("an unstated fee is unknown, not zero");
        stage.Diagnostics.Should().Contain(d => d.RowNumber == 3 && d.Code == "UnknownFees" && d.Message.Contains("5.00 of net cash is unattributed"));
        stage.Rows[2].Disposition.Should().Be(ActivityRowDisposition.Rejected, "a sale cannot take cash out of the account when no fee is stated");
        stage.ControlTotals.Currencies.Single().UnknownFeeRows.Should().Be(1);
    }

    [Fact]
    public async Task ExternalProfile_TranslatesOutflowPositiveSignsCommaDecimalsAndActivityCodesExplicitly()
    {
        var service = Services(out _);
        var profile = await service.SaveProfileAsync(Tenant, Company, LegacyProfile(), "operator-a");
        var file = string.Join('\n',
            "Art;Depot;Datum;Valuta;ISIN;Stueck;Kurs;Brutto;Gebuehr;Betrag;Waehrung;Buchung;Notiz",
            "KAUF;DEPOT-9;02.12.2026;04.12.2026;US0000000001;100;10,00;1000,00;5,00;1005,00;USD;B-1;x",
            "DIV;DEPOT-9;03.12.2026;03.12.2026;US0000000001;;;50,00;7,50;-42,50;USD;B-2;x",
            "EINZ;DEPOT-9;05.12.2026;05.12.2026;;;;;;-200,00;EUR;B-3;x");

        var stage = await service.StageAsync(Tenant, Company, "operator-a", profile.Profile.ProfileId, "depot.csv", Bytes(file));

        stage.Status.Should().Be(ActivityStageStatus.Ready);
        stage.SourceSystem.Should().Be("legacy-broker");
        stage.UnmappedColumns.Should().Equal("Notiz");
        stage.Rows.Select(r => (r.ActivityType, r.NetCashAmount)).Should().Equal(
            (AccountActivityType.Buy, -1_005m),
            (AccountActivityType.Dividend, 42.50m),
            (AccountActivityType.Deposit, 200m));
        stage.Rows[0].InstrumentIdType.Should().Be("ISIN", "declared once as a profile constant");
        stage.Rows[0].Price.Should().Be(10.00m);
        stage.Rows[1].Fees.Should().Be(7.50m, "50.00 gross less 7.50 withheld is the 42.50 received");
        stage.ControlTotals.Currencies.Select(c => (c.Currency, c.NetCash))
            .Should().Equal(("EUR", 200m), ("USD", -962.50m));
    }

    [Fact]
    public void ProfileValidation_RequiresAnExplicitCashSignConventionAndRefusesDefaultedAmounts()
    {
        var errors = AccountActivityProfiles.Validate(LegacyProfile() with
        {
            CashSign = null,
            Constants = new Dictionary<string, string> { ["instrument_id_type"] = "ISIN", ["net_cash_amount"] = "0" }
        });

        errors.Should().Contain(e => e.Contains("sign convention"));
        errors.Should().Contain(e => e.Contains("'net_cash_amount' cannot be a constant"));
        AccountActivityProfiles.Validate(LegacyProfile() with { ActivityTypeValues = new Dictionary<string, string> { ["X"] = "purchase" } })
            .Should().Contain(e => e.Contains("'purchase'"));
    }

    [Fact]
    public void UnsignedConvention_RejectsSignedAmountsAndUnknownActivityCodesAreNeverGuessed()
    {
        var profile = AccountActivityProfiles.Canonical with { ProfileId = "unsigned", CashSign = ActivityCashSignConvention.UnsignedByActivityType };
        var record = new AccountActivityProfileRecord(profile, 1, AccountActivityProfiles.Hash(profile), "t", DateTimeOffset.UnixEpoch);
        var stage = AccountActivityStager.Stage(Encoding.UTF8.GetBytes(File(
                "1,withdrawal,ACCT-001,2026-12-02,,,,,,,,250.00,USD,W-1,1",
                "1,withdrawal,ACCT-001,2026-12-02,,,,,,,,-250.00,USD,W-2,1",
                "1,purchase,ACCT-001,2026-12-02,,TICKER,X,1,1,1,,1,USD,W-3,1")),
            "a.csv", record, AccountActivityRegisterSnapshot.Empty, Tenant, Company, "operator-a", DateTimeOffset.UnixEpoch);

        stage.Rows[0].NetCashAmount.Should().Be(-250m, "the activity type states the direction of an unsigned amount");
        stage.Diagnostics.Should().Contain(d => d.RowNumber == 3 && d.Code == "SignedAmountUnderUnsignedConvention");
        stage.Diagnostics.Should().Contain(d => d.RowNumber == 4 && d.Code == "UnsupportedActivityType");
    }

    [Fact]
    public void InFileIdentity_CountsExactRepeatsOnceSupersedesOlderRevisionsAndRejectsReusedIdentities()
    {
        var stage = Stage(File(
            FixtureABuy,
            FixtureABuy,
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,100.00,USD,D-1,1",
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,120.00,USD,D-1,2",
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,10.00,USD,D-2,1",
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,11.00,USD,D-2,1"));

        stage.Rows.Select(r => r.Disposition).Should().Equal(
            ActivityRowDisposition.Accepted, ActivityRowDisposition.Duplicate,
            ActivityRowDisposition.Superseded, ActivityRowDisposition.Accepted,
            ActivityRowDisposition.Rejected, ActivityRowDisposition.Rejected);
        stage.Diagnostics.Should().Contain(d => d.Code == "ConflictingRowsInFile" && d.RowNumber == 6);
        // Effective: buy -1,005 and the revision-2 deposit +120 → net -885; the duplicate is not doubled.
        stage.ControlTotals.Currencies.Single().NetCash.Should().Be(-885m);
        stage.ControlTotals.Instruments.Single().NetQuantity.Should().Be(100m);
    }

    [Fact]
    public async Task FixtureB_RepeatedImportIsUnchangedAndRetainsNothingTwice()
    {
        var service = Services(out _);
        var first = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "a.csv", Bytes(File(FixtureABuy)));
        first.Rows.Single().Classification.Should().Be(ActivityRegisterClassification.New);
        var receipt = await service.RetainAsync(first, new(first.StageHash), "operator-a");
        (receipt.NewTransactions, receipt.Revisions, receipt.RegisterEntries).Should().Be((1, 0, 1));

        var replay = await service.RetainAsync(first, new(first.StageHash), "operator-a");
        replay.AlreadyRetained.Should().BeTrue("a retried retention repeats nothing");
        replay.RegisterEntries.Should().Be(1);

        var again = await service.StageAsync(Tenant, Company, "operator-b", AccountActivitySchema.CanonicalProfileId, "a.csv", Bytes(File(FixtureABuy)));
        again.StageId.Should().NotBe(first.StageId, "the register head the file is classified against has moved");
        again.Rows.Single().Classification.Should().Be(ActivityRegisterClassification.Unchanged);
        again.Diagnostics.Should().NotContain(d => d.Severity == HoldingsDiagnosticSeverity.Blocking);
        var second = await service.RetainAsync(again, new(again.StageHash), "operator-b");
        (second.NewTransactions, second.Unchanged, second.RegisterEntries).Should().Be((0, 1, 1));

        var register = await service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001");
        register.Entries.Should().ContainSingle("the position and cash effect of T-1 exist exactly once");
    }

    [Fact]
    public async Task FixtureI_CorrectionNeedsAHigherRevisionAndPreservesTheOriginalObservation()
    {
        var service = Services(out _);
        await StageAndRetain(service, File("1,deposit,ACCT-001,2026-12-01,,,,,,,,100.00,USD,X-1,1"));

        var reused = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "b.csv",
            Bytes(File("1,deposit,ACCT-001,2026-12-01,,,,,,,,120.00,USD,X-1,1")));
        reused.Rows.Single().Classification.Should().Be(ActivityRegisterClassification.Conflict);
        reused.Status.Should().Be(ActivityStageStatus.ReadyWithExclusions);
        reused.Diagnostics.Should().ContainSingle(d => d.Code == "ConflictingRevision")
            .Which.Message.Should().Contain("net_cash_amount 100 -> 120");
        await FluentActions.Awaiting(() => service.RetainAsync(reused, new(reused.StageHash), "operator-a"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*retainWithExclusions*");
        var consented = await service.RetainAsync(reused, new(reused.StageHash, RetainWithExclusions: true), "operator-a");
        (consented.NewTransactions, consented.Revisions, consented.Excluded).Should().Be((0, 0, 1), "a $120 observation never becomes an unrelated transaction");

        var corrected = await StageAndRetain(service, File("1,deposit,ACCT-001,2026-12-01,,,,,,,,120.00,USD,X-1,2"));
        corrected.Rows.Single().Classification.Should().Be(ActivityRegisterClassification.Revision);

        var register = await service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001");
        register.Entries.Select(e => (e.SourceRevision, e.Row.NetCashAmount)).Should().Equal((1, (decimal?)100m), (2, (decimal?)120m));
        register.Entries[1].SupersedesContentHash.Should().Be(register.Entries[0].ContentHash);
        register.Latest().Single().Value.Row.NetCashAmount.Should().Be(120m);
        var export = AccountActivityCsvWriter.FromRegister(register);
        export.Rows.Should().Be(1);
        export.OmittedFields.Should().Contain(f => f.Contains("1 earlier revisions"));

        var stale = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "c.csv",
            Bytes(File("1,deposit,ACCT-001,2026-12-01,,,,,,,,100.00,USD,X-1,1")));
        stale.Rows.Single().Classification.Should().Be(ActivityRegisterClassification.Stale);
    }

    [Fact]
    public async Task FixtureF_RetentionIsBoundToThePreviewedProfileRevisionAndRegisterHead()
    {
        var service = Services(out _);
        var profile = await service.SaveProfileAsync(Tenant, Company, LegacyProfile(), "operator-a");
        const string file = "Art;Depot;Datum;Valuta;ISIN;Stueck;Kurs;Brutto;Gebuehr;Betrag;Waehrung;Buchung\nEINZ;DEPOT-9;05.12.2026;05.12.2026;;;;;;-200,00;EUR;B-3";
        var stage = await service.StageAsync(Tenant, Company, "operator-a", profile.Profile.ProfileId, "d.csv", Bytes(file));
        stage.Status.Should().Be(ActivityStageStatus.Ready);

        await FluentActions.Awaiting(() => service.RetainAsync(stage, new(new string('0', 64)), "operator-a"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*previewed stage*");
        await service.SaveProfileAsync(Tenant, Company, LegacyProfile() with { DateFormat = "dd.MM.yy" }, "operator-a");
        await FluentActions.Awaiting(() => service.RetainAsync(stage, new(stage.StageHash), "operator-a"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed from revision 1 to 2*restage*");

        // Two previews of different files against the same (empty) register: only the first retention may land.
        var x = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "x.csv", Bytes(File(FixtureABuy)));
        var y = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "y.csv",
            Bytes(File("1,deposit,ACCT-001,2026-12-01,,,,,,,,100.00,USD,D-9,1")));
        await service.RetainAsync(y, new(y.StageHash), "operator-a");
        await FluentActions.Awaiting(() => service.RetainAsync(x, new(x.StageHash), "operator-a"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*register changed after this preview*");
    }

    [Fact]
    public async Task ConcurrentRetentionsOfPreviewsAgainstTheSameHead_AdmitExactlyOne()
    {
        var service = Services(out _);
        var stages = new List<AccountActivityStage>();
        for (var i = 0; i < 4; i++)
            stages.Add(await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, $"{i}.csv",
                Bytes(File($"1,deposit,ACCT-001,2026-12-01,,,,,,,,{i + 1}.00,USD,C-{i},1"))));

        var outcomes = await Task.WhenAll(stages.Select(async s =>
        {
            try
            { await service.RetainAsync(s, new(s.StageHash), "operator-a"); return true; }
            catch (InvalidOperationException) { return false; }
        }));

        outcomes.Count(o => o).Should().Be(1);
        (await service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001")).Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task FixtureD_RollForwardReconcilesOpeningPlusActivityToClosingOnTheStatedCashBasis()
    {
        var service = Services(out var holdings);
        // Opening 30 Nov: AAPL 100, MSFT 250, USD 10,000.
        var opening = await StageHoldings(holdings, "2026-11-30", "100", "250", "10000.00");
        // Buy 10 AAPL @10 + 5 fee (-105, settles 4 Dec); MSFT dividend +50; deposit +1,000;
        // sell 50 MSFT @4 - 1 fee (+199, trades 8 Dec, settles 10 Dec).
        var activity = await StageAndRetain(service, File(
            "1,buy,ACCT-001,2026-12-02,2026-12-04,TICKER,AAPL,10,10,100.00,5.00,-105.00,USD,R-1,1",
            "1,dividend,ACCT-001,2026-12-03,2026-12-03,TICKER,MSFT,,,50.00,0.00,50.00,USD,R-2,1",
            "1,deposit,ACCT-001,2026-12-05,2026-12-05,,,,,,,1000.00,USD,R-3,1",
            "1,sell,ACCT-001,2026-12-08,2026-12-10,TICKER,MSFT,50,4,200.00,1.00,199.00,USD,R-4,1",
            "1,deposit,ACCT-001,2026-11-20,2026-11-20,,,,,,,5.00,USD,R-0,1"));
        // Closing 9 Dec: AAPL 110, MSFT 200, USD 10,000 - 105 + 50 + 1,000 + 199 = 11,144 (trade date).
        var closing = await StageHoldings(holdings, "2026-12-09", "110", "200", "11144.00");

        var tradeBasis = await service.RollForwardAsync(Tenant, Company, opening.StageId, closing.StageId,
            ActivityCashDateBasis.TradeDate, activity.StageId, null);
        tradeBasis.Status.Should().Be(HoldingsReconciliationStatus.Reconciled);
        tradeBasis.HistoryClaim.Should().Be("ActivityBetweenSnapshots");
        tradeBasis.Instruments.Select(i => (i.InstrumentKey, i.Opening, i.ActivityDelta, i.ExpectedClosing))
            .Should().Equal(("TICKER:AAPL:USD", 100m, 10m, 110m), ("TICKER:MSFT:USD", 250m, -50m, 200m));
        var usd = tradeBasis.Cash.Single();
        (usd.Opening, usd.ActivityNet, usd.ExpectedClosing, usd.ActualClosing).Should().Be(((decimal?)10_000m, 1_144m, (decimal?)11_144m, (decimal?)11_144m));
        tradeBasis.ActivityRowsOutsideWindow.Should().Be(1, "the 20 Nov deposit precedes the opening snapshot");
        tradeBasis.Notes.Should().Contain(n => n.Contains("does not establish any history before the opening snapshot"));

        // On settlement basis the sale (settles 10 Dec) is outside the window: 10,945 expected, 199 unexplained.
        var settlementBasis = await service.RollForwardAsync(Tenant, Company, opening.StageId, closing.StageId,
            ActivityCashDateBasis.SettlementDate, null, "meridian");
        settlementBasis.Status.Should().Be(HoldingsReconciliationStatus.Breaks);
        var settled = settlementBasis.Cash.Single();
        (settled.ExpectedClosing, settled.Difference, settled.Status).Should().Be(((decimal?)10_945m, (decimal?)199m, RollForwardLineStatus.Break));
        settlementBasis.Instruments.Should().OnlyContain(i => i.Status == RollForwardLineStatus.Matched, "quantities roll on trade date");
    }

    [Fact]
    public async Task FixtureJ_MatchingCountsWithDifferentBalancesAreBreaksAndUnknownCurrenciesAreNotZero()
    {
        var service = Services(out var holdings);
        var opening = await StageHoldings(holdings, "2026-11-30", "100", "250", "10000.00");
        var activity = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "a.csv", Bytes(File(
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,500.00,USD,J-1,1",
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,50.00,EUR,J-2,1",
            "1,buy,ACCT-001,2026-12-02,,TICKER,NVDA,3,1,3.00,0,-3.00,USD,J-3,1")));
        // Same record counts as expected (2 positions + 1 cash), but cash 10,400 instead of 10,497 and NVDA missing.
        var closing = await StageHoldings(holdings, "2026-12-09", "100", "250", "10400.00");

        var report = await service.RollForwardAsync(Tenant, Company, opening.StageId, closing.StageId,
            ActivityCashDateBasis.TradeDate, activity.StageId, null);

        report.Status.Should().Be(HoldingsReconciliationStatus.Breaks);
        report.Cash.Single(c => c.Currency == "USD").Difference.Should().Be(-97m, "10,000 + 500 - 3 = 10,497 expected");
        var eur = report.Cash.Single(c => c.Currency == "EUR");
        eur.Status.Should().Be(RollForwardLineStatus.NotComparable);
        eur.Note.Should().Contain("not treated as zero");
        report.Instruments.Single(i => i.InstrumentKey == "TICKER:NVDA:USD").Difference.Should().Be(-3m);
    }

    [Fact]
    public async Task FixtureH_CanonicalExportRoundTripsTheSameEconomicContent()
    {
        var service = Services(out _);
        var profile = await service.SaveProfileAsync(Tenant, Company, LegacyProfile(), "operator-a");
        var source = string.Join('\n',
            "Art;Depot;Datum;Valuta;ISIN;Stueck;Kurs;Brutto;Gebuehr;Betrag;Waehrung;Buchung",
            "KAUF;DEPOT-9;02.12.2026;04.12.2026;US0000000001;100;10,00;1000,00;5,00;1005,00;USD;B-1",
            "VERK;DEPOT-9;03.12.2026;;US0000000001;40;12,5;500,00;;-498,10;USD;B-2",
            "EINZ;DEPOT-9;05.12.2026;05.12.2026;;;;;;-200,00;EUR;B-3");
        var original = await service.StageAsync(Tenant, Company, "operator-a", profile.Profile.ProfileId, "depot.csv", Bytes(source));
        await service.RetainAsync(original, new(original.StageHash), "operator-a");

        var export = AccountActivityCsvWriter.FromRegister(await service.GetRegisterAsync(Tenant, Company, "legacy-broker", "DEPOT-9"));
        var reimported = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "export.csv",
            new MemoryStream(Encoding.UTF8.GetBytes(export.Csv)));

        reimported.Status.Should().Be(ActivityStageStatus.Ready);
        reimported.Rows.Select(r => r.ContentHash).Should().BeEquivalentTo(original.Rows.Select(r => r.ContentHash),
            "identity, dates, units, price, gross, fees, net cash and currency survive the canonical round-trip");
        var sale = reimported.Rows.Single(r => r.SourceTransactionId == "B-2");
        (sale.Fees, sale.SettlementDate, sale.NetCashAmount).Should().Be(((decimal?)null, (DateOnly?)null, (decimal?)498.10m),
            "unknown fees and an unknown settlement date stay unknown");
        export.OmittedFields.Should().Contain(f => f.Contains("source provenance"));
    }

    [Fact]
    public void UntrustedInput_FormulaTextTransfersWithCashAndOtherSchemaVersionsAreRefused()
    {
        var stage = Stage(File(
            "1,buy,ACCT-001,2026-12-02,,TICKER,=HYPERLINK(1),1,1,1.00,0,-1.00,USD,F-1,1",
            "1,transfer_in,ACCT-001,2026-12-02,,TICKER,AAPL,5,,,,-50.00,USD,F-2,1",
            "2,deposit,ACCT-001,2026-12-02,,,,,,,,1.00,USD,F-3,1",
            "1,deposit,ACCT-001,2026-12-02,2026-12-01,,,,,,,1.00,USD,F-4,1"));

        stage.Rows.Should().OnlyContain(r => r.Disposition == ActivityRowDisposition.Rejected);
        stage.Diagnostics.Select(d => d.Code).Should().Contain(["UntrustedFormulaText", "FieldNotApplicable", "UnsupportedSchemaVersion", "SettlementBeforeTrade"]);
        var rejections = AccountActivityCsvWriter.Rejections(stage);
        rejections.Split('\n').SelectMany(line => line.Split(',')).Should().NotContain(cell => cell.StartsWith('='),
            "rejected values are exported formula-neutralized");
    }

    [Fact]
    public async Task SchemaDriftAndTamperedEvidence_FailClosed()
    {
        var service = Services(out _);
        var drifted = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "a.csv",
            Bytes(Header.Replace("net_cash_amount", "amount", StringComparison.Ordinal) + "\n" + FixtureABuy));
        drifted.Status.Should().Be(ActivityStageStatus.Blocked);
        drifted.Diagnostics.Should().Contain(d => d.Code == "MissingMappedColumn" && d.Field == "net_cash_amount");
        await FluentActions.Awaiting(() => service.RetainAsync(drifted, new(drifted.StageHash), "operator-a"))
            .Should().ThrowAsync<InvalidOperationException>();

        await StageAndRetain(service, File(FixtureABuy));
        var path = Directory.GetFiles(Path.Combine(_root, "data", "account-activity-exchange"), "*.json", SearchOption.AllDirectories)
            .Single(p => p.Contains($"{Path.DirectorySeparatorChar}registers{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var json = JsonNode.Parse(await System.IO.File.ReadAllTextAsync(path))!;
        json[0]!["row"]!["netCashAmount"] = -1m;
        await System.IO.File.WriteAllTextAsync(path, json.ToJsonString());
        await FluentActions.Awaiting(() => service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001"))
            .Should().ThrowAsync<InvalidDataException>().WithMessage("*hash-chain*");
    }

    [Fact]
    public async Task HigherRevisionWithSameContent_AdvancesTheHighWaterMarkSoOlderRevisionsCannotReplaceIt()
    {
        var service = Services(out _);
        await StageAndRetain(service, File("1,deposit,ACCT-001,2026-12-01,,,,,,,,100.00,USD,H-1,1"));
        var acknowledged = await StageAndRetain(service, File("1,deposit,ACCT-001,2026-12-01,,,,,,,,100.00,USD,H-1,3"));
        acknowledged.Rows.Single().Classification.Should().Be(ActivityRegisterClassification.Unchanged);

        var outOfOrder = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "late.csv",
            Bytes(File("1,deposit,ACCT-001,2026-12-01,,,,,,,,120.00,USD,H-1,2")));

        outOfOrder.Rows.Single().Classification.Should().Be(ActivityRegisterClassification.Stale, "revision 3 was already acknowledged");
        var register = await service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001");
        register.Latest().Single().Value.SourceRevision.Should().Be(3);
        register.Latest().Single().Value.Row.NetCashAmount.Should().Be(100m);
    }

    [Fact]
    public async Task IdentitiesThatCanonicalExportWouldRewrite_AreRefusedAtStaging()
    {
        var stage = Stage(File(
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,1.00,USD,T;=1,1",
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,1.00,USD,T;-A,1",
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,1.00,USD,T;1,1"));

        stage.Rows.Select(r => r.Disposition).Should().Equal(
            ActivityRowDisposition.Rejected, ActivityRowDisposition.Rejected, ActivityRowDisposition.Accepted);

        var service = Services(out _);
        var retained = await StageAndRetain(service, File("1,deposit,ACCT-001,2026-12-01,,,,,,,,1.00,USD,T;1,1"));
        var export = AccountActivityCsvWriter.FromRegister(await service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001"));
        var again = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "export.csv",
            new MemoryStream(Encoding.UTF8.GetBytes(export.Csv)));
        again.Rows.Single().SourceTransactionId.Should().Be(retained.Rows.Single().SourceTransactionId);
        again.Rows.Single().Classification.Should().Be(ActivityRegisterClassification.Unchanged);
    }

    [Fact]
    public void UndefinedCashSignConvention_IsRefusedRatherThanReadAsUnsigned()
    {
        var undefined = AccountActivityProfiles.Canonical with { ProfileId = "undefined-sign", CashSign = (ActivityCashSignConvention)3 };

        AccountActivityProfiles.Validate(undefined).Should().Contain(e => e.Contains("sign convention"));
        var record = new AccountActivityProfileRecord(undefined, 1, AccountActivityProfiles.Hash(undefined), "t", DateTimeOffset.UnixEpoch);
        FluentActions.Invoking(() => AccountActivityStager.Stage(Encoding.UTF8.GetBytes(File(FixtureABuy)), "a.csv", record,
                AccountActivityRegisterSnapshot.Empty, Tenant, Company, "operator-a", DateTimeOffset.UnixEpoch))
            .Should().Throw<ArgumentException>().WithMessage("*sign convention*");
    }

    [Fact]
    public async Task OutOfRangeNumbersAndUndefinedCashDateBases_AreRefusedWithoutFailingTheFile()
    {
        var stage = Stage(File(
            "1,buy,ACCT-001,2026-12-02,,TICKER,BIG,100000000000000000000,100000000000000000000,1,0,-1,USD,O-1,1",
            FixtureABuy));

        stage.Rows[0].Disposition.Should().Be(ActivityRowDisposition.Rejected);
        stage.Diagnostics.Should().Contain(d => d.RowNumber == 2 && d.Code == "NumberOutOfRange");
        stage.Rows[1].Disposition.Should().Be(ActivityRowDisposition.Accepted, "one oversized row does not stop the rest of the file");

        var service = Services(out var holdings);
        var opening = await StageHoldings(holdings, "2026-11-30", "100", "250", "10000.00");
        var closing = await StageHoldings(holdings, "2026-12-09", "100", "250", "10000.00");
        await FluentActions.Awaiting(() => service.RollForwardAsync(Tenant, Company, opening.StageId, closing.StageId,
                (ActivityCashDateBasis)2, null, "meridian"))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*cash date basis*");
    }

    private async Task<AccountActivityStage> StageAndRetain(AccountActivityExchangeService service, string csv)
    {
        var stage = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "f.csv", Bytes(csv));
        await service.RetainAsync(stage, new(stage.StageHash), "operator-a");
        return stage;
    }

    private static async Task<HoldingsMigrationStage> StageHoldings(HoldingsMigrationService holdings, string asOf, string aapl, string msft, string usd)
    {
        var csv = string.Join('\n', HoldingsHeader,
            $"1,position,ACCT-001,{asOf},TICKER,AAPL,us_equity,{aapl},USD,10.00,,,",
            $"1,position,ACCT-001,{asOf},TICKER,MSFT,us_equity,{msft},USD,4.00,,,",
            $"1,cash,ACCT-001,{asOf},,,,,USD,,,{usd},") + "\n";
        var stage = await holdings.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, $"h-{asOf}.csv", Bytes(csv));
        stage.Status.Should().Be(HoldingsStageStatus.Ready);
        return stage;
    }

    private static AccountActivityProfile LegacyProfile() => new(
        "legacy-broker-depot",
        "legacy-broker",
        new Dictionary<string, string>
        {
            ["activity_type"] = "Art",
            ["account_id"] = "Depot",
            ["trade_date"] = "Datum",
            ["settlement_date"] = "Valuta",
            ["instrument_id"] = "ISIN",
            ["quantity"] = "Stueck",
            ["price"] = "Kurs",
            ["gross_amount"] = "Brutto",
            ["fees"] = "Gebuehr",
            ["net_cash_amount"] = "Betrag",
            ["currency"] = "Waehrung",
            ["source_transaction_id"] = "Buchung"
        },
        ActivityCashSignConvention.OutflowPositive,
        DateFormat: "dd.MM.yyyy",
        DecimalConvention: HoldingsDecimalConvention.Comma,
        Constants: new Dictionary<string, string> { ["instrument_id_type"] = "ISIN" },
        ActivityTypeValues: new Dictionary<string, string> { ["KAUF"] = "buy", ["VERK"] = "sell", ["DIV"] = "dividend", ["EINZ"] = "deposit" },
        Delimiter: ';');

    private static AccountActivityStage Stage(string csv)
        => AccountActivityStager.Stage(Encoding.UTF8.GetBytes(csv), "a.csv", AccountActivityProfiles.CanonicalRecord,
            AccountActivityRegisterSnapshot.Empty, Tenant, Company, "operator-a", DateTimeOffset.UnixEpoch);

    private static MemoryStream Bytes(string csv) => new(Encoding.UTF8.GetBytes(csv));

    private AccountActivityExchangeService Services(out HoldingsMigrationService holdings)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "appsettings.json");
        if (!System.IO.File.Exists(path))
            System.IO.File.WriteAllText(path, JsonSerializer.Serialize(new AppConfig(DataRoot: Path.Combine(_root, "data"))));
        var config = new ConfigStore(path);
        var watchlists = new WatchlistService(config);
        using var offline = new HttpClient(new OfflineHandler());
        var runs = new PortfolioImportRunService(config, new PortfolioImportService(config, watchlists, offline), watchlists,
            new HoldingsMigrationTests.Queue { Id = Guid.NewGuid() });
        holdings = new HoldingsMigrationService(config, runs);
        return new AccountActivityExchangeService(config, holdings);
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("An activity exchange never reads a broker.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
