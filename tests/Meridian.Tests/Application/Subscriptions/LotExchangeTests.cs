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
/// Open-lot exchange (<c>meridian.open-lots</c> v1): what a lot file may state, tie-out to holdings, and
/// comparison between systems. Expected values are worked out by hand in the comments.
/// </summary>
public sealed class LotExchangeTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private const string AsOf = "2026-12-09";
    private const string HoldingsHeader = "schema_version,record_type,account_id,as_of_date,instrument_id_type,instrument_id,asset_class,quantity,currency,cost_basis_per_unit,market_value,amount,source_record_id";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-lots-" + Guid.NewGuid().ToString("N"));

    private static string Lot(string id, string acquired, string units, string unitCost = "", string total = "",
        string instrument = "AAPL", string type = "TICKER", string start = "", string account = "ACCT-001", string asOf = AsOf, string currency = "USD")
        => $"1,{account},{asOf},{type},{instrument},{id},{acquired},{start},{units},{unitCost},{total},{currency}";

    private static string File(params string[] rows) => string.Join('\n', rows.Prepend(string.Join(',', LotExchangeSchema.CanonicalColumns))) + "\n";

    // ---- What a file may state ----------------------------------------------------------------------

    [Fact]
    public async Task Stage_KeepsStatedCostsAndCountsWhatIsUnknown()
    {
        var (service, _) = Services();
        // 10 @ 10.00 = 100; total 250; short 5 with signed proceeds -60; one lot with neither date nor cost.
        var stage = await Stage(service, File(Lot("L1", "2024-01-05", "10", "10.00"), Lot("L2", "2025-02-06", "20", total: "250.00"),
            Lot("S1", "2026-03-07", "-5", total: "-60.00", instrument: "MSFT"), Lot("L3", "", "1")));

        stage.Status.Should().Be(HoldingsStageStatus.Ready);
        (stage.AccountId, stage.AsOfDate, stage.HistoryClaim).Should().Be(("ACCT-001", new DateOnly(2026, 12, 9), "OpenLotsOnly"));
        stage.ControlTotals.Instruments[0].Should().Be(new LotInstrumentTotal("TICKER:AAPL:USD", 3, 31m, 350m, 0m, 1, 1, new(2024, 1, 5), new(2025, 2, 6)));
        stage.ControlTotals.Currencies.Should().Equal(new LotCurrencyTotal("USD", 4, 350m, 60m, 1));
        stage.Diagnostics.Select(d => d.Code).Should().BeEquivalentTo("UnknownAcquisitionDate", "UnknownCost");
    }

    [Theory]
    [InlineData("AcquiredAfterAsOf", "L1", "2026-12-10", "1", "1", "", "")]
    [InlineData("HoldingStartAfterAcquisition", "L1", "2025-01-01", "1", "1", "", "2025-01-02")]
    [InlineData("HoldingStartWithoutAcquisition", "L1", "", "1", "1", "", "2025-01-02")]
    [InlineData("ZeroQuantity", "L1", "2025-01-01", "0", "1", "", "")]
    [InlineData("NegativeCost", "L1", "2025-01-01", "1", "", "-5", "")]
    [InlineData("NegativeCost", "L1", "2025-01-01", "1", "-5", "", "")]
    [InlineData("InvalidDate", "L1", "01/02/2025", "1", "1", "", "")]
    [InlineData("NumberOutOfRange", "L1", "2025-01-01", "100000000000000", "100000000000000", "", "")]
    [InlineData("InexactNumber", "L1", "2025-01-01", "1", "", "0.00000000000000000000000000001", "")]
    [InlineData("UntrustedFormulaText", "=1+1", "2025-01-01", "1", "1", "", "")]
    public async Task Row_ThatCannotBeTrusted_BlocksTheFile(string code, string id, string acquired, string units, string unit, string total, string start)
    {
        var (service, _) = Services();
        var stage = await Stage(service, File(Lot("OK", "2024-01-05", "1", "1"), Lot(id, acquired, units, unit, total, start: start)));

        stage.Status.Should().Be(HoldingsStageStatus.Blocked, "a partial lot population is not a population");
        stage.Diagnostics.Where(d => d.Severity == HoldingsDiagnosticSeverity.Blocking).Select(d => d.Code).Should().Equal(code);
        LotExchangeCsvWriter.Rejections(stage).Split('\n').Should().HaveCount(3).And.NotContain(line => line.Contains(",=1+1"));
    }

    [Fact]
    public async Task MinorUnitCurrency_IsRefusedInsteadOfReadAsPounds()
    {
        var (service, _) = Services();
        var stage = await Stage(service, File(Lot("L1", "2024-01-05", "10", "250", currency: "GBp")));

        stage.Status.Should().Be(HoldingsStageStatus.Blocked);
        stage.Diagnostics.Where(d => d.Severity == HoldingsDiagnosticSeverity.Blocking).Should().ContainSingle()
            .Which.Code.Should().Be("MinorUnitCurrency");
        stage.ControlTotals.Currencies.Should().NotContain(total => total.Currency == "GBP");
    }

    [Fact]
    public async Task Population_RefusesRepeatedLotIdsAndMixedAccountsButKeepsIdenticalUnnamedLots()
    {
        var (service, _) = Services();
        var repeated = await Stage(service, File(Lot("L1", "2024-01-05", "1", "1"), Lot("L1", "2024-01-05", "1", "1"), Lot("L1", "2024-01-05", "1", "1", instrument: "MSFT")));
        repeated.Rows.Select(r => r.Disposition).Should().Equal(HoldingsRowDisposition.Duplicate, HoldingsRowDisposition.Duplicate, HoldingsRowDisposition.Accepted);
        repeated.Status.Should().Be(HoldingsStageStatus.Blocked);

        var mixed = await Stage(service, File(Lot("L1", "2024-01-05", "1", "1"), Lot("L2", "2024-01-05", "1", "1", account: "OTHER"), Lot("L3", "2024-01-05", "1", "1", asOf: "2026-12-10")));
        mixed.Diagnostics.Select(d => d.Code).Should().Contain(["MultipleAccounts", "MultipleAsOfDates"]);
        (await Stage(service, File())).Diagnostics.Should().Contain(d => d.Code == "EmptyPopulation");

        // Two equal purchases on one day are real; dropping one would lose units.
        var twins = await Stage(service, File(Lot("", "2024-01-05", "1", "1"), Lot("", "2024-01-05", "1", "1")));
        (twins.Status, twins.ControlTotals.Instruments.Single().Quantity).Should().Be((HoldingsStageStatus.Ready, 2m));
        twins.Diagnostics.Single().Code.Should().Be("IdenticalLots");
    }

    [Fact]
    public async Task ExternalProfile_RoundTripsThroughCsvAndExcelWithoutChangingALot()
    {
        var (service, _) = Services();
        var profile = await service.SaveProfileAsync(Tenant, Company, Legacy(), "operator-a");
        var original = await service.StageAsync(Tenant, Company, "operator-a", profile.Profile.ProfileId, "depot.csv", Bytes(
            "Depot;Los;Kauf;Stueck;Einstand;ISIN\nDEPOT-9;0007;05.01.2024;10,5;1050,10;US0000000001\nDEPOT-9;0008;;-3;;US0000000001\n"));
        original.Status.Should().Be(HoldingsStageStatus.Ready);
        original.Rows[0].Should().Match<StagedLot>(l => l.LotId == "0007" && l.Quantity == 10.5m && l.CostTotal == 1050.10m && l.CostPerUnit == null && l.Currency == "EUR");

        var export = LotExchangeCsvWriter.FromStage(original);
        foreach (var content in new[] { Encoding.UTF8.GetBytes(export.Csv), ExchangeWorkbookWriter.FromCanonicalCsv(export, LotExchangeSchema.WorkbookLayout) })
        {
            var again = await service.StageAsync(Tenant, Company, "operator-a", LotExchangeSchema.CanonicalProfileId, "x", new MemoryStream(content));
            again.Rows.Select(l => (l.LotId, l.AcquisitionDate, l.Quantity, l.CostPerUnit, l.CostTotal, l.Currency, l.InstrumentKey))
                .Should().BeEquivalentTo(original.Rows.Select(l => (l.LotId, l.AcquisitionDate, l.Quantity, l.CostPerUnit, l.CostTotal, l.Currency, l.InstrumentKey)));
        }
    }

    [Fact]
    public async Task Profile_MustSayWhichCostItCarriesAndDriftedFilesAreRefused()
    {
        var (service, _) = Services();
        var legacy = Legacy();
        LotExchangeProfiles.Validate(legacy with { Columns = legacy.Columns.Where(c => c.Key != "cost_total").ToDictionary() }).Should().ContainSingle(e => e.Contains("cost_per_unit"));
        LotExchangeProfiles.Validate(legacy with { Constants = new Dictionary<string, string>(legacy.Constants!) { ["acquisition_date"] = "01.01.2020" } })
            .Should().Contain(e => e.Contains("'acquisition_date' cannot be a constant"));
        await service.SaveProfileAsync(Tenant, Company, legacy, "operator-a");
        (await service.SaveProfileAsync(Tenant, Company, legacy, "operator-a")).Revision.Should().Be(1);
        (await service.SaveProfileAsync(Tenant, Company, legacy with { SourceSystem = "other" }, "operator-a")).Revision.Should().Be(2);

        var drifted = await service.StageAsync(Tenant, Company, "operator-a", legacy.ProfileId, "a.csv", Bytes("Depot;Los;Kauf;Stueck;Wert;ISIN\nD;1;05.01.2024;1;1;X\n"));
        drifted.Diagnostics.Should().Contain(d => d.Code == "MissingMappedColumn" && d.Field == "cost_total");
        drifted.Rows.Should().BeEmpty();
    }

    // ---- Tie-out to holdings -------------------------------------------------------------------------

    [Fact]
    public async Task TieOut_AddsLotsToThePositionAndItsCost()
    {
        var (service, holdings) = Services();
        // 10 @ 10.00 + 20 for 250.00 = 30 units for 350.00. The snapshot's average is 350/30 = 11.666..., written 11.67 (350.10).
        var lots = await Stage(service, File(Lot("L1", "2024-01-05", "10", "10.00"), Lot("L2", "2025-02-06", "20", total: "250.00")));
        var report = await service.TieOutAsync(Tenant, Company, lots.StageId, await Holdings(holdings, ("AAPL", "30", "11.67")), ExchangeIdentityBasis.SourceIdentifiers);

        report.Status.Should().Be(HoldingsReconciliationStatus.Reconciled);
        var line = report.Lines.Single();
        (line.LotQuantity, line.HoldingQuantity, line.LotCost, line.HoldingCost, line.CostDifference).Should().Be((30m, 30m, (decimal?)350m, (decimal?)350.10m, (decimal?)0.10m));
        line.Note.Should().Contain("within the rounding", "a difference is shown even when rounding explains it");
    }

    [Theory]
    // 30 units at 11.68 is 350.40. Rounding allows 30 x 0.005 + 10 x 0.005 = 0.20, so 0.40 is a difference.
    [InlineData("30", "11.68", RollForwardLineStatus.Matched, RollForwardLineStatus.Break, HoldingsReconciliationStatus.Breaks)]
    [InlineData("31", "11.67", RollForwardLineStatus.Break, RollForwardLineStatus.NotComparable, HoldingsReconciliationStatus.Breaks)]
    [InlineData("30", "", RollForwardLineStatus.Matched, RollForwardLineStatus.NotComparable, HoldingsReconciliationStatus.NotComparable)]
    public async Task TieOut_ReportsUnitsAndCostSeparately(string units, string cost, RollForwardLineStatus quantity, RollForwardLineStatus costStatus, HoldingsReconciliationStatus status)
    {
        var (service, holdings) = Services();
        var lots = await Stage(service, File(Lot("L1", "2024-01-05", "10", "10.00"), Lot("L2", "2025-02-06", "20", total: "250.00")));
        var report = await service.TieOutAsync(Tenant, Company, lots.StageId, await Holdings(holdings, ("AAPL", units, cost)), ExchangeIdentityBasis.SourceIdentifiers);
        (report.Lines.Single().QuantityStatus, report.Lines.Single().CostStatus, report.Status).Should().Be((quantity, costStatus, status));
    }

    [Fact]
    public async Task TieOut_NeverHidesMissingLotsUnknownCostsOrOffsettingDirections()
    {
        var (service, holdings) = Services();
        // GONE has lots but no position; NOLOT has a position but no lots; BOX nets +10 -10 = 0; SHORT is -4 for 40.
        var lots = await Stage(service, File(
            Lot("A", "2024-01-05", "3", "1.00", instrument: "GONE"), Lot("B", "2024-01-05", "10", "1.00", instrument: "BOX"), Lot("C", "2024-01-05", "-10", "9.00", instrument: "BOX"),
            Lot("D", "", "-4", total: "40.00", instrument: "SHORT"), Lot("E", "2024-01-05", "1", "1.00", instrument: "PART"), Lot("F", "2024-01-05", "1", instrument: "PART")));
        var report = await service.TieOutAsync(Tenant, Company, lots.StageId,
            await Holdings(holdings, ("NOLOT", "7", "1.00"), ("SHORT", "-4", "10.00"), ("PART", "2", "1.00"), ("FLAT", "0", "")), ExchangeIdentityBasis.SourceIdentifiers);

        LotTieOutLine For(string id) => report.Lines.Single(l => l.InstrumentKey == $"TICKER:{id}:USD");
        (For("GONE").QuantityDifference, For("NOLOT").QuantityDifference).Should().Be(((decimal?)-3m, (decimal?)7m));
        (For("BOX").QuantityStatus, For("BOX").CostStatus).Should().Be((RollForwardLineStatus.Matched, RollForwardLineStatus.NotComparable));
        (For("SHORT").CostStatus, For("SHORT").UnknownDateLots).Should().Be((RollForwardLineStatus.Matched, 1));
        For("PART").Should().Match<LotTieOutLine>(l => l.CostStatus == RollForwardLineStatus.NotComparable && l.LotCost == null && l.Note!.Contains("1 of 2 lots"));
        (For("FLAT").QuantityStatus, For("FLAT").CostStatus).Should().Be((RollForwardLineStatus.Matched, RollForwardLineStatus.Matched));
        report.Status.Should().Be(HoldingsReconciliationStatus.Breaks);
        report.Notes.Should().Contain(n => n.StartsWith("1 lots have no acquisition date"));
    }

    [Fact]
    public async Task TieOut_RequiresTheSameAccountAndDateAndMatchesIdentifiersOnlyWhenAsked()
    {
        var security = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var (service, holdings) = Services((SecurityIdentifierKind.Ticker, "AAPL", security), (SecurityIdentifierKind.Isin, "US0378331005", security));
        var lots = await Stage(service, File(Lot("L1", "2024-01-05", "10", "10.00", instrument: "US0378331005", type: "ISIN")));
        var snapshot = await Holdings(holdings, ("AAPL", "10", "10.00"));
        (await service.TieOutAsync(Tenant, Company, lots.StageId, snapshot, ExchangeIdentityBasis.SourceIdentifiers)).Lines.Should().HaveCount(2);
        var matched = await service.TieOutAsync(Tenant, Company, lots.StageId, snapshot, ExchangeIdentityBasis.SecurityMasterAsOf);
        (matched.LotStageId, matched.HoldingsStageId).Should().Be((lots.StageId, snapshot));
        matched.Status.Should().Be(HoldingsReconciliationStatus.Reconciled);
        matched.Lines.Single().SourceKeys.Should().Equal("ISIN:US0378331005:USD", "TICKER:AAPL:USD");

        var twice = await Stage(service, File(Lot("L1", "2024-01-05", "5", "10.00"), Lot("L2", "2024-01-05", "5", "10.00", instrument: "US0378331005", type: "ISIN")));
        (await service.TieOutAsync(Tenant, Company, twice.StageId, snapshot, ExchangeIdentityBasis.SecurityMasterAsOf)).Lines.Single().Note.Should().Contain("held twice or listed twice");

        foreach (var other in new[] { Lot("L1", "2024-01-05", "10", "1", account: "OTHER"), Lot("L1", "2024-01-05", "10", "1", asOf: "2026-12-08") })
            await FluentActions.Awaiting(async () => await service.TieOutAsync(Tenant, Company, (await Stage(service, File(other))).StageId, snapshot, ExchangeIdentityBasis.SourceIdentifiers))
                .Should().ThrowAsync<ArgumentException>();
        var blocked = await Stage(service, File(Lot("L1", "2024-01-05", "0", "1")));
        await FluentActions.Awaiting(() => service.TieOutAsync(Tenant, Company, blocked.StageId, snapshot, ExchangeIdentityBasis.SourceIdentifiers))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*must be Ready*");
    }

    // ---- Comparison between systems --------------------------------------------------------------------

    [Fact]
    public async Task Compare_FindsMovedDatesAndCostsThatMatchingTotalsHide()
    {
        var (service, _) = Services();
        // Both files hold 30 units for 350, so totals agree; the lots inside do not.
        var source = await Stage(service, File(Lot("L1", "2024-01-05", "10", total: "100.00"), Lot("L2", "2025-02-06", "20", total: "250.00"), Lot("L3", "2025-03-07", "5", total: "50.00", start: "2025-01-02")));
        var moved = await Stage(service, File(Lot("L1", "2026-01-05", "10", total: "100.00"), Lot("L2", "2025-02-06", "20", total: "240.00"), Lot("L3", "2025-03-07", "5", total: "60.00")));

        var byId = await service.CompareAsync(Tenant, Company, source.StageId, moved.StageId, LotMatchBasis.LotId, ExchangeIdentityBasis.SourceIdentifiers);
        (byId.SourceStageId, byId.DestinationStageId).Should().Be((source.StageId, moved.StageId));
        byId.Status.Should().Be(HoldingsReconciliationStatus.Breaks);
        byId.Lines.Select(l => (l.Lot, l.Status, l.CostDifference)).Should().Equal(
            ("L1", RollForwardLineStatus.Break, 0m), ("L2", RollForwardLineStatus.Break, -10m), ("L3", RollForwardLineStatus.Break, 10m));
        byId.Lines[0].Note.Should().Be("Acquired 2024-01-05 in the source and 2026-01-05 in the destination.");
        byId.Lines[2].Note.Should().StartWith("The holding period starts 2025-01-02 in the source and 2025-03-07 in the destination.");

        var byDate = await service.CompareAsync(Tenant, Company, source.StageId, moved.StageId, LotMatchBasis.AcquisitionDate, ExchangeIdentityBasis.SourceIdentifiers);
        byDate.Lines.Select(l => (l.Lot, l.SourceLots, l.DestinationLots)).Should().Equal(
            ("2024-01-05", 1, 0), ("2025-02-06", 1, 1), ("2025-03-07", 0, 1), ("2025-03-07, held from 2025-01-02", 1, 0), ("2026-01-05", 0, 1));
    }

    [Fact]
    public async Task Compare_ByAcquisitionDatePairsSystemsThatNumberAndSplitLotsDifferently()
    {
        var (service, _) = Services();
        // 10 for 100 against 4 + 6 for 40 + 60; the short lot of the same date stays apart.
        var source = await Stage(service, File(Lot("A-1", "2024-01-05", "10", "10.00"), Lot("A-2", "2024-01-05", "-2", "3.00")));
        var destination = await Stage(service, File(Lot("", "2024-01-05", "4", total: "40.00"), Lot("", "2024-01-05", "6", total: "60.00"), Lot("", "2024-01-05", "-2", total: "6.00")));

        var report = await service.CompareAsync(Tenant, Company, source.StageId, destination.StageId, LotMatchBasis.AcquisitionDate, ExchangeIdentityBasis.SourceIdentifiers);
        (report.Status, report.MatchedLines).Should().Be((HoldingsReconciliationStatus.Reconciled, 2));
        report.Lines.Select(l => (l.Lot, l.SourceLots, l.DestinationLots)).Should().Equal(("2024-01-05", 1, 2), ("2024-01-05 (short)", 1, 1));

        await FluentActions.Awaiting(() => service.CompareAsync(Tenant, Company, source.StageId, destination.StageId, LotMatchBasis.LotId, ExchangeIdentityBasis.SourceIdentifiers))
            .Should().ThrowAsync<ArgumentException>().WithMessage("3 lots have no lot id*");
        await FluentActions.Awaiting(() => service.CompareAsync(Tenant, Company, source.StageId, source.StageId, LotMatchBasis.LotId, ExchangeIdentityBasis.SourceIdentifiers))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => service.CompareAsync(Tenant, Company, source.StageId, destination.StageId, (LotMatchBasis)7, ExchangeIdentityBasis.SourceIdentifiers))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*paired*");
    }

    [Fact]
    public async Task Compare_DoesNotCallUnknownDatesOrCostsAMatch()
    {
        var (service, _) = Services();
        var source = await Stage(service, File(Lot("L1", "", "10", total: "100.00"), Lot("L2", "2025-02-06", "20", total: "250.00")));
        var destination = await Stage(service, File(Lot("L1", "", "10", total: "100"), Lot("L2", "2025-02-06", "20")));
        foreach (var basis in Enum.GetValues<LotMatchBasis>())
        {
            var report = await service.CompareAsync(Tenant, Company, source.StageId, destination.StageId, basis, ExchangeIdentityBasis.SourceIdentifiers);
            report.Status.Should().Be(HoldingsReconciliationStatus.NotComparable);
            report.Lines.Should().HaveCount(2).And.OnlyContain(l => l.Status == RollForwardLineStatus.NotComparable && l.CostDifference != 250m);
        }
    }

    [Fact]
    public async Task Compare_SeesUnitsThatChangedHoldingPeriodWithinOneAcquisitionDate()
    {
        var (service, _) = Services();
        // 10 of 30 units start early in the source, 20 of 30 in the destination. Units, costs and the set of dates all agree.
        var source = await Stage(service, File(Lot("", "2025-03-07", "10", total: "100", start: "2025-01-02"), Lot("", "2025-03-07", "20", total: "200")));
        var destination = await Stage(service, File(Lot("", "2025-03-07", "20", total: "200", start: "2025-01-02"), Lot("", "2025-03-07", "10", total: "100")));
        (await service.CompareAsync(Tenant, Company, source.StageId, destination.StageId, LotMatchBasis.AcquisitionDate, ExchangeIdentityBasis.SourceIdentifiers))
            .Lines.Select(l => l.QuantityDifference).Should().Equal(-10m, 10m);
    }

    [Fact]
    public async Task Compare_DoesNotSumASecurityListedUnderTwoIdentifiers()
    {
        var security = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var (service, _) = Services((SecurityIdentifierKind.Ticker, "AAPL", security), (SecurityIdentifierKind.Isin, "US0378331005", security));
        var twice = await Stage(service, File(Lot("", "2025-03-07", "10", total: "100"), Lot("", "2025-03-07", "10", total: "100", instrument: "US0378331005", type: "ISIN")));
        var once = await Stage(service, File(Lot("", "2025-03-07", "20", total: "200")));
        var report = await service.CompareAsync(Tenant, Company, twice.StageId, once.StageId, LotMatchBasis.AcquisitionDate, ExchangeIdentityBasis.SecurityMasterAsOf);
        (report.Status, report.Lines.Single().QuantityDifference).Should().Be((HoldingsReconciliationStatus.NotComparable, (decimal?)null));
    }

    [Theory]
    // A million units for 5,100: a stated zero is not a rounded 0.0051. 0.01 means 10,000 give or take 5,000, too coarse to confirm it.
    [InlineData("0", RollForwardLineStatus.Break)]
    [InlineData("0.01", RollForwardLineStatus.NotComparable)]
    [InlineData("0.0051", RollForwardLineStatus.Matched)]
    public async Task TieOut_DoesNotLetRoundingHideTheCostOfCheapUnits(string cost, RollForwardLineStatus expected)
    {
        var (service, holdings) = Services();
        var lots = await Stage(service, File(Lot("L1", "2024-01-05", "1000000", total: "5100.00")));
        (await service.TieOutAsync(Tenant, Company, lots.StageId, await Holdings(holdings, ("AAPL", "1000000", cost)), ExchangeIdentityBasis.SourceIdentifiers))
            .Lines.Single().CostStatus.Should().Be(expected);
    }

    [Theory]
    [InlineData("yyyy-MM", false)]
    [InlineData("dd/MM", false)]
    [InlineData("", false)]
    [InlineData("%", false)]
    [InlineData("dd.MM.yy", true)]
    [InlineData("d MMM yyyy", true)]
    public void EveryExchangeRefusesADateFormatThatWouldInventPartOfADate(string format, bool accepted)
    {
        var errors = new[]
        {
            LotExchangeProfiles.Validate(Legacy() with { DateFormat = format }),
            AccountActivityProfiles.Validate(AccountActivityProfiles.Canonical with { ProfileId = "p", DateFormat = format }),
            HoldingsMigrationProfiles.Validate(HoldingsMigrationProfiles.Canonical with { ProfileId = "p", DateFormat = format })
        };
        errors.Should().OnlyContain(e => e.Count == (accepted ? 0 : 1));
    }

    [Fact]
    public async Task Export_NeverPresentsPartOfAFileAsAWholeOne()
    {
        var (service, _) = Services();
        var blocked = await Stage(service, File(Lot("L1", "2024-01-05", "1", "1"), Lot("L2", "bad", "1", "1")));
        FluentActions.Invoking(() => LotExchangeCsvWriter.FromStage(blocked)).Should().Throw<InvalidOperationException>().WithMessage("*Ready*");
        LotExchangeCsvWriter.Rejections(blocked).Should().Contain("InvalidDate");
    }

    // ---- Evidence --------------------------------------------------------------------------------------

    [Fact]
    public async Task RetainedStage_IsStableListedAndRefusedOnceEdited()
    {
        var (service, _) = Services();
        var file = File(Lot("L1", "2024-01-05", "10", "10.00"));
        var stage = await Stage(service, file);
        (await Stage(service, file)).StagedAtUtc.Should().Be(stage.StagedAtUtc);
        (await service.ListStagesAsync(Tenant, Company)).Stages.Single().StageId.Should().Be(stage.StageId);
        (await service.GetStageAsync(Tenant, "company-b", stage.StageId)).Should().BeNull();

        var path = Directory.GetFiles(_root, stage.StageId + ".json", SearchOption.AllDirectories).Single();
        var json = JsonNode.Parse(await System.IO.File.ReadAllTextAsync(path))!;
        json["rows"]![0]!["acquisitionDate"] = "2020-01-05";
        await System.IO.File.WriteAllTextAsync(path, json.ToJsonString());
        await FluentActions.Awaiting(() => service.GetStageAsync(Tenant, Company, stage.StageId)).Should().ThrowAsync<InvalidDataException>().WithMessage("*content-hash*");
    }

    [Fact]
    public async Task RepeatedUpload_RefusesADifferentRetainedFileRestoredAtTheExpectedPath()
    {
        var (service, _) = Services();
        var original = File(Lot("L1", "2024-01-05", "10", "10.00"));
        var first = await Stage(service, original);
        var second = await Stage(service, File(Lot("L2", "2024-03-12", "25", "4.00", account: "ACCT-002")));
        string PathFor(string id) => Directory.GetFiles(_root, id + ".json", SearchOption.AllDirectories).Single();
        var destination = PathFor(first.StageId);
        System.IO.File.Copy(PathFor(second.StageId), destination, overwrite: true);
        var restored = await System.IO.File.ReadAllBytesAsync(destination);

        await FluentActions.Awaiting(() => service.GetStageAsync(Tenant, Company, first.StageId)).Should().ThrowAsync<InvalidDataException>();
        await FluentActions.Awaiting(() => Stage(service, original)).Should().ThrowAsync<InvalidDataException>();
        (await System.IO.File.ReadAllBytesAsync(destination)).Should().Equal(restored);
        (await service.GetStageAsync(Tenant, Company, second.StageId))!.AccountId.Should().Be("ACCT-002");
    }

    private static LotExchangeProfile Legacy() => new("legacy-lots", "legacy",
        new Dictionary<string, string>
        {
            ["account_id"] = "Depot",
            ["lot_id"] = "Los",
            ["acquisition_date"] = "Kauf",
            ["quantity"] = "Stueck",
            ["cost_total"] = "Einstand",
            ["instrument_id"] = "ISIN"
        }, "dd.MM.yyyy", HoldingsDecimalConvention.Comma,
        new Dictionary<string, string> { ["as_of_date"] = "09.12.2026", ["instrument_id_type"] = "ISIN", ["currency"] = "EUR" }, ';');

    private static MemoryStream Bytes(string csv) => new(Encoding.UTF8.GetBytes(csv));

    private static Task<LotExchangeStage> Stage(LotExchangeService service, string csv)
        => service.StageAsync(Tenant, Company, "operator-a", LotExchangeSchema.CanonicalProfileId, "lots.csv", Bytes(csv));

    private static async Task<string> Holdings(HoldingsMigrationService holdings, params (string Id, string Units, string Cost)[] positions)
    {
        var csv = string.Join('\n', positions.Select(p => $"1,position,ACCT-001,{AsOf},TICKER,{p.Id},us_equity,{p.Units},USD,{p.Cost},,,").Prepend(HoldingsHeader)) + "\n";
        var stage = await holdings.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, "h.csv", Bytes(csv));
        stage.Status.Should().Be(HoldingsStageStatus.Ready);
        return stage.StageId;
    }

    private (LotExchangeService Lots, HoldingsMigrationService Holdings) Services(params (SecurityIdentifierKind Kind, string Value, Guid Security)[] claims)
    {
        ISecurityResolver? resolver = null;
        if (claims.Length > 0)
        {
            var store = Substitute.For<ISecurityMasterStore>();
            store.FindIdentityClaimsAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset>(), false, Arg.Any<CancellationToken>())
                .Returns(call => claims.Where(c => c.Kind == call.ArgAt<SecurityIdentifierKind>(0) && c.Value == call.ArgAt<string>(1))
                    .Select(c => new SecurityIdentityClaim(c.Security, true)).ToArray());
            resolver = new SecurityResolver(store);
        }
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "appsettings.json");
        System.IO.File.WriteAllText(path, JsonSerializer.Serialize(new AppConfig(DataRoot: Path.Combine(_root, "data"))));
        var config = new ConfigStore(path);
        var watchlists = new WatchlistService(config);
        using var client = new HttpClient();
        var runs = new PortfolioImportRunService(config, new PortfolioImportService(config, watchlists, client), watchlists, new HoldingsMigrationTests.Queue { Id = Guid.NewGuid() });
        var holdings = new HoldingsMigrationService(config, runs, resolver);
        return (new LotExchangeService(config, holdings, resolver), holdings);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
