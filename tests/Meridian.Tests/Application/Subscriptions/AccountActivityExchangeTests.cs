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

    private const string MeasuredHeader = Header + ",principal,accrued_interest,interest,commission,withholding_tax,other_fees\n";
    private const string Bond = "1,buy,ACCT-001,2026-12-02,,ISIN,EXAMPLE,100,,1000,5,-1017,USD,B-1,1,1000,12,,3,0,2";
    private const string Loan = "1,loan_repayment,ACCT-001,2026-12-02,,,,,,,1,107,EUR,L-1,1,100,,10,0,2,1";

    [Fact]
    public async Task CustomActivityProfile_PreservesSourceColumnAndNormalizesOutflowOnce()
    {
        var service = Services(out _);
        var legacy = LegacyProfile();
        var columns = new Dictionary<string, string>(legacy.Columns)
        {
            ["principal"] = "Kapital",
            ["accrued_interest"] = "Stueckzins",
            ["commission"] = "Provision"
        };
        var profile = await service.SaveProfileAsync(Tenant, Company, legacy with { Columns = columns }, "operator-a");
        var csv = "Art;Depot;Datum;Valuta;ISIN;Stueck;Kurs;Brutto;Gebuehr;Betrag;Waehrung;Buchung;Kapital;Stueckzins;Provision\n"
            + "KAUF;DEPOT-9;02.12.2026;04.12.2026;US0000000001;100;;1000;5;1017,50;EUR;B-1;1000;12,50;5";
        var stage = await service.StageAsync(Tenant, Company, "operator-a", profile.Profile.ProfileId, "buy.csv", Bytes(csv));
        var draft = stage.Rows.Single().JournalPreview!;
        draft.ReviewReason.Should().BeNull();
        draft.Cash.SourceField.Should().Be("Betrag");
        draft.Cash.Amount.Should().Be(-1017.50m);
        draft.Components.Single(c => c.SourceField == "Stueckzins").Amount.Should().Be(12.50m);
        draft.JournalLines.Should().HaveCount(4);
    }

    [Fact]
    public void MeasuredActivity_RejectsFractionalYenEvenWhenTheCashTotalBalances()
    {
        var row = Bond.Replace("USD", "JPY").Replace(",3,0,2", ",3.5,0,1.5");
        var stage = Stage(MeasuredHeader + row);
        stage.Diagnostics.Should().Contain(d => d.Code == "ComponentReview");
        stage.Rows.Single().JournalPreview!.JournalLines.Should().BeEmpty();
    }

    [Fact]
    public void MeasuredActivity_RoundTripsTwoBalancedDraftsThroughCsvAndExcel()
    {
        var stage = Stage(MeasuredHeader + Bond + "\n" + Loan);
        stage.Diagnostics.Should().BeEmpty();
        var export = AccountActivityCsvWriter.FromStage(stage);
        var workbook = ExchangeWorkbookWriter.FromCanonicalCsv(export, AccountActivitySchema.WorkbookLayout);
        var excel = AccountActivityStager.Stage(workbook, "activity.xlsx", AccountActivityProfiles.CanonicalRecord,
            AccountActivityRegisterSnapshot.Empty, Tenant, Company, "operator", DateTimeOffset.UnixEpoch);
        foreach (var result in new[] { stage, Stage(export.Csv), excel })
        {
            result.Status.Should().Be(ActivityStageStatus.Ready);
            result.Rows.Select(r => r.ContentHash).Should().Equal(stage.Rows.Select(r => r.ContentHash));
            result.Rows.Select(r => r.JournalPreview!.Classification).Should().Equal("bond-purchase", "loan-repayment");
            foreach (var row in result.Rows)
            {
                var draft = row.JournalPreview!;
                draft.RemainingCashDifference.Should().Be(0);
                draft.JournalLines.Should().HaveCount(5);
                draft.JournalLines.Sum(l => l.Side == Meridian.Contracts.Ledger.AccountingTemplateLineSideDto.Debit
                    ? l.Amount : -l.Amount).Should().Be(0);
                draft.JournalLines.Should().OnlyContain(l => l.Currency == row.Currency);
                foreach (var line in draft.JournalLines)
                {
                    var source = line.LineId == "cash" ? draft.Cash : draft.Components.Single(c => c.ComponentId == line.EconomicComponentId);
                    line.Description.Should().Be(source.SourceField);
                    line.Amount.Should().Be(Math.Abs(source.Amount!.Value));
                    source.SourceTransactionId.Should().Be(row.SourceTransactionId);
                    source.SourceRevision.Should().Be(1);
                }
            }
        }
    }

    [Fact]
    public void MissingInterestAndUnexplainedCashBlockLinesButExplicitZeroIsMeasured()
    {
        var zero = Bond.Replace(",12,,", ",0,,").Replace("-1017", "-1005");
        var missing = Stage(MeasuredHeader + zero.Replace(",0,,3", ",,,3")).Rows.Single().JournalPreview!;
        missing.Components.Single(c => c.SourceField == "accrued_interest").Amount.Should().BeNull();
        missing.JournalLines.Should().BeEmpty();
        var valid = Stage(MeasuredHeader + zero).Rows.Single().JournalPreview!;
        valid.Components.Single(c => c.SourceField == "accrued_interest").Amount.Should().Be(0);
        valid.JournalLines.Should().HaveCount(4);
        var mismatch = Stage(MeasuredHeader + Bond.Replace("-1017", "-1018"));
        mismatch.Status.Should().Be(ActivityStageStatus.Blocked);
        mismatch.Rows.Single().JournalPreview!.RemainingCashDifference.Should().Be(-1);
        mismatch.Rows.Single().JournalPreview!.JournalLines.Should().BeEmpty();
    }

    [Fact]
    public async Task MeasuredReplayAndReallocationCannotProduceAnotherOriginatingDraft()
    {
        var service = Services(out _);
        Task<AccountActivityStage> Import(string row) => service.StageAsync(Tenant, Company, "operator-a",
            AccountActivitySchema.CanonicalProfileId, "a.csv", Bytes(MeasuredHeader + row));
        var first = await Import(Bond);
        await service.RetainAsync(first, new(first.StageHash), "operator-a");
        (await Import(Bond)).Rows.Single().JournalPreview!.JournalLines.Should().BeEmpty();
        var changed = Bond.Replace(",3,0,2", ",4,0,1");
        (await Import(changed)).Rows.Single().Classification.Should().Be(ActivityRegisterClassification.Conflict);
        var next = await Import(changed.Replace("B-1,1", "B-1,2"));
        next.Rows.Single().JournalPreview!.ReviewReason.Should().Contain("Adjustment");
        next.Rows.Single().JournalPreview!.JournalLines.Should().BeEmpty();
        await service.RetainAsync(next, new(next.StageHash), "operator-a");
        var register = await service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001");
        register.Entries.Select(e => e.Row.JournalPreview!.Components.Single(c => c.SourceField == "commission").Amount)
            .Should().Equal(3m, 4m);
    }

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
    public async Task RetentionState_IsReadBackFromTheRegisterAndNeverChangesIt()
    {
        var service = Services(out _);
        async Task<AccountActivityStageRetention> State(AccountActivityStage stage) => await service.GetRetentionAsync(stage);
        var x = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "x.csv", Bytes(File(FixtureABuy)));
        var y = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "y.csv",
            Bytes(File("1,deposit,ACCT-001,2026-12-01,,,,,,,,100.00,USD,D-9,1")));
        (await State(x)).State.Should().Be(AccountActivityRetentionState.Open);
        (await service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001")).Entries.Should().BeEmpty("reading the state retains nothing");

        var original = await service.RetainAsync(x, new(x.StageHash), "operator-a");
        var retained = await State(x);
        retained.State.Should().Be(AccountActivityRetentionState.Retained);
        retained.Receipt.Should().BeEquivalentTo(original with { AlreadyRetained = true }, "the receipt is rebuilt from the register");
        (await State(y)).State.Should().Be(AccountActivityRetentionState.Outdated, "the register moved after this preview");

        var again = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "x.csv", Bytes(File(FixtureABuy)));
        (await State(again)).State.Should().Be(AccountActivityRetentionState.NothingToRetain);
        (await State(await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "z.csv", Bytes(Header + "\n"))))
            .State.Should().Be(AccountActivityRetentionState.Blocked);

        var profile = await service.SaveProfileAsync(Tenant, Company, LegacyProfile(), "operator-a");
        var legacy = await service.StageAsync(Tenant, Company, "operator-a", profile.Profile.ProfileId, "d.csv",
            Bytes("Art;Depot;Datum;Valuta;ISIN;Stueck;Kurs;Brutto;Gebuehr;Betrag;Waehrung;Buchung\nEINZ;DEPOT-9;05.12.2026;05.12.2026;;;;;;-200,00;EUR;B-3"));
        await service.SaveProfileAsync(Tenant, Company, LegacyProfile() with { DateFormat = "dd.MM.yy" }, "operator-a");
        var outdated = await State(legacy);
        outdated.State.Should().Be(AccountActivityRetentionState.Outdated);
        outdated.Detail.Should().Contain("legacy-broker-depot changed");
    }

    [Fact]
    public async Task RebuiltReceipt_MatchesTheOriginalForEveryKindOfRetainedRow()
    {
        var service = Services(out _);
        await StageAndRetain(service, File("1,deposit,ACCT-001,2026-12-01,,,,,,,,1.00,USD,K-1,1", "1,deposit,ACCT-001,2026-12-01,,,,,,,,2.00,USD,K-2,1"));
        // K-1 corrected, K-2 same content at a higher revision, K-3 new.
        var stage = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "k.csv", Bytes(File(
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,1.50,USD,K-1,2", "1,deposit,ACCT-001,2026-12-01,,,,,,,,2.00,USD,K-2,2",
            "1,deposit,ACCT-001,2026-12-01,,,,,,,,3.00,USD,K-3,1")));
        var original = await service.RetainAsync(stage, new(stage.StageHash), "operator-a");
        (original.NewTransactions, original.Revisions, original.AcknowledgedRevisions, original.Unchanged).Should().Be((1, 1, 1, 0));
        (await service.GetRetentionAsync(stage)).Receipt.Should().BeEquivalentTo(original with { AlreadyRetained = true });
    }

    [Fact]
    public async Task StageListing_IsNewestFirstBoundedAndCountsDamagedRecords()
    {
        var service = Services(out _);
        for (var i = 1; i <= 3; i++)
        {
            var stage = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, $"{i}.csv",
                Bytes(File($"1,deposit,ACCT-00{i},2026-12-01,,,,,,,,{i}.00,USD,L-{i},1")));
            System.IO.File.SetLastWriteTimeUtc(StageFile(stage.StageId), new DateTime(2026, 12, i, 0, 0, 0, DateTimeKind.Utc));
        }
        var two = await service.ListStagesAsync(Tenant, Company, 2);
        two.Stages.Select(s => s.AccountId).Should().Equal("ACCT-003", "ACCT-002");
        (two.Truncated, two.Unreadable).Should().Be((true, 0));

        await System.IO.File.WriteAllTextAsync(StageFile(two.Stages[0].StageId), "{");
        var damaged = await service.ListStagesAsync(Tenant, Company);
        damaged.Stages.Should().HaveCount(2);
        (damaged.Truncated, damaged.Unreadable).Should().Be((false, 1), "a damaged record is counted, never silently absent");

        (await service.ListStagesAsync("tenant-b", Company)).Stages.Should().BeEmpty();
        await FluentActions.Awaiting(() => service.ListStagesAsync(Tenant, Company, 0)).Should().ThrowAsync<ArgumentException>();
    }

    private string StageFile(string stageId)
        => Directory.GetFiles(Path.Combine(_root, "data"), stageId + ".json", SearchOption.AllDirectories).Single();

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
        var receipt = (await service.GetRetentionAsync(acknowledged)).Receipt!;
        (receipt.NewTransactions, receipt.Revisions, receipt.AcknowledgedRevisions).Should().Be((0, 0, 1), "no economic field changed, so this is not a correction");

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

    [Fact]
    public void MinorUnitCurrency_IsRefusedInsteadOfReadAsPounds()
    {
        // 100 at 250 GBp is GBP 250, not GBP 25,000.
        var stage = Stage(File("1,buy,ACCT-001,2026-12-02,2026-12-04,TICKER,EXAMPLE,100,250,25000.00,0,-25000.00,GBp,T-1,1"));

        stage.Status.Should().NotBe(ActivityStageStatus.Ready);
        stage.Diagnostics.Should().ContainSingle(d => d.Code == "MinorUnitCurrency").Which.Message.Should().Contain("GBp");
        stage.Rows.Should().OnlyContain(row => row.Disposition != ActivityRowDisposition.Accepted);
    }

    private static AccountActivityStage Stage(string csv)
        => AccountActivityStager.Stage(Encoding.UTF8.GetBytes(csv), "a.csv", AccountActivityProfiles.CanonicalRecord,
            AccountActivityRegisterSnapshot.Empty, Tenant, Company, "operator-a", DateTimeOffset.UnixEpoch);

    private static MemoryStream Bytes(string csv) => new(Encoding.UTF8.GetBytes(csv));

    private AccountActivityExchangeService Services(out HoldingsMigrationService holdings) => CreateService(_root, out holdings);

    internal static AccountActivityExchangeService CreateService(string root) => CreateService(root, out _);

    private static AccountActivityExchangeService CreateService(string root, out HoldingsMigrationService holdings)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "appsettings.json");
        if (!System.IO.File.Exists(path))
            System.IO.File.WriteAllText(path, JsonSerializer.Serialize(new AppConfig(DataRoot: Path.Combine(root, "data"))));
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
