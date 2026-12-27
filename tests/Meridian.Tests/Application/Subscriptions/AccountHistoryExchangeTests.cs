using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Application.Subscriptions.Services;
using Meridian.Application.UI;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.Storage.SecurityMaster;
using NSubstitute;

namespace Meridian.Tests.Application.Subscriptions;

/// <summary>
/// Multi-year account histories: splits and other corporate actions, one security under several
/// identifiers, and transactions the source later drops. Every expected value is worked out by hand in
/// the comments from the synthetic rows.
/// </summary>
public sealed class AccountHistoryExchangeTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private const string Header = "activity_type,account_id,trade_date,instrument_id_type,instrument_id,quantity,price,gross_amount,fees,net_cash_amount,currency,source_transaction_id,source_revision,split_from,split_to,settlement_date,schema_version";
    private const string HoldingsHeader = "schema_version,record_type,account_id,as_of_date,instrument_id_type,instrument_id,asset_class,quantity,currency,cost_basis_per_unit,market_value,amount,source_record_id";
    private const string LegacyBuyHash = "5397ca480fd73237e10b0c14ed20b2defc424e9a670f3fb5abdf40641bf14efc";

    private static readonly Guid FirstSecurity = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid SecondSecurity = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-account-history-" + Guid.NewGuid().ToString("N"));

    private static string Buy(string id, string date, string units, string cash, string type = "TICKER", string instrument = "AAPL")
        => $"buy,ACCT-001,{date},{type},{instrument},{units},,{cash},0,-{cash},USD,{id},1,,,,1";

    private static string Sell(string id, string date, string units, string cash)
        => $"sell,ACCT-001,{date},TICKER,AAPL,{units},,{cash},0,{cash},USD,{id},1,,,,1";

    private static string Action(string id, string date, string units, string cash = "", string from = "", string to = "", int revision = 1)
        => $"corporate_action,ACCT-001,{date},TICKER,AAPL,{units},,,,{cash},USD,{id},{revision},{from},{to},,1";

    private static string File(params string[] rows) => string.Join('\n', rows.Prepend(Header)) + "\n";

    // ---- Corporate actions ------------------------------------------------------------------------

    [Fact]
    public async Task Split_IsAppliedAndItsRatioIsCheckedAgainstTheUnitsHeldBeforeIt()
    {
        var service = Services(out var holdings);
        // 100 + 10 bought = 110; 4:1 makes 440 (+330); 40 sold on the split date is after the split: 400.
        // Cash 1,000 - 100 + 90 = 990.
        var opening = await Holdings(holdings, "2026-11-30", "1000.00", ("TICKER", "AAPL", "100"));
        var closing = await Holdings(holdings, "2026-12-09", "990.00", ("TICKER", "AAPL", "400"));
        var activity = await Stage(service, File(
            Buy("S-1", "2026-12-02", "10", "100.00"), Action("S-2", "2026-12-05", "330", from: "1", to: "4"), Sell("S-3", "2026-12-05", "40", "90.00")));
        activity.Status.Should().Be(ActivityStageStatus.Ready);
        activity.ControlTotals.RowsByType.Should().Contain("corporate_action", 1);

        var report = await RollForward(service, opening, closing, activity);

        report.Status.Should().Be(HoldingsReconciliationStatus.Reconciled);
        report.Instruments.Single().ExpectedClosing.Should().Be(400m);
        var split = report.CorporateActions.Single();
        (split.UnitsBefore, split.StatedChange, split.RatioChange, split.Status).Should().Be((110m, 330m, (decimal?)330m, RollForwardLineStatus.Matched));
    }

    [Fact]
    public async Task Split_ThatTheRatioCannotExplain_IsABreakEvenWhenTheClosingQuantityAgrees()
    {
        var service = Services(out var holdings);
        // The source split 110 units (+330) but the 10-unit buy is missing. The closing file repeats the
        // source's arithmetic gap (430), so the quantity line alone would look reconciled.
        var opening = await Holdings(holdings, "2026-11-30", "0", ("TICKER", "AAPL", "100"));
        var closing = await Holdings(holdings, "2026-12-09", "0", ("TICKER", "AAPL", "430"));
        var activity = await Stage(service, File(Action("S-1", "2026-12-05", "330", from: "1", to: "4")));

        var report = await RollForward(service, opening, closing, activity);

        report.Instruments.Single().Status.Should().Be(RollForwardLineStatus.Matched);
        report.CorporateActions.Single().Should().Match<RollForwardCorporateActionLine>(l => l.Status == RollForwardLineStatus.Break && l.RatioChange == 300m);
        report.Status.Should().Be(HoldingsReconciliationStatus.Breaks);
    }

    [Fact]
    public async Task ReverseSplit_WithAFractionPaidInCash_ReconcilesUnitsAndCash()
    {
        var service = Services(out var holdings);
        // 100 units at 3:1 = 33 1/3; the source delivers 33 (-67) and pays 3.33 for the third of a unit.
        var opening = await Holdings(holdings, "2026-11-30", "10.00", ("TICKER", "AAPL", "100"));
        var closing = await Holdings(holdings, "2026-12-09", "13.33", ("TICKER", "AAPL", "33"));
        var activity = await Stage(service, File(
            Action("R-1", "2026-12-05", "-67", from: "3", to: "1"), Action("R-2", "2026-12-08", "", "3.33")));

        var report = await RollForward(service, opening, closing, activity);

        report.Status.Should().Be(HoldingsReconciliationStatus.Reconciled);
        report.Cash.Single().ActivityNet.Should().Be(3.33m);
        report.CorporateActions.Should().ContainSingle("the cash row states no ratio").Which.Note.Should().Contain("0.333333333333 of a unit was not delivered");
    }

    [Theory]
    // A short position grows more negative in a forward split; the wrong sign would close it.
    [InlineData("-50", "-50", "1", "2", RollForwardLineStatus.Matched)]
    [InlineData("-50", "50", "1", "2", RollForwardLineStatus.Break)]
    // 100 at 1:3 is exactly 300. One whole unit short is a difference, not a fraction.
    [InlineData("100", "200", "1", "3", RollForwardLineStatus.Matched)]
    [InlineData("100", "199", "1", "3", RollForwardLineStatus.Break)]
    // 30 at 100:1 leaves 0.3 of a unit, which a whole-unit source delivers as nothing.
    [InlineData("30", "-30", "100", "1", RollForwardLineStatus.Matched)]
    // More than the ratio allows is never a rounding difference.
    [InlineData("100", "-66", "3", "1", RollForwardLineStatus.Break)]
    // 221 at 1:2 is exactly 442, so there is no fraction to drop; half a unit short is a difference.
    [InlineData("221", "220.5", "1", "2", RollForwardLineStatus.Break)]
    // A fractional account cannot lose its whole holding to rounding: 0.5 at 2:3 is 0.75.
    [InlineData("0.5", "-0.5", "2", "3", RollForwardLineStatus.Break)]
    // 10.1234 at 3:1 is 3.374466..., kept as 3.3744 or rounded to 3.3745.
    [InlineData("10.1234", "-6.749", "3", "1", RollForwardLineStatus.Matched)]
    [InlineData("10.1234", "-6.7489", "3", "1", RollForwardLineStatus.Matched)]
    // A ratio with no units delivered is checked, not skipped.
    [InlineData("110", "0", "1", "4", RollForwardLineStatus.Break)]
    // Beyond exact arithmetic the check abstains instead of failing the request.
    [InlineData("10000000000000000000000000", "1", "1", "1000000", RollForwardLineStatus.NotComparable)]
    public async Task SplitRatio_RespectsDirectionAndWholeUnitDelivery(string held, string change, string from, string to, RollForwardLineStatus expected)
    {
        var service = Services(out var holdings);
        var after = decimal.Parse(held) + decimal.Parse(change);
        var opening = await Holdings(holdings, "2026-11-30", "0", ("TICKER", "AAPL", held));
        var closing = await Holdings(holdings, "2026-12-09", "0", ("TICKER", "MSFT", "1"), ("TICKER", "AAPL", after == 0m ? "" : after.ToString()));
        var activity = await Stage(service, File(Action("S-1", "2026-12-05", change, change == "0" ? "1.00" : "", from, to)));

        (await RollForward(service, opening, closing, activity)).CorporateActions.Single().Status.Should().Be(expected);
    }

    [Fact]
    public async Task TwoRatiosOnOneDate_AreNotCompared()
    {
        var service = Services(out var holdings);
        var opening = await Holdings(holdings, "2026-11-30", "0", ("TICKER", "AAPL", "100"));
        var closing = await Holdings(holdings, "2026-12-09", "0", ("TICKER", "AAPL", "600"));
        var activity = await Stage(service, File(
            Action("S-1", "2026-12-05", "100", from: "1", to: "2"), Action("S-2", "2026-12-05", "400", from: "1", to: "3")));

        var report = await RollForward(service, opening, closing, activity);

        report.CorporateActions.Should().HaveCount(2).And.OnlyContain(l => l.Status == RollForwardLineStatus.NotComparable && l.RatioChange == null);
        report.Status.Should().Be(HoldingsReconciliationStatus.NotComparable);
    }

    [Fact]
    public async Task CorporateActions_RefuseWhatTheyCannotState()
    {
        var service = Services(out _);
        var stage = await Stage(service, File(
            Action("E-1", "2026-12-05", ""), Action("E-2", "2026-12-05", "0", "0"), Action("E-3", "2026-12-05", "10", from: "1"),
            Action("E-4", "2026-12-05", "10", from: "2", to: "2"), Action("E-5", "2026-12-05", "10", from: "0", to: "2"), Action("E-6", "2026-12-05", "10"),
            Action("E-7", "2026-12-05", "", "5.00", "1", "4"), Action("E-8", "2026-12-05", "10", from: "0.0000000000000000000000000001", to: "1")));
        stage.Diagnostics.Where(d => d.Severity == HoldingsDiagnosticSeverity.Blocking).Select(d => d.Code).Should().BeEquivalentTo(
            "EmptyCorporateAction", "EmptyCorporateAction", "IncompleteSplitRatio", "InvalidSplitRatio", "InvalidSplitRatio", "InvalidSplitRatio", "SplitWithoutUnits");
        stage.Rows.Single(r => r.Disposition == ActivityRowDisposition.Accepted).SourceTransactionId.Should().Be("E-6");

        var unsigned = AccountActivityProfiles.Canonical with { ProfileId = "unsigned", CashSign = ActivityCashSignConvention.UnsignedByActivityType };
        await service.SaveProfileAsync(Tenant, Company, unsigned, "operator-a");
        var ambiguous = await service.StageAsync(Tenant, Company, "operator-a", "unsigned", "a.csv", Bytes(string.Join('\n',
            string.Join(',', AccountActivitySchema.CanonicalColumns), "1,corporate_action,ACCT-001,2026-12-05,,TICKER,AAPL,-100,,,,500.00,USD,E-7,1") + "\n"));
        ambiguous.Diagnostics.Should().Contain(d => d.Code == "AmbiguousCashDirection");
    }

    [Fact]
    public async Task CorporateActions_RoundTripThroughCsvAndExcelAndLeaveOlderRecordsUnchanged()
    {
        var service = Services(out _);
        var original = await Stage(service, File(
            Action("S-1", "2026-12-05", "-67", from: "3", to: "1"), Action("S-2", "2026-12-08", "", "3.33"), Buy("S-3", "2026-12-09", "1", "5.00")));
        var export = AccountActivityCsvWriter.FromStage(original);
        export.Csv.Split('\n')[0].Should().EndWith(",split_from,split_to");
        var workbook = ExchangeWorkbookWriter.FromCanonicalCsv(export, AccountActivitySchema.WorkbookLayout);
        foreach (var content in new[] { Encoding.UTF8.GetBytes(export.Csv), workbook })
        {
            var again = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "x", new MemoryStream(content));
            again.Status.Should().Be(ActivityStageStatus.Ready);
            again.Rows.Select(r => r.ContentHash).Should().Equal(original.Rows.Select(r => r.ContentHash));
        }

        // A file without ratios keeps the v1 header and the hash that registers written before ratios hold.
        var legacy = await Stage(service, string.Join(',', AccountActivitySchema.CanonicalColumns)
            + "\n1,buy,ACCT-001,2026-12-02,2026-12-04,TICKER,EXAMPLE,100,10,1000.00,5.00,-1005.00,USD,T-1,1\n");
        legacy.Rows.Single().ContentHash.Should().Be(LegacyBuyHash);
        AccountActivityCsvWriter.FromStage(legacy).Csv.Split('\n')[0].Should().Be(string.Join(',', AccountActivitySchema.CanonicalColumns));
        JsonSerializer.Serialize(legacy, AccountActivityJsonContext.Default.AccountActivityStage)
            .Should().NotContain("splitFrom").And.NotContain("notInFile", "a sealed older record must serialize to the same bytes");
    }

    // ---- One security under several identifiers ------------------------------------------------------

    [Fact]
    public async Task RenamedTickerAndIsin_ReconcileThroughTheSecurityMasterButNotAsWritten()
    {
        // OLDT was renamed NEWT on 4 Dec; the broker's activity names the ISIN. 100 + 10 = 110.
        var service = Services(out var holdings,
            (SecurityIdentifierKind.Ticker, "OLDT", FirstSecurity, "2020-01-01", "2026-12-04"),
            (SecurityIdentifierKind.Ticker, "NEWT", FirstSecurity, "2026-12-04", null),
            (SecurityIdentifierKind.Isin, "US0000000001", FirstSecurity, "2020-01-01", null));
        var opening = await Holdings(holdings, "2026-11-30", "100.00", ("TICKER", "OLDT", "100"));
        var closing = await Holdings(holdings, "2026-12-09", "50.00", ("TICKER", "NEWT", "110"));
        var activity = await Stage(service, File(Buy("I-1", "2026-12-02", "10", "50.00", "ISIN", "US0000000001")));

        var asWritten = await RollForward(service, opening, closing, activity);
        asWritten.Instruments.Should().HaveCount(3).And.OnlyContain(l => l.Status == RollForwardLineStatus.Break && l.SourceKeys == null);

        var resolved = await RollForward(service, opening, closing, activity, ExchangeIdentityBasis.SecurityMasterAsOf);
        resolved.Status.Should().Be(HoldingsReconciliationStatus.Reconciled);
        var line = resolved.Instruments.Single();
        line.InstrumentKey.Should().Be($"SECURITY:{FirstSecurity:D}:USD");
        line.SourceKeys.Should().Equal("ISIN:US0000000001:USD", "TICKER:NEWT:USD", "TICKER:OLDT:USD");
        resolved.Identities.Should().HaveCount(3).And.OnlyContain(i => i.Status == ExchangeIdentityStatus.Resolved && i.SecurityId == FirstSecurity);
    }

    [Fact]
    public async Task SymbolChangeBookedAsTwoRowsOnItsEffectiveDate_NetsToNothing()
    {
        var service = Services(out var holdings,
            (SecurityIdentifierKind.Ticker, "OLDT", FirstSecurity, "2020-01-01", "2026-12-04"),
            (SecurityIdentifierKind.Ticker, "NEWT", FirstSecurity, "2026-12-04", null));
        var opening = await Holdings(holdings, "2026-11-30", "0", ("TICKER", "OLDT", "100"));
        var closing = await Holdings(holdings, "2026-12-09", "0", ("TICKER", "NEWT", "100"));
        var activity = await Stage(service, File(
            Action("N-1", "2026-12-04", "-100").Replace("AAPL", "OLDT"), Action("N-2", "2026-12-04", "100").Replace("AAPL", "NEWT")));

        // The rows move units only, so cash is stated and unchanged on both sides.
        foreach (var basis in new[] { ExchangeIdentityBasis.SourceIdentifiers, ExchangeIdentityBasis.SecurityMasterAsOf })
            (await RollForward(service, opening, closing, activity, basis)).Status.Should().Be(HoldingsReconciliationStatus.Reconciled, basis.ToString());
    }

    [Fact]
    public async Task ReassignedTicker_IsTwoSecuritiesAsOfTheirDatesThoughTheTextMatches()
    {
        // ABC named one company until 4 Dec and another after it. Equal text and equal units hide a full turnover.
        var service = Services(out var holdings,
            (SecurityIdentifierKind.Ticker, "ABC", FirstSecurity, "2020-01-01", "2026-12-04"),
            (SecurityIdentifierKind.Ticker, "ABC", SecondSecurity, "2026-12-04", null));
        var opening = await Holdings(holdings, "2026-11-30", "0", ("TICKER", "ABC", "100"));
        var closing = await Holdings(holdings, "2026-12-09", "0", ("TICKER", "ABC", "100"));
        var activity = await Stage(service, File(Action("Z-1", "2026-12-08", "", "1.00")));

        (await RollForward(service, opening, closing, activity)).Instruments.Single().Status.Should().Be(RollForwardLineStatus.Matched);
        var resolved = await RollForward(service, opening, closing, activity, ExchangeIdentityBasis.SecurityMasterAsOf);
        resolved.Instruments.Select(l => l.Difference).Should().BeEquivalentTo(new decimal?[] { -100m, 100m });
    }

    [Fact]
    public async Task IdentityWithNoRecordForTheDate_IsAssumedOnlyWhenTheCallerSaysSo()
    {
        // A Security Master loaded this month records nothing for November.
        var service = Services(out var holdings,
            (SecurityIdentifierKind.Ticker, "AAPL", FirstSecurity, "2026-12-20", null),
            (SecurityIdentifierKind.Isin, "US0378331005", FirstSecurity, "2026-12-20", null));
        var source = await Holdings(holdings, "2026-11-30", "5.00", ("TICKER", "AAPL", "100"));
        var destination = await Holdings(holdings, "2026-11-30", "5.00", ("ISIN", "US0378331005", "100"));
        Task<HoldingsReconciliationReport> Reconcile(ExchangeIdentityBasis basis)
            => holdings.ReconcileAsync(Tenant, Company, source.StageId, destination.StageId, null, identityBasis: basis);

        var strict = await Reconcile(ExchangeIdentityBasis.SecurityMasterAsOf);
        strict.QuantityBreaks.Should().HaveCount(2);
        strict.Identities.Should().OnlyContain(i => i.Status == ExchangeIdentityStatus.NotFound);

        var assumed = await Reconcile(ExchangeIdentityBasis.SecurityMasterAsOfOrCurrent);
        (assumed.QuantityBreaks.Count, assumed.MatchedInstruments).Should().Be((0, 1));
        assumed.Identities.Should().OnlyContain(i => i.Status == ExchangeIdentityStatus.AssumedFromCurrentRecord);
        assumed.Notes.Should().Contain(n => n.Contains("2 identifiers have no recorded holder"));
    }

    [Fact]
    public async Task AmbiguousAndUnsupportedIdentifiers_AreNeverMerged()
    {
        var service = Services(out var holdings,
            (SecurityIdentifierKind.Ticker, "DUP", FirstSecurity, "2020-01-01", null),
            (SecurityIdentifierKind.Ticker, "DUP", SecondSecurity, "2020-01-01", null),
            (SecurityIdentifierKind.Isin, "US0000000001", FirstSecurity, "2020-01-01", null),
            (SecurityIdentifierKind.ProviderSymbol, "P1", FirstSecurity, "2020-01-01", null));
        var source = await Holdings(holdings, "2026-11-30", "0", ("TICKER", "DUP", "100"), ("PROVIDERSYMBOL", "P1", "7"));
        var destination = await Holdings(holdings, "2026-11-30", "0", ("ISIN", "US0000000001", "100"), ("PROVIDERSYMBOL", "P1", "7"));

        var report = await holdings.ReconcileAsync(Tenant, Company, source.StageId, destination.StageId, null,
            identityBasis: ExchangeIdentityBasis.SecurityMasterAsOfOrCurrent);

        report.QuantityBreaks.Select(b => b.InstrumentKey).Should().Equal($"SECURITY:{FirstSecurity:D}:USD", "TICKER:DUP:USD");
        report.MatchedInstruments.Should().Be(1, "the same unsupported identifier still matches itself");
        report.Identities.Single(i => i.Identifier == "DUP").Should().Match<ExchangeIdentityLine>(i =>
            i.Status == ExchangeIdentityStatus.Ambiguous && i.SecurityId == null && i.CandidateSecurityIds.Count == 2);
        report.Identities.Single(i => i.Identifier == "P1").Status.Should().Be(ExchangeIdentityStatus.Unsupported);
        service.Should().NotBeNull();
    }

    [Fact]
    public async Task OneSnapshotListingASecurityTwice_IsNotComparedRatherThanSummed()
    {
        var service = Services(out var holdings,
            (SecurityIdentifierKind.Ticker, "AAPL", FirstSecurity, "2020-01-01", null),
            (SecurityIdentifierKind.Isin, "US0378331005", FirstSecurity, "2020-01-01", null));
        var twice = await Holdings(holdings, "2026-11-30", "0", ("TICKER", "AAPL", "100"), ("ISIN", "US0378331005", "100"));
        var once = await Holdings(holdings, "2026-11-30", "0", ("TICKER", "AAPL", "200"));
        var closing = await Holdings(holdings, "2026-12-09", "1.00", ("TICKER", "AAPL", "200"));

        var report = await holdings.ReconcileAsync(Tenant, Company, twice.StageId, once.StageId, null, identityBasis: ExchangeIdentityBasis.SecurityMasterAsOf);
        report.Status.Should().Be(HoldingsReconciliationStatus.NotComparable);
        report.QuantityBreaks.Single().Should().Match<HoldingsQuantityBreak>(b => b.Difference == null && b.Note!.Contains("held twice or listed twice"));

        var activity = await Stage(service, File(Action("Z-1", "2026-12-08", "", "1.00")));
        var rolled = await RollForward(service, twice, closing, activity, ExchangeIdentityBasis.SecurityMasterAsOf);
        (rolled.Status, rolled.Instruments.Single().Difference).Should().Be((HoldingsReconciliationStatus.NotComparable, (decimal?)null));
    }

    [Fact]
    public async Task HostWithoutASecurityMaster_SaysSoInsteadOfComparingAsWritten()
    {
        var service = Services(out var holdings);
        var opening = await Holdings(holdings, "2026-11-30", "0", ("TICKER", "AAPL", "100"));
        var closing = await Holdings(holdings, "2026-12-09", "0", ("TICKER", "AAPL", "100"));
        var activity = await Stage(service, File(Action("Z-1", "2026-12-08", "", "1.00")));
        await FluentActions.Awaiting(() => RollForward(service, opening, closing, activity, ExchangeIdentityBasis.SecurityMasterAsOf))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*no Security Master*");
        await FluentActions.Awaiting(() => RollForward(service, opening, closing, activity, (ExchangeIdentityBasis)9)).Should().ThrowAsync<ArgumentException>();
    }

    // ---- Transactions the source drops ---------------------------------------------------------------

    [Fact]
    public async Task DroppedTransaction_IsListedKeptByDefaultAndCancelledOnlyByNameWithAReason()
    {
        var service = Services(out var holdings);
        var original = await Stage(service, File(Buy("D-1", "2026-12-01", "10", "100.00"), Buy("D-2", "2026-12-02", "5", "50.00"), Buy("D-3", "2026-12-03", "1", "10.00"),
            Buy("D-4", "2026-12-20", "9", "90.00")));
        await service.RetainAsync(original, new(original.StageHash), "operator-a");
        // The later file covers 1-3 Dec without D-2. D-4 is outside its dates, so nothing is said about it.
        var later = File(Buy("D-1", "2026-12-01", "10", "100.00"), Buy("D-3", "2026-12-03", "1", "10.00"));
        var stage = await Stage(service, later);
        stage.NotInFile!.Select(m => (m.SourceTransactionId, m.Quantity, m.NetCashAmount)).Should().Equal(("D-2", (decimal?)5m, (decimal?)-50m));
        stage.Diagnostics.Should().Contain(d => d.Code == "RetainedActivityNotInFile" && d.Severity == HoldingsDiagnosticSeverity.Warning);
        stage.Status.Should().Be(ActivityStageStatus.Ready);
        (await service.GetRetentionAsync(stage)).State.Should().Be(AccountActivityRetentionState.Open);

        (await service.RetainAsync(stage, new(stage.StageHash), "operator-a")).Cancelled.Should().Be(0);
        (await Register(service)).Effective().Should().HaveCount(4, "absence alone cancels nothing");
        await FluentActions.Awaiting(() => service.RetainAsync(stage, Cancel(stage, "D-2", " "), "operator-a")).Should().ThrowAsync<ArgumentException>().WithMessage("*State why*");
        await FluentActions.Awaiting(() => service.RetainAsync(stage, Cancel(stage, "D-4"), "operator-a")).Should().ThrowAsync<ArgumentException>().WithMessage("*'D-4'*");

        var receipt = await service.RetainAsync(stage, Cancel(stage, "D-2"), "operator-b");
        (receipt.Cancelled, receipt.NewTransactions, receipt.Unchanged, receipt.RegisterEntries).Should().Be((1, 0, 2, 5));
        var register = await Register(service);
        register.Effective().Select(e => e.SourceTransactionId).Should().Equal("D-1", "D-3", "D-4");
        register.Entries.Single(e => e.Sequence == 2).Cancellation.Should().BeNull("the original observation stays as it was");
        register.Entries[^1].Should().Match<AccountActivityRegisterEntry>(e =>
            e.SourceTransactionId == "D-2" && e.Cancellation!.Reason == "Broker cancelled the trade" && e.RetainedBy == "operator-b");

        var again = await service.RetainAsync(stage, Cancel(stage, "D-2"), "operator-b");
        (again.AlreadyRetained, again.Cancelled, again.RegisterEntries).Should().Be((true, 1, 5));

        // 100 + 10 + 1 = 111 units and 1,000 - 110 = 890; the cancelled buy is out of both.
        var opening = await Holdings(holdings, "2026-11-30", "1000.00", ("TICKER", "AAPL", "100"));
        var closing = await Holdings(holdings, "2026-12-09", "890.00", ("TICKER", "AAPL", "111"));
        var report = await service.RollForwardAsync(Tenant, Company, opening.StageId, closing.StageId, ActivityCashDateBasis.TradeDate, null, "meridian");
        report.Status.Should().Be(HoldingsReconciliationStatus.Reconciled);
        report.Notes.Should().Contain(n => n.StartsWith("1 transactions are recorded as cancelled"));
        // The original stage still lists D-2, and so does the same file staged again. Both honour the later cancellation and say so.
        var restaged = await Stage(service, File(Buy("D-1", "2026-12-01", "10", "100.00"), Buy("D-2", "2026-12-02", "5", "50.00"), Buy("D-3", "2026-12-03", "1", "10.00")));
        foreach (var source in new[] { original, restaged })
        {
            var staged = await RollForward(service, opening, closing, source);
            staged.Status.Should().Be(HoldingsReconciliationStatus.Reconciled);
            staged.Notes.Should().Contain(n => n.StartsWith("1 transactions are recorded as cancelled"));
        }
        var export = AccountActivityCsvWriter.FromRegister(register);
        export.Csv.Should().NotContain("D-2");
        export.OmittedFields.Should().Contain(f => f.StartsWith("1 transactions the source cancelled")).And.NotContain(f => f.Contains("earlier revisions"));
    }

    [Fact]
    public async Task CancelledTransaction_IsNotRevivedByAnOldFileButIsByAHigherRevision()
    {
        var service = Services(out _);
        var january = File(Action("C-0", "2026-12-01", "1"), Action("C-1", "2026-12-02", "5"), Action("C-2", "2026-12-03", "2"));
        await Retain(service, january);
        var drop = await Stage(service, File(Action("C-0", "2026-12-01", "1"), Action("C-2", "2026-12-03", "2")));
        await service.RetainAsync(drop, Cancel(drop, "C-1"), "operator-a");

        var old = await Stage(service, january + Action("C-9", "2026-12-04", "3") + "\n");
        old.Rows.Single(r => r.SourceTransactionId == "C-1").Should().Match<StagedActivityRow>(r =>
            r.Classification == ActivityRegisterClassification.Cancelled && !r.IsRetainable && !r.IsEffective);
        await service.RetainAsync(old, new(old.StageHash), "operator-a");
        (await Register(service)).Effective().Select(e => e.SourceTransactionId).Should().Equal("C-0", "C-2", "C-9");

        var revised = await Stage(service, File(Action("C-1", "2026-12-02", "5", revision: 2)));
        revised.Rows.Single().Classification.Should().Be(ActivityRegisterClassification.Revision);
        revised.Diagnostics.Should().Contain(d => d.Code == "ReinstatesCancelledActivity");
        await service.RetainAsync(revised, new(revised.StageHash), "operator-a");
        var register = await Register(service);
        register.Effective().Select(e => e.SourceTransactionId).Should().BeEquivalentTo("C-0", "C-1", "C-2", "C-9");
        register.Entries.Should().HaveCount(6, "three observations, one cancellation, one new transaction and the reinstatement all remain");
    }

    [Fact]
    public async Task Absence_IsNotConcludedFromAFileWithUnreadableIdentitiesOrRejectedRows()
    {
        var service = Services(out _);
        await Retain(service, File(Action("A-1", "2026-12-01", "1"), Action("A-2", "2026-12-02", "1"), Action("A-3", "2026-12-03", "1")));

        // A-2 is present but unreadable as a row, so the source still lists it.
        var rejected = await Stage(service, File(Action("A-1", "2026-12-01", "1"), Action("A-2", "2026-12-02", "x"), Action("A-3", "2026-12-03", "1")));
        rejected.NotInFile.Should().BeNull();

        var unnamed = await Stage(service, File(Action("A-1", "2026-12-01", "1"), Action("", "2026-12-02", "1"), Action("A-3", "2026-12-03", "1")));
        unnamed.NotInFile.Should().BeNull();
        unnamed.Diagnostics.Should().Contain(d => d.Code == "AbsenceNotChecked");
    }

    [Fact]
    public async Task CancellationAfterTheStageIsRetainedOrTheRegisterMoved_NeedsARestage()
    {
        var service = Services(out _);
        await Retain(service, File(Action("M-1", "2026-12-01", "1"), Action("M-2", "2026-12-02", "1"), Action("M-3", "2026-12-03", "1")));
        var file = File(Action("M-1", "2026-12-01", "1"), Action("M-3", "2026-12-03", "1"), Action("M-4", "2026-12-03", "1"));
        var stage = await Stage(service, file);
        await service.RetainAsync(stage, new(stage.StageHash), "operator-a");
        await FluentActions.Awaiting(() => service.RetainAsync(stage, Cancel(stage, "M-2"), "operator-a"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*already retained without*");

        var restaged = await Stage(service, file);
        restaged.StageId.Should().NotBe(stage.StageId);
        await Retain(service, File(Action("M-5", "2026-12-05", "1")));
        await FluentActions.Awaiting(() => service.RetainAsync(restaged, Cancel(restaged, "M-2"), "operator-a"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*register changed*");
        (await Register(service)).Entries.Should().NotContain(e => e.Cancellation != null);
    }

    [Fact]
    public async Task EditedCancellation_FailsTheRegistersHashChain()
    {
        var service = Services(out _);
        await Retain(service, File(Action("H-1", "2026-12-01", "1"), Action("H-2", "2026-12-02", "1"), Action("H-3", "2026-12-03", "1")));
        var stage = await Stage(service, File(Action("H-1", "2026-12-01", "1"), Action("H-3", "2026-12-03", "1")));
        await service.RetainAsync(stage, Cancel(stage, "H-2"), "operator-a");
        var path = Directory.GetFiles(Path.Combine(_root, "data"), "*.json", SearchOption.AllDirectories)
            .Single(p => p.Contains($"{Path.DirectorySeparatorChar}registers{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var json = JsonNode.Parse(await System.IO.File.ReadAllTextAsync(path))!.AsArray();
        json[^1]!.AsObject().Remove("cancellation").Should().BeTrue();
        await System.IO.File.WriteAllTextAsync(path, json.ToJsonString());
        await FluentActions.Awaiting(() => Register(service)).Should().ThrowAsync<InvalidDataException>().WithMessage("*hash-chain*");
    }

    // ---- Harness -----------------------------------------------------------------------------------

    private static AccountActivityRetainRequest Cancel(AccountActivityStage stage, string id, string reason = "Broker cancelled the trade")
        => new(stage.StageHash) { CancelTransactionIds = [id], CancellationReason = reason };

    private static MemoryStream Bytes(string csv) => new(Encoding.UTF8.GetBytes(csv));

    private static Task<AccountActivityStage> Stage(AccountActivityExchangeService service, string csv)
        => service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "a.csv", Bytes(csv));

    private static async Task Retain(AccountActivityExchangeService service, string csv)
    {
        var stage = await Stage(service, csv);
        await service.RetainAsync(stage, new(stage.StageHash), "operator-a");
    }

    private static Task<AccountActivityRegisterSnapshot> Register(AccountActivityExchangeService service)
        => service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001");

    private static Task<AccountActivityRollForwardReport> RollForward(AccountActivityExchangeService service, HoldingsMigrationStage opening,
        HoldingsMigrationStage closing, AccountActivityStage activity, ExchangeIdentityBasis basis = ExchangeIdentityBasis.SourceIdentifiers)
        => service.RollForwardAsync(Tenant, Company, opening.StageId, closing.StageId, ActivityCashDateBasis.TradeDate, activity.StageId, null, identityBasis: basis);

    private static async Task<HoldingsMigrationStage> Holdings(HoldingsMigrationService holdings, string asOf, string usd, params (string Type, string Id, string Units)[] positions)
    {
        var rows = positions.Where(p => p.Units.Length > 0).Select(p => $"1,position,ACCT-001,{asOf},{p.Type},{p.Id},us_equity,{p.Units},USD,1.00,,,");
        var csv = string.Join('\n', rows.Prepend(HoldingsHeader).Append($"1,cash,ACCT-001,{asOf},,,,,USD,,,{usd},")) + "\n";
        var stage = await holdings.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, "h.csv", Bytes(csv));
        stage.Status.Should().Be(HoldingsStageStatus.Ready);
        return stage;
    }

    /// <summary>The real canonical resolver over a store that applies identifier validity windows as PostgreSQL does.</summary>
    private AccountActivityExchangeService Services(
        out HoldingsMigrationService holdings, params (SecurityIdentifierKind Kind, string Value, Guid Security, string From, string? To)[] claims)
    {
        ISecurityResolver? resolver = null;
        if (claims.Length > 0)
        {
            static DateTimeOffset At(string date) => new(DateOnly.Parse(date).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var store = Substitute.For<ISecurityMasterStore>();
            store.FindIdentityClaimsAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset>(), false, Arg.Any<CancellationToken>())
                .Returns(call => claims.Where(c => c.Kind == call.ArgAt<SecurityIdentifierKind>(0) && c.Value == call.ArgAt<string>(1)
                        && At(c.From) <= call.ArgAt<DateTimeOffset>(3) && (c.To is null || At(c.To) > call.ArgAt<DateTimeOffset>(3)))
                    .Select(c => new SecurityIdentityClaim(c.Security, true)).ToArray());
            resolver = new SecurityResolver(store);
        }
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "appsettings.json");
        if (!System.IO.File.Exists(path))
            System.IO.File.WriteAllText(path, JsonSerializer.Serialize(new AppConfig(DataRoot: Path.Combine(_root, "data"))));
        var config = new ConfigStore(path);
        var watchlists = new WatchlistService(config);
        using var client = new HttpClient();
        var runs = new PortfolioImportRunService(config, new PortfolioImportService(config, watchlists, client), watchlists,
            new HoldingsMigrationTests.Queue { Id = Guid.NewGuid() });
        holdings = new HoldingsMigrationService(config, runs, resolver);
        return new AccountActivityExchangeService(config, holdings, resolver);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
