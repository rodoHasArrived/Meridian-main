using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// Since-inception private-capital performance (W10-PERF-001 investor lane). Expected values are derived
/// by hand below, not by calling the kernel: with a call of 1,000,000 on 2025-01-01, a distribution of
/// 300,000 on 2026-01-01 (365 days), and certified closing capital of 900,000 on 2027-01-01 (730 days),
/// the IRR solves −1,000,000 + 300,000·x + 900,000·x² = 0 with x = 1/(1+r), i.e. 9x² + 3x − 10 = 0, so
/// x = (−3 + √369) / 18 and r = 0.1104686356; the two-year period return is (1+r)² − 1 = 0.2331405907.
/// DPI = 0.3, RVPI = 0.9, TVPI = 1.2.
/// </summary>
public sealed class PrivateCapitalPerformanceCalculatorTests
{
    private static readonly DateOnly Inception = new(2025, 1, 1);
    private static readonly DateOnly DistributionDate = new(2026, 1, 1);
    private static readonly DateOnly CertifiedAsOf = new(2027, 1, 1);
    private const decimal ExpectedIrr = 0.1104686356m;
    private const decimal ExpectedPeriodReturn = 0.2331405907m;

    [Fact]
    public void ClusteredRoots_BlockBothInvestorAndFundReturns()
    {
        var end = new DateOnly(2028, 1, 1);
        var investor = Measure(
            [
                Entry("call-1", ManualJournalEntryTypeDto.CapitalCall, Inception, 1_000_000m),
                Entry("dist-1", ManualJournalEntryTypeDto.Distribution, DistributionDate, 3_400_700m),
                Entry("call-2", ManualJournalEntryTypeDto.CapitalCall, CertifiedAsOf, 3_851_610.10m)
            ],
            new PrivateCapitalResidualValue(1_452_924.12m, "USD", end, "certified-partners-capital:run-1"), end);

        foreach (var item in new[] { investor, PrivateCapitalPerformanceCalculator.MeasureFund([investor]).Single() })
        {
            item.NetReturn!.Status.Should().Be("ReviewRequired");
            item.NetReturn.XirrStatus.Should().Be("MultipleRoots");
            item.NetReturn.Value.Should().BeNull();
            item.NetReturn.AnnualizedValue.Should().BeNull();
            item.NetReturn.CandidateRates.Should().HaveCount(3);
        }
    }

    [Fact]
    public void WorkedExample_ReportsMultiplesAndNetIrr_AndTreatsFeesAsPartOfReturn()
    {
        var result = Measure(WorkedExampleEntries(), Residual(900_000m));

        result.Status.Should().Be("Reported");
        result.PaidIn.Should().Be(1_000_000m);
        result.Distributed.Should().Be(300_000m);
        result.ResidualValue.Should().Be(900_000m);
        result.Dpi.Should().Be(0.3m);
        result.Rvpi.Should().Be(0.9m);
        result.Tvpi.Should().Be(1.2m);
        result.InceptionDate.Should().Be(Inception);
        result.AsOf.Should().Be(CertifiedAsOf);
        result.NetReturn!.Convention.Should().Be("MoneyWeighted");
        result.NetReturn.Status.Should().Be("Reported");
        result.NetReturn.AnnualizedValue!.Value.Should().BeApproximately(ExpectedIrr, 0.000001m);
        result.NetReturn.Value!.Value.Should().BeApproximately(ExpectedPeriodReturn, 0.000001m);
        result.Flows.Select(f => f.Kind).Should().Equal("PaidIn", "Distribution");
        result.ExcludedEntries.Should().ContainSingle(e => e.SubledgerEntryId == "fee-1")
            .Which.Reason.Should().Contain("not an external flow");
    }

    [Fact]
    public void WithoutCertifiedResidual_DpiIsReported_ButResidualMultiplesAndReturnAreMissingNotZero()
    {
        var result = Measure(WorkedExampleEntries(), residual: null, asOf: CertifiedAsOf);

        result.Dpi.Should().Be(0.3m);
        result.ResidualValue.Should().BeNull();
        result.Rvpi.Should().BeNull();
        result.Tvpi.Should().BeNull();
        result.NetReturn.Should().BeNull();
        result.Status.Should().Be("Reported");
        result.Reasons.Should().Contain(r => r.Contains("missing, not zero"));
    }

    [Fact]
    public void UnpostedCall_MakesEveryFigureProForma()
    {
        var entries = WorkedExampleEntries();
        entries[0] = entries[0] with { IsPosted = false, ApprovalState = ManualJournalEntryStatusDto.Approved };

        var result = Measure(entries, Residual(900_000m));

        result.Status.Should().Be("ProForma");
        result.NetReturn!.Status.Should().Be("ProForma");
        result.Tvpi.Should().Be(1.2m, "a pro-forma figure is still computed, only labeled");
    }

    [Fact]
    public void LaterFlowsRejectedJournalsAndOtherCurrencies_AreExcludedWithReasons()
    {
        var entries = WorkedExampleEntries();
        entries.Add(Entry("late", ManualJournalEntryTypeDto.Distribution, new DateOnly(2027, 3, 1), 50_000m));
        entries.Add(Entry("rejected", ManualJournalEntryTypeDto.CapitalCall, new DateOnly(2025, 2, 1), 400_000m)
            with
        { ApprovalState = ManualJournalEntryStatusDto.Rejected });

        var clean = Measure(entries, Residual(900_000m));

        clean.PaidIn.Should().Be(1_000_000m);
        clean.Distributed.Should().Be(300_000m);
        clean.Status.Should().Be("Reported");
        clean.ExcludedEntries.Select(e => e.SubledgerEntryId).Should().Contain(["late", "rejected"]);

        entries.Add(Entry("eur", ManualJournalEntryTypeDto.CapitalCall, new DateOnly(2025, 3, 1), 10_000m) with { Currency = "EUR" });
        var mixed = Measure(entries, Residual(900_000m));

        mixed.Status.Should().Be("ReviewRequired");
        mixed.PaidIn.Should().Be(1_000_000m, "an amount in another currency is never summed");
    }

    [Fact]
    public void LpTransferAndMismatchedResidualCurrency_AreReviewRequired()
    {
        var entries = WorkedExampleEntries();
        entries.Add(Entry("transfer", ManualJournalEntryTypeDto.LpTransfer, new DateOnly(2025, 6, 1), 100_000m));

        Measure(entries, Residual(900_000m)).Status.Should().Be("ReviewRequired");

        var wrongCurrency = Measure(WorkedExampleEntries(), Residual(900_000m) with { Currency = "EUR" });
        wrongCurrency.Status.Should().Be("ReviewRequired");
        wrongCurrency.ResidualValue.Should().BeNull();
    }

    [Fact]
    public void DistributionBeforeFirstPaidIn_IsReviewRequired()
    {
        var entries = WorkedExampleEntries();
        entries.Add(Entry("early", ManualJournalEntryTypeDto.Distribution, new DateOnly(2024, 12, 1), 10_000m));

        Measure(entries, Residual(900_000m)).Status.Should().Be("ReviewRequired");
    }

    [Fact]
    public void FundScope_SumsResidualsOnlyWhenEveryAccountIsCertified()
    {
        var lp1 = Measure(WorkedExampleEntries(), Residual(900_000m));
        var lp2 = PrivateCapitalPerformanceCalculator.MeasureInvestor("CA-2", "LP-2", "USD",
            WorkedExampleEntries().Select(e => e with
            {
                SubledgerEntryId = e.SubledgerEntryId + "-2",
                CapitalAccountId = "CA-2",
                InvestorId = "LP-2",
                GrossAmount = e.GrossAmount / 2m
            }), Residual(450_000m));

        var fund = PrivateCapitalPerformanceCalculator.MeasureFund([lp1, lp2]).Should().ContainSingle().Subject;

        fund.Scope.Should().Be("Fund");
        fund.PaidIn.Should().Be(1_500_000m);
        fund.ResidualValue.Should().Be(1_350_000m);
        fund.Tvpi.Should().Be(1.2m);
        fund.NetReturn!.AnnualizedValue!.Value.Should().BeApproximately(ExpectedIrr, 0.000001m,
            "a proportionally scaled LP has the same IRR, so the pooled IRR is unchanged");

        var lp2Uncertified = lp2 with { ResidualValue = null, ResidualValueSource = null };
        var partial = PrivateCapitalPerformanceCalculator.MeasureFund([lp1, lp2Uncertified]).Single();
        partial.ResidualValue.Should().BeNull("a partial sum would understate the fund's residual value");
        partial.Tvpi.Should().BeNull();
        partial.Dpi.Should().Be(0.3m);
        partial.Reasons.Should().Contain(r => r.Contains("CA-2"));
    }

    [Fact]
    public void Attach_UsesOnlyTheSingleCertifiedClosingRow_AsResidualValue()
    {
        var account = Account(WorkedExampleEntries()) with
        {
            CertifiedCapitalAmounts = [Binding("open", "Opening", 1_000_000m), Binding("close", "Closing", 900_000m)]
        };
        var workbench = Workbench(account) with { CertifiedCapitalRunId = "run-1" };

        var attached = PrivateCapitalPerformanceCalculator.Attach(workbench, CertifiedAsOf);

        var performance = attached.InvestorAccounts.Single().Performance!;
        performance.ResidualValue.Should().Be(900_000m);
        performance.ResidualValueSource.Should().Be("certified-partners-capital:run-1");
        performance.Tvpi.Should().Be(1.2m);
        attached.FundPerformance.Should().ContainSingle().Which.Tvpi.Should().Be(1.2m);

        var ambiguous = Workbench(account with
        {
            CertifiedCapitalAmounts = [Binding("c1", "Closing", 900_000m), Binding("c2", "Closing", 1m)]
        }) with
        { CertifiedCapitalRunId = "run-1" };
        var ambiguousResult = PrivateCapitalPerformanceCalculator.Attach(ambiguous, CertifiedAsOf).InvestorAccounts.Single().Performance!;
        ambiguousResult.ResidualValue.Should().BeNull();
        ambiguousResult.Reasons.Should().Contain(r => r.Contains("none is chosen"));

        var secondAccount = account with { AccountKey = "CA-9|LP-1|USD", CapitalAccountId = "CA-9" };
        var shared = PrivateCapitalPerformanceCalculator.Attach(
            Workbench(account) with { InvestorAccounts = [account, secondAccount], CertifiedCapitalRunId = "run-1" }, CertifiedAsOf);
        shared.InvestorAccounts.Should().OnlyContain(a => a.Performance!.ResidualValue == null,
            "one per-investor closing row cannot be split across two accounts or counted twice");
        shared.FundPerformance.Single().ResidualValue.Should().BeNull();

        var uncertified = PrivateCapitalPerformanceCalculator.Attach(Workbench(Account(WorkedExampleEntries())), null);
        uncertified.InvestorAccounts.Single().Performance!.Dpi.Should().Be(0.3m);
        uncertified.InvestorAccounts.Single().Performance!.Tvpi.Should().BeNull();
    }

    private static PrivateCapitalPerformanceDto Measure(
        IEnumerable<PrivateCapitalCapitalAccountSubledgerEntryDto> entries,
        PrivateCapitalResidualValue? residual,
        DateOnly? asOf = null)
        => PrivateCapitalPerformanceCalculator.MeasureInvestor("CA-1", "LP-1", "USD", entries, residual, asOf);

    private static PrivateCapitalResidualValue Residual(decimal amount)
        => new(amount, "USD", CertifiedAsOf, "certified-partners-capital:run-1");

    private static List<PrivateCapitalCapitalAccountSubledgerEntryDto> WorkedExampleEntries() =>
    [
        Entry("call-1", ManualJournalEntryTypeDto.CapitalCall, Inception, 1_000_000m),
        Entry("fee-1", ManualJournalEntryTypeDto.ManagementFee, new DateOnly(2025, 6, 30), 20_000m),
        Entry("dist-1", ManualJournalEntryTypeDto.Distribution, DistributionDate, 300_000m)
    ];

    private static PrivateCapitalCapitalAccountSubledgerEntryDto Entry(
        string id, ManualJournalEntryTypeDto type, DateOnly date, decimal gross)
        => new(id, "CA-1", "LP-1", "USD", "event-" + id, type.ToString(), type, ManualJournalEntryStatusDto.Posted,
            Guid.NewGuid(), date, gross, 0m, 0m, "", [], [], DateTimeOffset.UnixEpoch, IsPosted: true);

    private static ReportLedgerAmountBindingDto Binding(string id, string measure, decimal amount)
        => new(id, id, amount, "USD", new LedgerAmountScopeDto("tenant", "company", "fund-a", Guid.Empty, Guid.Empty), [], [])
        {
            StatementRow = new("Partners' Capital", "row-" + id, measure, null, "LP-1")
        };

    private static CapitalAccountWorkbenchInvestorAccountDto Account(IReadOnlyList<PrivateCapitalCapitalAccountSubledgerEntryDto> entries)
        => new("CA-1|LP-1|USD", "CA-1", "LP-1", "USD", "/route", PrivateCapitalFundEventLedgerReadinessDto.EvidenceMissing,
            "", "", "", null, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0, 0, 0, 0, 0, 0, "", [], [], [], entries, [], [], []);

    private static CapitalAccountWorkbenchDto Workbench(CapitalAccountWorkbenchInvestorAccountDto account)
        => new("fund-a", null, DateTimeOffset.UnixEpoch, null, null, "USD", "/workbench", "", "", 1, 0, 0, 0, 0, 0m,
            [account], [], [], [], []);
}
