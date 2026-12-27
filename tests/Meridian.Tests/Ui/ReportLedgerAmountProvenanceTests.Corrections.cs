using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class ReportLedgerAmountProvenanceTests
{
    [Fact]
    public async Task CorrectionAuthority_RequiresTheCurrentPeriodAndMatchingCaptureScope()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var manifest = fixture.Manifest;
        var checkpoint = manifest.AuthoritativeSource!;
        var source = Substitute.For<IReportingAuthoritativeSource>();
        var authority = new ReportingFinancialCorrectionAuthority(source, fixture.LiveJournals);
        var unavailable = new FinancialCorrectionAuthorityDto(null, null, "Unavailable");
        (await authority.ReadAsync(manifest, fixture.Access with { CompanyId = "foreign" })).Should().Be(unavailable);
        source.ReceivedCalls().Should().BeEmpty();
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();

        var period = new LedgerAccountingPeriod(fixture.Scope.PeriodId, fixture.Scope.LedgerBookId, 2026, 10,
            "Oct 2026", new(2026, 10, 1), new(2026, 10, 31), "Open", DateTimeOffset.UtcNow, null, 7);
        source.CaptureAsync(manifest.ResolvedParameters!, fixture.Access,
            Arg.Is<ReportingAuthoritativeSourceCaptureIntent>(intent => intent.TemplateId == manifest.TemplateId),
            Arg.Any<CancellationToken>()).Returns(_ =>
                ValueTask.FromResult(new ReportingAuthoritativeSourceCapture(checkpoint, [])));
        fixture.LiveJournals.GetPeriodAsync(fixture.Scope.PeriodId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<LedgerAccountingPeriod?>(period));

        (await authority.ReadAsync(manifest, fixture.Access)).Should()
            .Be(new FinancialCorrectionAuthorityDto(checkpoint.CheckpointHash, 7, "Open"));
        period = period with { Version = 8, Status = "HardClosed", ClosedAt = DateTimeOffset.UtcNow };
        (await authority.ReadAsync(manifest, fixture.Access)).Should()
            .Be(new FinancialCorrectionAuthorityDto(checkpoint.CheckpointHash, 8, "HardClosed"));
        checkpoint = checkpoint with { LedgerBookId = Guid.NewGuid().ToString("D") };
        (await authority.ReadAsync(manifest, fixture.Access)).Should().Be(unavailable);
        checkpoint = manifest.AuthoritativeSource!;
        period = period with { LedgerBookId = Guid.NewGuid() };
        (await authority.ReadAsync(manifest, fixture.Access)).Should().Be(unavailable);
    }

    [Fact]
    public void FinancialCorrection_ProposalRequiresCanonicalDecimalTextAndRetainsItsPrecision()
    {
        var json = FinancialCorrectionJsonContext.Default.FinancialCorrectionRequestDto;
        var proposal = new FinancialCorrectionRequestDto("report", Guid.NewGuid(), "ReplaceAmount",
            9007199254740993.000000000001m, "Revised dividend");
        var wire = JsonSerializer.Serialize(proposal, json);
        wire.Should().Contain("\"proposedAmount\":\"9007199254740993.000000000001\"");
        JsonSerializer.Deserialize(wire, json).Should().Be(proposal);
        var numeric = () => JsonSerializer.Deserialize(wire.Replace("\"9007199254740993.000000000001\"", "9007199254740993.000000000001"), json);
        numeric.Should().Throw<JsonException>();
    }

    [Fact]
    public async Task FinancialCorrection_DividendMatchesSyntheticPostingAndInvalidatesOnAuthorityOrMembershipChange()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var income = Activity(fixture, 3, 80m, LedgerAccounts.DividendIncome);
        var manifest = ControlManifest(fixture, "original", [fixture.Opening, income]);
        var reports = new List<ReportingOutputManifest> { manifest };
        var saved = manifest.AuthoritativeSource!.LedgerPopulation!.PayloadJson;
        var stamp = new FinancialCorrectionAuthorityDto(manifest.AuthoritativeSource.CheckpointHash, 1, "HardClosed");
        var authority = Substitute.For<IFinancialCorrectionAuthority>();
        authority.ReadAsync(Arg.Any<ReportingOutputManifest>(), Arg.Any<ReportAccessQueryContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(stamp));
        var service = ImpactReader(reports, authority: authority);
        var proposal = new FinancialCorrectionRequestDto("original", income.Entry.JournalEntryId,
            "ReplaceAmount", 65m, "Dividend withholding was omitted.");
        var preview = await service.SimulateAsync(proposal, fixture.Access);
        preview.Status.Should().Be("Current");
        preview.Result.RequiredActions.Single().Should().Contain("Closed period");
        preview.Result.Postings.Where(row => row.Role != "Original").Sum(row => row.Debit - row.Credit).Should().Be(0);
        var actual = new Meridian.Ledger.Ledger();
        actual.Post(fixture.Opening.Entry);
        actual.Post(income.Entry);
        actual.Post(LedgerJournalReversal.Reverse(income.Entry, Guid.NewGuid(), income.Entry.Timestamp));
        actual.Post(Activity(fixture, 4, 65m, LedgerAccounts.DividendIncome).Entry);
        var expected = ReportingLedgerPopulationSnapshot.ReadCertified(manifest).BuildReportPack(actual).Statements;
        preview.Result.Effects.Single(row => row.Statement == "NAV").After.Should().Be(expected.EndingEquity);
        preview.Result.Effects.Single(row => row.Label == "Net income").After.Should().Be(expected.PeriodIncome!.NetIncome);
        preview.Result.Effects.Single(row => row.Label == "Closing cash").After.Should().Be(expected.CashFlow!.EndingCash);
        preview.Result.Effects.Single(row => row.Label == "Ending capital").After.Should().Be(expected.PartnersCapital!.EndingCapital);
        (await service.GetSimulationAsync(preview.SimulationId, fixture.Access)).Should().BeEquivalentTo(preview);
        stamp = stamp with { PeriodVersion = 2, PeriodStatus = "Open" };
        (await service.GetSimulationAsync(preview.SimulationId, fixture.Access)).Status.Should().Be("Stale");
        stamp = stamp with { PeriodVersion = 1, PeriodStatus = "HardClosed" };
        reports.Add(ControlManifest(fixture, "replacement", [fixture.Opening, income]));
        (await service.GetSimulationAsync(preview.SimulationId, fixture.Access)).Status.Should().Be("Stale");
        var denied = () => service.GetSimulationAsync(preview.SimulationId, fixture.Access with { CompanyId = "foreign" });
        await denied.Should().ThrowAsync<UnauthorizedAccessException>();
        manifest.AuthoritativeSource.LedgerPopulation.PayloadJson.Should().Be(saved);
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task FinancialCorrection_InvestmentAcquisitionAndPartialDisposalReplayBasisGainsAndCash()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var security = Guid.NewGuid();
        var carrying = new LedgerAccount("Shares", LedgerAccountType.Asset, "AAA", SecurityId: security);
        var acquisition = Activity(fixture, 3, -100m, carrying);
        var date = JournalAccountingDate.For(acquisition.Entry);
        var dimensions = fixture.CurrentCash.Dimensions! with { TaxLotId = "lot-1", InstrumentId = security };
        acquisition = acquisition with { Entry = Journal(acquisition, [(carrying, 100m, 0m), (LedgerAccounts.Cash, 0m, 100m)], dimensions) };
        var lot = new LedgerTaxLot("lot-1", date, 10m, 10m, security) { UnitKind = SecurityLotUnitKind.Units, Multiplier = 1m };
        var sale = LedgerTaxLotReliefProjector.Project(new(carrying, date.AddDays(1), 4m, 15m, LedgerTaxLotReliefMethod.Fifo, [lot]));
        var retained = new OpenLotDto(Guid.NewGuid(), security, Guid.NewGuid(), fixture.Scope.LedgerBookId,
            lot.LotId, date, 10m, 10m, 100m, 100m, 1, new(LotQuantityBasis.Units, "USD", "USD", 1m, 100m, 100m, date, null, []));
        sale = sale with { CanonicalOpenLots = [retained] };
        var disposed = Activity(fixture, 4, 60m, carrying);
        disposed = disposed with { Entry = sale.ToJournalEntry(disposed.Entry.JournalEntryId, disposed.Entry.Timestamp, "Sale", lineDimensions: dimensions) };
        var manifest = ControlManifest(fixture, "test", [fixture.Opening, acquisition, disposed], disposals: [sale]);
        var correction = Preview(manifest, acquisition, "ReplaceAmount", 120m);
        correction.Effects.Single(row => row.Label.EndsWith("Cost basis")).After.Should().Be(48m);
        correction.Effects.Single(row => row.Label.EndsWith("Realized gain or loss")).After.Should().Be(12m);
        correction.Effects.Single(row => row.Label.EndsWith("Basis after retained disposals")).After.Should().Be(72m);
        correction.Effects.Single(row => row.Label == "Closing cash").After.Should().Be(65m);
        correction.Effects.Single(row => row.Statement == "NAV").Change.Should().Be(-8m);
        var repriced = Preview(manifest, disposed, "SalePrice", 17m);
        repriced.Effects.Single(row => row.Label.EndsWith("Proceeds")).After.Should().Be(68m);
        repriced.Effects.Single(row => row.Statement == "NAV").Change.Should().Be(8m);
        var whole = Preview(manifest, disposed, "ReplaceAmount", 60m);
        whole.Effects.Should().BeEmpty();
        whole.Issues.Should().Contain(issue => issue.Confidence == "Unmodeled");
    }

    [Fact]
    public async Task FinancialCorrection_AmortizationAndShortCoverReuseLedgerProjectors()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var carrying = new LedgerAccount("Bond", LedgerAccountType.Asset, "BND");
        var accrual = FixedIncomeAmortizationProjector.Project(new("BND", carrying, 0m, 3m, 0m));
        var fixedIncome = Activity(fixture, 3, 3m, carrying);
        fixedIncome = fixedIncome with { Entry = Journal(fixedIncome, accrual.Lines, fixture.CurrentCash.Dimensions!) };
        var report = ControlManifest(fixture, "report", [fixture.Opening, fixedIncome]);
        var changed = Preview(report, fixedIncome, "Amortization", 5m);
        changed.Effects.Single(row => row.Statement == "Fixed income").Change.Should().Be(2m);
        changed.Effects.Single(row => row.Label == "Net income").Change.Should().Be(2m);
        changed.Issues.Should().Contain(issue => issue.Area == "Fixed income" && issue.Confidence == "Potential");

        var shortAccount = new LedgerAccount(LedgerAccounts.ShortSecuritiesPayableAccountName, LedgerAccountType.Liability, "AAA");
        var opening = Activity(fixture, 4, 55m, shortAccount);
        var cover = Activity(fixture, 5, -45m, shortAccount);
        cover = cover with
        {
            Entry = LedgerCashFlowAttribution.WithClassifiedActivity(
                Journal(cover, ShortLotJournalProjector.Cover(shortAccount, 55m, 45m), fixture.CurrentCash.Dimensions!),
                LedgerCashFlowCategory.Investing, "Cover")
        };
        var shortReport = ControlManifest(fixture, "short", [fixture.Opening, opening, cover]);
        var proposed = Preview(shortReport, cover, "ShortCoverCost", 60m);
        proposed.Issues.Should().BeEmpty();
        proposed.Effects.Single(row => row.Statement == "Short sale").After.Should().Be(-5m);
        proposed.Effects.Single(row => row.Statement == "NAV").Change.Should().Be(-15m);
    }

    [Fact]
    public async Task FinancialCorrection_ForeignReversalPreservesCurrencyAndRefusesAnUnpricedReplacement()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var original = Activity(fixture, 3, 11m, LedgerAccounts.DividendIncome);
        var entry = original.Entry;
        var lines = entry.Lines.Select(line => new LedgerEntry(line.EntryId, entry.JournalEntryId, entry.Timestamp,
            line.Account, line.Debit, line.Credit, entry.Description, line.Dimensions,
            new("EUR", "USD", line.Debit > 0m ? 10m : 0m, line.Credit > 0m ? 10m : 0m, 1.1m))).ToArray();
        original = original with { Entry = new(entry.JournalEntryId, entry.Timestamp, entry.Description, lines, entry.Metadata) };
        var manifest = ControlManifest(fixture, "foreign", [fixture.Opening, original]);
        var service = ImpactReader([manifest]);
        var saved = await service.SimulateAsync(new(manifest.RunId, original.Entry.JournalEntryId,
            "Reverse", null, "Reverse FX dividend"), fixture.Access);
        (await service.GetSimulationAsync(saved.SimulationId, fixture.Access)).Should().BeEquivalentTo(saved);
        var result = saved.Result;
        var reversed = result.Postings.Where(row => row.Role == "Reversal").ToArray();
        reversed.Sum(row => row.TransactionDebit).Should().Be(10m);
        reversed.Should().OnlyContain(row => row.FxRateToFunctional == 1.1m && row.TransactionCurrency == "EUR");
        result.Effects.Single(row => row.Statement == "NAV").Change.Should().Be(-11m);
        Preview(manifest, original, "ReplaceAmount", 24m).Issues.Should().Contain(item => item.Confidence == "Unmodeled");
        FluentActions.Invoking(() => Preview(manifest, original, "ReplaceAmount", -1m)).Should().Throw<ArgumentException>();
    }

    private static FinancialCorrectionProjectionDto Preview(ReportingOutputManifest manifest, LedgerJournalEntryRecord journal,
        string operation, decimal? amount) => FinancialCorrectionSimulator.Project(manifest,
            new(manifest.RunId, journal.Entry.JournalEntryId, operation, amount, "Check the proposed posting."),
            new(manifest.AuthoritativeSource!.CheckpointHash, 1, "Open"));

    private static JournalEntry Journal(LedgerJournalEntryRecord record,
        IReadOnlyList<(LedgerAccount account, decimal debit, decimal credit)> lines, LedgerLineDimensionSet dimensions)
        => new(record.Entry.JournalEntryId, record.Entry.Timestamp, record.Entry.Description,
            lines.Select(line => new LedgerEntry(Guid.NewGuid(), record.Entry.JournalEntryId, record.Entry.Timestamp,
                line.account, line.debit, line.credit, record.Entry.Description, dimensions)).ToArray(), record.Entry.Metadata);
}
