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
/// The register's strikes tied to the posted ledger, over the synthetic class in
/// <see cref="FundUnitRegisterScenario"/>: 1,000,000 in on 2 January, 200,000 on 31 March, a
/// 120,000 gain on 15 May and a 110,000 redemption on 30 June. The ledger is built to agree with
/// every strike, then a journal is back-dated.
/// </summary>
public sealed class FundUnitRegisterLedgerValuationTests : IDisposable
{
    private static readonly DateOnly GainDate = new(2026, 5, 15);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fund-unit-valuation-" + Guid.NewGuid().ToString("N"));
    private readonly ILedgerJournalStore _journals = Substitute.For<ILedgerJournalStore>();
    private readonly List<LedgerJournalEntryRecord> _posted = [];
    private readonly FundUnitRegisterScenario _fund;

    public FundUnitRegisterLedgerValuationTests()
    {
        _fund = new FundUnitRegisterScenario(new FilePrivateCapitalRecordStore(_root), _journals);
        _journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(_ => _posted.ToArray());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task EveryStrike_AgreesWithALedgerPostedToMatch()
    {
        await _fund.BuildAsync();
        PostAgreeingLedger();

        var check = await _fund.Service.CheckLedgerValuationsAsync(_fund.Scope);

        check.Tolerance.Should().Be(0.01m);
        check.Rows.Select(row => (row.ValuationDate, row.StruckNetAssets, row.LedgerNetAssets, row.Status)).Should().Equal(
            (Inception, 0m, 0m, FundLedgerValuationCheckStatus.Agrees),
            (SecondDealing, 1_000_000m, 1_000_000m, FundLedgerValuationCheckStatus.Agrees),
            (RedemptionDate, 1_320_000m, 1_320_000m, FundLedgerValuationCheckStatus.Agrees));
        check.Agrees.Should().BeTrue();
    }

    [Fact]
    public async Task BackDatedJournal_AfterTheStrike_ShowsOnTheStrikesItChanges_AndBlocksTheStatement()
    {
        await _fund.BuildAsync();
        PostAgreeingLedger();
        // A trade correction booked in July for 1 May: a 50,000 loss the 30 June strike did not see.
        _posted.Add(Income(new(2026, 5, 1), -50_000m));

        var check = await _fund.Service.CheckLedgerValuationsAsync(_fund.Scope);

        check.Rows.Single(row => row.ValuationDate == SecondDealing).Status.Should().Be(FundLedgerValuationCheckStatus.Agrees);
        var june = check.Rows.Single(row => row.ValuationDate == RedemptionDate);
        june.Status.Should().Be(FundLedgerValuationCheckStatus.Differs);
        june.LedgerNetAssets.Should().Be(1_270_000m);
        june.Variance.Should().Be(-50_000m);
        june.Reason.Should().Contain("1320000").And.Contain("1270000");

        var view = await _fund.Service.GetAsync(_fund.Scope, Class);
        var preview = await _fund.Service.PreviewStatementAsync(_fund.Scope, Class, new(Inception, RedemptionDate));
        preview.RetentionBlockers.Should().ContainSingle().Which.Should().Contain("2026-06-30");
        var retain = () => _fund.Service.RetainStatementAsync(_fund.Scope, Class,
            new(Guid.NewGuid(), view.Revision, new(Inception, RedemptionDate), "Half-year statement"), Maker);
        await retain.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no longer agrees with the ledger*");

        // The first quarter is untouched by the correction and can still be stated.
        (await _fund.Service.PreviewStatementAsync(_fund.Scope, Class, new(Inception, SecondDealing))).RetentionBlockers.Should().BeEmpty();
    }

    [Fact]
    public async Task LedgerValuation_PricesTheNextDealing_FromThePostedBalances()
    {
        await _fund.BuildAsync();
        PostAgreeingLedger();
        var july = new DateOnly(2026, 7, 31);

        var valuation = await _fund.Service.ReadLedgerValuationAsync(_fund.Scope, Class, july);

        valuation.Basis.Should().Be(FundLedgerValuationBasis.SingleClassBook);
        valuation.ClassNetAssets.Should().Be(1_210_000m); // 1,320,000 less the 110,000 redemption
        valuation.Lines.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            LineId = "Asset:Cash",
            Kind = FundValuationLineKind.Asset,
            Amount = (decimal?)1_210_000m
        });

        var strike = await _fund.Service.PreviewDealingAsync(_fund.Scope, Class,
            new(july, july, valuation.Lines, [Subscribe("sub-c", "investor-c", 110_000m)], "ledger valuation"));

        strike.Status.Should().Be(FundDealingStrikeStatus.Struck);
        strike.NavPerUnit.Should().Be(11m); // 1,210,000 ÷ 110,000 units
        strike.UnitsIssued.Should().Be(10_000m);
    }

    [Fact]
    public async Task LedgerValuation_InAnotherFunctionalCurrency_IsUnavailableRatherThanConverted()
    {
        await _fund.BuildAsync();
        PostAgreeingLedger();
        _posted.Add(Record(new(2026, 7, 1), null, null, null,
            (new LedgerAccount("Cash (EUR)", LedgerAccountType.Asset), 10_000m, 0m, "EUR"), (LedgerAccounts.RealizedGain, 0m, 10_000m, "EUR")));

        var valuation = await _fund.Service.ReadLedgerValuationAsync(_fund.Scope, Class, new(2026, 7, 31));

        valuation.Lines.Single(line => line.LineId == "Asset:Cash (EUR)").Amount.Should().BeNull("a missing amount blocks the strike");
        (await _fund.Service.CheckLedgerValuationsAsync(_fund.Scope)).Agrees.Should().BeTrue("the euro journal is after every strike");
    }

    [Fact]
    public async Task TwoClasses_ShareTheBooksPerformance_ByTheirNetAssetsAfterTheCommonDealing()
    {
        await _fund.OpenAsync();
        var service = _fund.Service;
        await service.OpenAsync(_fund.Scope, new(Guid.NewGuid(), "class-b", new("Class B", 10m, Inception), "Second class"), Maker);
        await _fund.DealAsync(Dealing(Inception, 0m, Subscribe("sub-a", "investor-a", 600_000m)));
        await DealAsync(service, "class-b", Dealing(Inception, 0m, Subscribe("sub-b", "investor-b", 400_000m)));
        _posted.Add(Capital("sub-a", "investor-a", Inception, 600_000m));
        _posted.Add(Capital("sub-b", "investor-b", Inception, 400_000m));
        _posted.Add(Income(new(2026, 2, 15), 100_000m));

        var a = await service.ReadLedgerValuationAsync(_fund.Scope, Class, SecondDealing);
        var b = await service.ReadLedgerValuationAsync(_fund.Scope, "class-b", SecondDealing);

        a.Basis.Should().Be(FundLedgerValuationBasis.ClassAllocation);
        a.BookNetAssets.Should().Be(1_100_000m);
        a.ClassNetAssets.Should().Be(660_000m); // 600,000 + 60% of 100,000
        b.ClassNetAssets.Should().Be(440_000m);
        (a.ClassNetAssets + b.ClassNetAssets).Should().Be(a.BookNetAssets, "the classes tie to the book");
        a.Lines.Sum(static line => line.Kind == FundValuationLineKind.Asset ? line.Amount : -line.Amount).Should().Be(660_000m);

        // Only class A deals on 31 March, so the book cannot be compared on that date.
        await _fund.DealAsync(new(SecondDealing, SecondDealing, a.Lines, [Subscribe("sub-a2", "investor-a", 66_000m)], "ledger valuation"));
        var check = await service.CheckLedgerValuationsAsync(_fund.Scope);
        check.Rows.Single(row => row.ValuationDate == Inception).Status.Should().Be(FundLedgerValuationCheckStatus.Agrees);
        check.Rows.Single(row => row.ValuationDate == SecondDealing).Reason.Should().Contain("class-b");
    }

    private async Task DealAsync(FundUnitRegisterService service, string classId, FundUnitRegisterDealingInput input)
    {
        var scope = _fund.Scope;
        var before = await service.GetAsync(scope, classId);
        var proposed = await service.ProposeDealingAsync(scope, classId, new(Guid.NewGuid(), before.Revision, input, "Priced"), Maker);
        var open = proposed.Activities.Single(item => item.Status == FundUnitActivityStatus.Proposed);
        await service.DecideAsync(scope, classId, open.ActivityId, new(Guid.NewGuid(), proposed.Revision, true, "Agreed"), Checker);
    }

    private void PostAgreeingLedger()
    {
        _posted.Add(Capital("sub-a", "investor-a", Inception, 1_000_000m));
        _posted.Add(Capital("sub-b", "investor-b", SecondDealing, 200_000m));
        _posted.Add(Income(GainDate, 120_000m));
        _posted.Add(Capital("red-a", "investor-a", RedemptionDate, -110_000m));
    }

    private static LedgerJournalEntryRecord Capital(string fundEvent, string investor, DateOnly date, decimal capital) =>
        capital > 0m
            ? Record(date, fundEvent, "Subscription", investor, (LedgerAccounts.Cash, capital, 0m, null), (LedgerAccounts.InvestorCapitalFor(investor), 0m, capital, null))
            : Record(date, fundEvent, "Redemption", investor, (LedgerAccounts.InvestorCapitalFor(investor), -capital, 0m, null), (LedgerAccounts.Cash, 0m, -capital, null));

    private static LedgerJournalEntryRecord Income(DateOnly date, decimal amount) =>
        amount > 0m
            ? Record(date, null, null, null, (LedgerAccounts.Cash, amount, 0m, null), (LedgerAccounts.RealizedGain, 0m, amount, null))
            : Record(date, null, null, null, (LedgerAccounts.RealizedLoss, -amount, 0m, null), (LedgerAccounts.Cash, 0m, -amount, null));

    private static LedgerJournalEntryRecord Record(DateOnly date, string? fundEvent, string? type, string? investor,
        params (LedgerAccount Account, decimal Debit, decimal Credit, string? Functional)[] lines)
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var entry = new JournalEntry(id, at, "Synthetic journal", lines.Select(line => new LedgerEntry(Guid.NewGuid(), id, at, line.Account,
                line.Debit, line.Credit, "Synthetic journal", currency: line.Functional is null ? null
                    : new LedgerEntryCurrency(line.Functional, line.Functional, line.Debit, line.Credit, 1m))).ToArray(),
            new JournalEntryMetadata(EffectiveDate: date, FundEventId: fundEvent, FundEventType: type, InvestorId: investor));
        return new(entry, Guid.NewGuid(), Guid.NewGuid(), null, null, 1, at);
    }
}
