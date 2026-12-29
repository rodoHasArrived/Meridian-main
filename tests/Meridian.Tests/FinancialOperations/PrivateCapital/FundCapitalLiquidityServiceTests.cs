using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Ledger;
using NSubstitute;
using static Meridian.Tests.FinancialOperations.PrivateCapital.FundUnitRegisterScenario;

namespace Meridian.Tests.FinancialOperations.PrivateCapital;

/// <summary>
/// The liquidity ladder read from retained records. The register dealt a 110,000 redemption on
/// 30 June and declared 11,000 on 30 September, payable 7 October; the commitment register holds
/// 500,000 committed, 100,000 called and 80,000 received.
/// </summary>
public sealed class FundCapitalLiquidityServiceTests : IDisposable
{
    private static readonly DateOnly AsOf = new(2026, 10, 1);
    private static readonly DateOnly Horizon = new(2026, 12, 31);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fund-liquidity-" + Guid.NewGuid().ToString("N"));
    private readonly ILedgerJournalStore _journals = Substitute.For<ILedgerJournalStore>();
    private readonly IPrivateCapitalStore _commitments = Substitute.For<IPrivateCapitalStore>();
    private readonly FundUnitRegisterScenario _fund;

    public FundCapitalLiquidityServiceTests()
    {
        _fund = new(new FilePrivateCapitalRecordStore(_root), _journals);
        Post();
        var scope = _fund.Scope;
        _commitments.ListCommitmentsAsync(default!, default).ReturnsForAnyArgs([new("commit-1", scope, 1, "investor-c", "capital-c", 500_000m, Inception, Inception, null, true,
            PrivateCapitalCommitmentApprovalStatus.Approved, ["evidence"], Maker, DateTimeOffset.UnixEpoch)]);
        _commitments.ListCallsAsync(default!, default).ReturnsForAnyArgs([new("call-1", scope, "period", new(2026, 9, 1), new(2026, 10, 15), 100_000m, null, "hash",
            [new("call-1:commit-1", "commit-1", 1, "investor-c", "capital-c", 100_000m, 500_000m, 400_000m)], Maker, DateTimeOffset.UnixEpoch)]);
        _commitments.ListPostingReceiptsAsync(default!, default).ReturnsForAnyArgs([Receipt("p-1", "Issuance", 100_000m, new(2026, 9, 1)), Receipt("p-2", "Funding", 80_000m, new(2026, 9, 20))]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private FundCapitalLiquidityService Service => new(_fund.Service, _commitments);

    private PrivateCapitalPostingReceiptDto Receipt(string id, string kind, decimal amount, DateOnly date) =>
        new(id, _fund.Scope, "commit-1", "call-1", "call-1:commit-1", kind, amount, Guid.NewGuid(), date);

    private void Post(params LedgerJournalEntryRecord[] records) =>
        _journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(records);

    private async Task BuildFundAsync()
    {
        await _fund.BuildAsync();
        await _fund.DistributeAsync();
    }

    private static FundCapitalLiquidityFromRecordsRequest Request(decimal? cash = 150_000m, int? days = 100) => new(AsOf, Horizon, cash, cash is null ? null : "bank statement", days);

    [Fact]
    public async Task Ladder_ReadsRegisterAndCommitments_WithoutTypedActivity()
    {
        await BuildFundAsync();

        var result = await Service.BuildAsync(_fund.Scope, Request());

        var usd = result.Ladder.Currencies.Should().ContainSingle().Subject;
        // 30 June + 100 days is 8 October. Confirmed-only counts no inflow; contractual adds the 20,000 still owed on the call.
        usd.Rows.Select(row => (row.Date, row.ConfirmedOnlyBalance, row.ContractualBalance)).Should().Equal(
            (AsOf, 150_000m, 150_000m), (new DateOnly(2026, 10, 7), 139_000m, 139_000m),
            (new DateOnly(2026, 10, 8), 29_000m, 29_000m), (new DateOnly(2026, 10, 15), 29_000m, 49_000m));
        (usd.TotalCommitment, usd.Called, usd.Funded, usd.Uncalled, usd.CalledUnpaid, usd.Unfunded).Should().Be((500_000m, 100_000m, 80_000m, 400_000m, 20_000m, 420_000m));
        usd.Gaps.Should().BeEmpty();
        result.CommitmentsIncluded.Should().BeTrue();
        result.PostedLedgerCash.Should().BeNull("no cash line is posted, which is not the same as nil");
        result.Notes.Should().Contain(note => note.Contains("100 calendar days")).And.Contain(note => note.Contains("do not match posted capital"));
    }

    [Fact]
    public async Task Ladder_CountsOnlyWhatIsStillUnpaid_AndOnlyPaymentsMadeByTheAsOfDate()
    {
        await BuildFundAsync();
        Post(Journal("red-a", "investor-a", RedemptionDate, "Redemption", ("Investor Capital", LedgerAccountType.Equity, -110_000m), ("Redemption Payable", LedgerAccountType.Liability, 110_000m)),
            Journal("red-a", "investor-a", new(2026, 9, 15), "RedemptionPayment", ("Redemption Payable", LedgerAccountType.Liability, -70_000m), ("Cash", LedgerAccountType.Asset, 70_000m)),
            Journal("red-a", "investor-a", new(2026, 10, 5), "RedemptionPayment", ("Redemption Payable", LedgerAccountType.Liability, -40_000m), ("Cash", LedgerAccountType.Asset, 40_000m)));

        var result = await Service.BuildAsync(_fund.Scope, Request());

        result.Ladder.Currencies.Single().Flows.Should().ContainSingle(flow => flow.SourceKind == "redemption-payable").Which.Amount.Should().Be(-40_000m, "the October payment had not been made");
        result.PostedLedgerCash.Should().Be(-70_000m);
        result.Notes.Should().Contain(note => note.Contains("differ by 220000"));
        (await _fund.Service.TieOutAsync(_fund.Scope, Class)).Rows.Single(row => row.FundEventId == "red-a").Outstanding.Should().Be(0m);
    }

    [Fact]
    public async Task Ladder_NeverFillsAGapWithAnAssumption()
    {
        await BuildFundAsync();
        var noTerms = () => Service.BuildAsync(_fund.Scope, Request(days: null));
        await noTerms.Should().ThrowAsync<ArgumentException>().WithMessage("*holds no payment terms*");
        var unnamed = () => Service.BuildAsync(_fund.Scope, new(AsOf, Horizon, 1m, RedemptionPaymentDays: 1));
        await unnamed.Should().ThrowAsync<ArgumentException>().WithMessage("*bank source*");

        var noCash = (await Service.BuildAsync(_fund.Scope, Request(cash: null))).Ladder.Currencies.Single();
        noCash.Status.Should().Be(FundLiquidityLadderStatus.Blocked);
        noCash.Rows.Should().OnlyContain(row => row.ConfirmedOnlyBalance == null);

        var noAuthority = await new FundCapitalLiquidityService(_fund.Service).BuildAsync(_fund.Scope, Request());
        noAuthority.CommitmentsIncluded.Should().BeFalse();
        noAuthority.Notes.Should().Contain(note => note.Contains("missing from this ladder"));
    }

    [Fact]
    public async Task Ladder_ListsSubscriptionsWaitingForCashAsAnticipatedOnly()
    {
        await _fund.OpenAsync();
        await _fund.DealAsync(Dealing(Inception, 0m, Subscribe("sub-a", "investor-a", 1_000m), Subscribe("sub-w", "investor-w", 500m, confirmed: false)));

        var usd = (await Service.BuildAsync(_fund.Scope, Request(cash: 1_000m, days: null))).Ladder.Currencies.Single();

        usd.Flows.Should().ContainSingle(flow => flow.SourceId == "class-a:sub-w").Which.Certainty.Should().Be(FundLiquidityCertainty.Anticipated);
        (usd.Rows[0].ConfirmedOnlyBalance, usd.Rows[0].ContractualBalance, usd.Rows[0].AnticipatedBalance).Should().Be((1_000m, 1_000m, 1_500m));
    }

    [Fact]
    public async Task TieOut_ShowsDistributionsAndPaymentsThatDoNotAgree()
    {
        await BuildFundAsync();
        Post(Journal("sub-a", "investor-a", Inception, "Subscription", ("Cash", LedgerAccountType.Asset, -1_000_000m), ("Investor Capital", LedgerAccountType.Equity, 1_000_000m)),
            Journal("sub-b", "investor-b", SecondDealing, "Subscription", ("Cash", LedgerAccountType.Asset, -200_000m), ("Investor Capital", LedgerAccountType.Equity, 200_000m)),
            // Redeemed straight to cash: posted and paid by one journal.
            Journal("red-a", "investor-a", RedemptionDate, "Redemption", ("Investor Capital", LedgerAccountType.Equity, -110_000m), ("Cash", LedgerAccountType.Asset, 110_000m)),
            Journal("class-a:dist-1", "investor-a", RecordDate, "Distribution", ("Investor Capital", LedgerAccountType.Equity, -9_000m), ("Cash", LedgerAccountType.Asset, 9_000m)),
            Journal("class-a:dist-1", "investor-a", RecordDate, "DistributionPayment", ("Fund Distribution Payable", LedgerAccountType.Liability, -9_000m), ("Cash", LedgerAccountType.Asset, 9_000m)),
            Journal("class-a:dist-1", "investor-z", RecordDate, "Distribution", ("Investor Capital", LedgerAccountType.Equity, -50m), ("Cash", LedgerAccountType.Asset, 50m)),
            // A closed-end waterfall distribution in the same book is governed elsewhere.
            Journal("fund-event:fund-1:distribution:x", "investor-a", RecordDate, "Distribution", ("Investor Capital", LedgerAccountType.Equity, -7m), ("Cash", LedgerAccountType.Asset, 7m)));

        var tie = await _fund.Service.TieOutAsync(_fund.Scope, Class);

        tie.Rows.Select(row => (row.FundEventId, row.InvestorId, row.Status, row.Outstanding)).Should().Equal(
            ("sub-a", "investor-a", FundUnitLedgerTieStatus.Matched, null), ("sub-b", "investor-b", FundUnitLedgerTieStatus.Matched, null),
            ("red-a", "investor-a", FundUnitLedgerTieStatus.Matched, 0m), ("class-a:dist-1", "investor-a", FundUnitLedgerTieStatus.Differs, -9_000m),
            ("class-a:dist-1", "investor-b", FundUnitLedgerTieStatus.NotPosted, 2_000m), ("class-a:dist-1", "investor-z", FundUnitLedgerTieStatus.NotInRegister, null));
        tie.Rows[3].Issue.Should().Be("More has been paid than is owed.");
        tie.OutstandingPayables.Should().Be(2_000m, "an overpayment to one investor does not settle another");
        // Before distributions were compared, this class read as tied while 2,000 was never posted.
        (tie.IsTied, tie.Difference).Should().Be((false, 1_950m));
    }

    // Each amount is a credit; a debit is negative.
    private static LedgerJournalEntryRecord Journal(string fundEvent, string investor, DateOnly date, string type, params (string Name, LedgerAccountType Type, decimal Credit)[] lines)
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return new(new JournalEntry(id, at, "Synthetic", lines.Select(line => new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount(line.Name, line.Type),
            Math.Max(0m, -line.Credit), Math.Max(0m, line.Credit), "Synthetic")).ToArray(),
            new JournalEntryMetadata(EffectiveDate: date, FundEventId: fundEvent, FundEventType: type, InvestorId: investor)), Guid.NewGuid(), Guid.NewGuid(), null, null, 1, at);
    }
}
