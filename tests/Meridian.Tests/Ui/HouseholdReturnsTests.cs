using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Contracts;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// Worked examples in synthetic USD. Unless a test says otherwise, two accounts open at 1,000 each on
/// 1 July and One earns 100 by 31 July, so together they return 100 / 2,000 = 5% whatever moves between them.
/// </summary>
public sealed class HouseholdReturnsTests
{
    private static readonly DateOnly July1 = new(2026, 7, 1);
    private static readonly DateOnly July31 = new(2026, 7, 31);

    private readonly FakeHistory _history = new();
    private readonly HouseholdReturns.Account _one = new(Guid.NewGuid(), "One");
    private readonly HouseholdReturns.Account _two = new(Guid.NewGuid(), "Two");

    [Fact]
    public async Task UniqueCompletePairing_WorksForEveryAccountAndRowOrdering()
    {
        var three = new HouseholdReturns.Account(Guid.NewGuid(), "Three");
        Values(_one, (July1, 1_000m), (July31, 600m));
        Values(_two, (July1, 1_000m), (July31, 1_000m));
        Values(three, (July1, 1_000m), (July31, 1_500m));
        Flow(_one, 10, -500m);
        Flow(_two, 10, -500m);
        Flow(three, 11, 500m);
        Flow(_two, 13, 500m);

        // Only Two can fund Three if One is to fund Two. Taking the nearest leg first loses that match.
        HouseholdReturns.Account[] all = [_one, _two, three];
        foreach (var first in all)
            foreach (var second in all.Where(account => account != first))
            {
                var last = all.Single(account => account != first && account != second);
                _history.Flows.Reverse();
                var total = await MeasureAsync(first, second, last);
                total.NetPaidIn.Should().Be(0m);
                total.Figures.Should().HaveCount(2).And.OnlyContain(f => f.Status == "Reported");
                foreach (var figure in total.Figures)
                    figure.Value.Should().BeApproximately(100m / 3_000m, 0.00000001m);
                total.Notes.Should().Contain(note => note.StartsWith("2 internal transfer"));
            }
    }

    [Theory]
    [InlineData(10, 15)]
    [InlineData(15, 10)]
    [InlineData(10, 10)]
    [InlineData(10, 16)]
    public async Task IndependentDepositAndWithdrawal_KeepBothDatedFlows(int deposit, int withdrawal)
    {
        Values(_one, (July1, 1_000m), (July31, 1_600m));
        Values(_two, (July1, 1_000m), (July31, 500m));
        Flow(_one, deposit, 500m, transfer: false);
        Flow(_two, withdrawal, -500m, transfer: false);

        var total = await MeasureAsync(_one, _two);
        total.NetPaidIn.Should().Be(0m);
        var weightedCapital = 2_000m + 500m * (withdrawal - deposit) / 30m;
        TimeWeighted(total).Value.Should().BeApproximately(100m / weightedCapital, 0.00000001m);
        if (deposit != withdrawal)
            TimeWeighted(total).Convention.Should().Be("LinkedModifiedDietz");
        total.Notes.Should().NotContain(note => note.Contains("internal transfer"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoPossibleRecipients_OneOutsideOwner_WithholdsInsteadOfGuessing(bool duplicateOutside)
    {
        var outside = new HouseholdReturns.Account(Guid.NewGuid(), "Another owner");
        Values(_one, (July1, 1_000m), (July31, 600m));
        Values(_two, (July1, 1_000m), (July31, 1_500m));
        Flow(_one, 10, -500m);
        Flow(_two, 10, 500m);
        Flow(outside, 12, 500m);
        if (duplicateOutside)
            Flow(outside, 12, 500m);
        var owner = await new HouseholdReturns(_history, [_one, _two, outside], "USD", null, null)
            .MeasureAsync("Entity", "e", "Owner", [_one, _two], CancellationToken.None);
        AssertReview(owner, "unique complete pairing");
        var reasons = TimeWeighted(owner).Reasons;
        reasons.Should().Contain(text => text.Contains("Possible opposite entries in this period include Two, 2026-07-10"));
        reasons.Should().NotContain(text => text.Contains("Another owner"));
    }

    [Fact]
    public async Task LaterCompetingObservations_KeepTheSamePairingAcrossPeriodBoundaries()
    {
        var x = new HouseholdReturns.Account(Guid.NewGuid(), "X");
        var d = new HouseholdReturns.Account(Guid.NewGuid(), "D");
        var e = new HouseholdReturns.Account(Guid.NewGuid(), "E");
        Values(_one, (July1, 1_000m), (July31, 600m));
        Values(_two, (July1, 1_000m), (July31, 1_500m));
        Flow(_one, 30, -500m);
        Flow(_two, 29, 500m);
        _history.Flows.AddRange([
            new(x.Id, "x.in", July31.AddDays(4), 500m, true),
            new(d.Id, "d.out", July31.AddDays(5), -500m, true),
            new(x.Id, "x.out", July31.AddDays(3), -500m, true),
            new(d.Id, "d.in", July31.AddDays(5), 500m, true),
            new(e.Id, "e.out", July31.AddDays(10), -500m, true),
            new(e.Id, "e.in", July31.AddDays(10), 500m, true)
        ]);
        // E has to receive from D and pay D. That forces One to pay X and Two to receive from X.
        var owner = await new HouseholdReturns(_history, [_one, _two, x, d, e], "USD", July1, July31)
            .MeasureAsync("Entity", "e", "Owner", [_one, _two], CancellationToken.None);
        TimeWeighted(owner).Convention.Should().Be("LinkedModifiedDietz");
        TimeWeighted(owner).Value.Should().BeApproximately(100m / (2_000m + 500m / 30m), 0.00000001m);
    }

    [Fact]
    public async Task OppositeDeposit_IsNotASideOfATransfer()
    {
        Values(_one, (July1, 1_000m), (July31, 600m));
        Values(_two, (July1, 1_000m), (July31, 1_500m));
        Flow(_one, 10, -500m);
        Flow(_two, 11, 500m, transfer: false);
        AssertReview(await MeasureAsync(_one, _two), "no other account");
    }

    [Fact]
    public async Task SameAccountTransactionTwice_IsReviewRequiredEvenWhenNotATransfer()
    {
        Values(_one, (July1, 1_000m), (July31, 1_100m));
        Flow(_one, 10, -500m, transfer: false);
        Flow(_one, 10, 500m, transfer: false);
        AssertReview(await MeasureAsync(_one), "same cash transaction");
    }

    [Fact]
    public async Task CounterpartyOnOpeningDate_IsAlreadyInTheOpeningBalance()
    {
        Values(_one, (July1, 500m), (July31, 600m));
        Values(_two, (July1, 1_000m), (July31, 1_500m));
        Flow(_one, 1, -500m);
        Flow(_two, 2, 500m);
        var total = await MeasureAsync(_one, _two);
        total.NetPaidIn.Should().Be(500m);
        TimeWeighted(total).Value.Should().BeApproximately(100m / (1_500m + 500m * 29m / 30m), 0.00000001m);
    }

    [Fact]
    public async Task DifferentCurrency_CannotCancelSameNominalAmount()
    {
        Values(_one, (July1, 1_000m), (July31, 600m));
        Values(_two, (July1, 1_000m), (July31, 1_500m));
        Flow(_one, 10, -500m);
        _history.Flows.Add(new(_two.Id, "euros", July1.AddDays(10), 500m, true) { Currency = "EUR" });
        AssertReview(await MeasureAsync(_one, _two), "USD denomination");
    }

    [Fact]
    public async Task DifferentBalanceCurrency_WithholdsTheWholeScopeEvenWithoutCashFlows()
    {
        Values(_one, (July1, 1_000m), (July31, 1_100m));
        Values(_two, (July1, 1_000m), (July31, 1_000m));
        _history.Currencies[_two.Id] = "CAD";
        var total = await MeasureAsync(_one, _two);
        total.Figures.Should().BeEmpty();
        total.OpeningValue.Should().BeNull();
        total.MissingHistory.Should().ContainSingle().Which.Should().Contain("Two: balances must be in USD");
    }

    private static void AssertReview(FamilyReturnScopeDto scope, string reason)
    {
        scope.NetPaidIn.Should().BeNull();
        scope.Figures.Should().HaveCount(2).And.OnlyContain(f => f.Status == "ReviewRequired"
            && f.Value == null && f.AnnualizedValue == null && f.CandidateRates.Count == 0 && f.XirrStatus == null);
        foreach (var figure in scope.Figures)
            figure.Reasons.Should().Contain(message => message.Contains(reason));
    }

    [Fact]
    public async Task TransferBetweenAccounts_IsNotMoneyPaidIn()
    {
        Values(_one, (July1, 1_000m), (July31, 600m));
        Values(_two, (July1, 1_000m), (July31, 1_500m));
        Flow(_one, 10, -500m);
        Flow(_two, 12, 500m);

        var total = await MeasureAsync(_one, _two);

        (total.PeriodStart, total.PeriodEnd).Should().Be((July1, July31));
        (total.OpeningValue, total.NetPaidIn, total.ClosingValue).Should().Be((2_000m, 0m, 2_100m));
        var figure = TimeWeighted(total);
        (figure.Convention, figure.Status, figure.Value).Should().Be(("TimeWeighted", "Reported", 0.05m));

        // The same money left One, so on its own that account had a withdrawal.
        var one = await MeasureAsync(_one);
        one.NetPaidIn.Should().Be(-500m);
        // 100 gained on 1,000 held for 9 days and 500 for the other 21: 100 / (1,000 - 500 x 21 / 30).
        TimeWeighted(one).Value.Should().BeApproximately(100m / 650m, 0.0001m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DenseHistoricalActivity_CannotBlockAConfirmedPairOrClearUnconfirmedEvidence(bool unconfirmed)
    {
        Values(_one, (July1, 1_000m), (July31, 1_000m));
        Values(_two, (July1, 1_000m), (July31, 1_100m));
        var current = July1.AddDays(10);
        for (int i = 0; i < 300; i++)
        {
            _history.Flows.Add(new(_one.Id, $"old-{i}", current.AddDays(-1_000), -100m, true));
            _history.Flows.Add(new(_two.Id, $"old-{i}", current.AddDays(-999), 100m, true));
        }
        _history.Flows.Add(new(_one.Id, "current", current, -100m, true));
        _history.Flows.Add(new(_two.Id, "current", current.AddDays(1), 100m, true) { TransferUnconfirmed = unconfirmed });

        var total = await MeasureAsync(_one, _two);
        if (unconfirmed)
        {
            AssertReview(total, "requires confirmed activity");
            return;
        }

        total.NetPaidIn.Should().Be(0m);
        TimeWeighted(total).Value.Should().Be(0.05m);
        total.Notes.Should().Contain(note => note.StartsWith("1 internal transfer"));
    }

    [Fact]
    public async Task TransferInTransitOnABalanceDate_IsNotALoss()
    {
        var july11 = new DateOnly(2026, 7, 11);
        Values(_one, (July1, 1_000m), (july11, 500m), (July31, 600m));
        Values(_two, (July1, 1_000m), (july11, 1_000m), (July31, 1_500m));
        Flow(_one, 10, -500m);
        Flow(_two, 12, 500m);

        var total = await MeasureAsync(_one, _two);

        total.NetPaidIn.Should().Be(0m);
        // No gain to 11 July, then 100 on 1,500 plus 500 held for 19 of 20 days.
        TimeWeighted(total).Value.Should().BeApproximately(100m / 1_975m, 0.0001m);
    }

    [Fact]
    public async Task OneSidedTransfer_WithholdsTheGroupAndNamesIt()
    {
        Values(_one, (July1, 1_000m), (July31, 600m));
        Values(_two, (July1, 1_000m), (July31, 1_500m));
        Flow(_one, 10, -500m);

        var total = await MeasureAsync(_one, _two);

        total.Figures.Should().HaveCount(2).And.OnlyContain(row => row.Status == "ReviewRequired" && row.Value == null);
        TimeWeighted(total).Reasons.Should().Contain(reason => reason.StartsWith("One moved 500.00 USD out by transfer on 2026-07-10"));
        TimeWeighted(await MeasureAsync(_one)).Status.Should().Be("Reported", "money that left the account left it, wherever it went");
    }

    [Theory]
    [InlineData(17, 500, true)]
    [InlineData(12, 499, true)]
    [InlineData(15, 500, false)]
    public async Task TransferSides_MatchOnlyOnAmountAndCloseDates(int day, int amount, bool withheld)
    {
        Values(_one, (July1, 1_000m), (July31, 600m));
        Values(_two, (July1, 1_000m), (July31, 1_500m));
        Flow(_one, 10, -500m);
        Flow(_two, day, amount);

        (TimeWeighted(await MeasureAsync(_one, _two)).Value is null).Should().Be(withheld);
    }

    [Fact]
    public async Task TransferToAnAccountOutsideTheGroup_IsMoneyTakenOut()
    {
        var outside = new HouseholdReturns.Account(Guid.NewGuid(), "Other owner");
        Values(_one, (July1, 1_000m), (July31, 600m));
        Values(_two, (July1, 1_000m), (July31, 1_000m));
        Flow(_one, 10, -500m);
        Flow(outside, 11, 500m);

        var owner = await new HouseholdReturns(_history, [_one, _two, outside], "USD", null, null)
            .MeasureAsync("Entity", "e", "Owner", [_one, _two], CancellationToken.None);

        owner.NetPaidIn.Should().Be(-500m);
        TimeWeighted(owner).Status.Should().Be("Reported");
    }

    [Fact]
    public async Task DepositsAndWithdrawals_NeedNoOtherSide()
    {
        Values(_one, (July1, 1_000m), (July31, 1_600m));
        Values(_two, (July1, 1_000m), (July31, 1_000m));
        Flow(_one, 16, 500m, transfer: false);

        var total = await MeasureAsync(_one, _two);

        total.NetPaidIn.Should().Be(500m);
        TimeWeighted(total).Value.Should().BeApproximately(100m / 2_250m, 0.0001m);
    }

    [Fact]
    public async Task MissingHistory_ShortensThePeriodAndSaysWhich()
    {
        var july15 = new DateOnly(2026, 7, 15);
        Values(_one, (July1, 1_000m), (new(2026, 7, 8), 1_010m), (july15, 1_020m), (new(2026, 7, 22), 1_030m), (July31, 1_050m));
        Values(_two, (new(2026, 7, 8), 900m), (july15, 980m), (new(2026, 7, 22), 1_000m), (July31, 1_050m));
        _history.ConfirmedFrom[_two.Id] = july15;

        var total = await MeasureAsync(_one, _two);

        (total.PeriodStart, total.PeriodEnd).Should().Be((july15, July31));
        TimeWeighted(total).Value.Should().Be(0.05m);
        total.Notes.Should().Contain("The accounts first share a balance on 2026-07-08; Two starts 2026-07-08.")
            .And.Contain("Starts 2026-07-15. Before that:")
            .And.Contain("Two, 2026-07-08 to 2026-07-31: Cash activity is not confirmed.");
        (await MeasureAsync(_one)).PeriodStart.Should().Be(July1, "another account's gap does not shorten this one");
    }

    [Fact]
    public async Task UnconfirmedLatestDay_EndsThePeriodEarlier()
    {
        var july30 = new DateOnly(2026, 7, 30);
        Values(_one, (July1, 1_000m), (july30, 1_100m), (July31, 1_200m));
        _history.ConfirmedTo[_one.Id] = july30;

        var one = await MeasureAsync(_one);

        (one.PeriodEnd, TimeWeighted(one).Value).Should().Be((july30, 0.1m));
        one.Notes.Should().Contain(note => note.StartsWith("Ends 2026-07-30"));
    }

    [Fact]
    public async Task AccountThatCannotBeMeasured_WithholdsTheGroupInsteadOfLeavingItOut()
    {
        Values(_one, (July1, 1_000m), (July31, 1_100m));
        (await MeasureAsync(_one, _two)).Should().BeEquivalentTo(new
        {
            PeriodStart = (DateOnly?)null,
            Figures = Array.Empty<PerformanceReturnFigureDto>(),
            MissingHistory = new[] { "Two: no recorded balance with a securities value." }
        });

        Values(_two, (July31, 1_000m));
        (await MeasureAsync(_one, _two)).MissingHistory.Should().ContainSingle().Which.Should().Contain("only one recorded balance");

        Values(_two, (new(2026, 7, 2), 1_000m), (July31, 1_000m));
        (await MeasureAsync(_one, _two)).MissingHistory.Should().HaveCount(2).And.OnlyContain(text => text.Contains("fewer than two dates are shared"));

        Values(_two, (July1, 1_000m), (July31, 1_000m));
        _history.ConfirmedFrom[_two.Id] = DateOnly.MaxValue;
        var blocked = await MeasureAsync(_one, _two);
        blocked.Figures.Should().BeEmpty();
        blocked.MissingHistory.Should().Equal("Two, 2026-07-01 to 2026-07-31: Cash activity is not confirmed.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialJournalIdentity_NeverFallsBackToABrokerPair(bool emptyJournal)
    {
        Values(_one, (July1, 1_000m), (July31, 500m));
        Values(_two, (July1, 1_000m), (July31, 1_500m));
        _history.Flows.Add(new(_one.Id, "a", July1.AddDays(1), -500m, true)
        {
            TransferJournal = emptyJournal ? Guid.Empty : null,
            EconomicId = "a",
            OtherEconomicId = "different",
            Counterparty = Guid.NewGuid()
        });
        Flow(_two, 2, 500m);
        var total = await MeasureAsync(_one, _two);
        AssertReview(total, "unique complete pairing");
        total.TransferReview.Should().Contain(r => r.Reason == "Ambiguous");
    }

    [Fact]
    public async Task PostedTransfer_RequiresReciprocalRevisionsAndKeepsExternalCash()
    {
        var third = new HouseholdReturns.Account(Guid.NewGuid(), "Other owner");
        Values(_one, (July1, 1000), (July31, 500));
        Values(_two, (July1, 1000), (July31, 1500));
        Values(third, (July1, 1000), (July31, 1500));
        var journal = Guid.NewGuid();
        var date = July1.AddDays(10);
        _history.Flows.Add(new(_one.Id, "out", date, -500, true)
        {
            Counterparty = third.Id,
            TransferJournal = journal,
            EconomicId = "a",
            Revision = "1",
            OtherEconomicId = "b",
            OtherRevision = "1"
        });
        _history.Flows.Add(new(_two.Id, "deposit", date, 500, false));
        _history.Flows.Add(new(third.Id, "in", date, 500, true)
        {
            Counterparty = _one.Id,
            TransferJournal = journal,
            EconomicId = "b",
            Revision = "1",
            OtherEconomicId = "a",
            OtherRevision = "1"
        });
        var group = new HouseholdReturns(_history, [_one, _two, third], "USD", July1, July31);
        var owner = await group.MeasureAsync("Entity", "owner", "Owner", [_one, _two], CancellationToken.None);
        owner.NetPaidIn.Should().Be(0);
        TimeWeighted(owner).Status.Should().Be("Reported");
        var total = await MeasureAsync(_one, _two, third);
        total.NetPaidIn.Should().Be(500);
        TimeWeighted(total).Value.Should().Be(0);
        _history.Flows[2] = _history.Flows[2] with { Revision = "2" };
        (await MeasureAsync(_one, _two, third)).Figures.Should().OnlyContain(f => f.Status == "ReviewRequired" && f.Value == null);
    }

    [Fact]
    public async Task ExplicitWindow_DoesNotSubstituteAShorterPeriod()
    {
        Values(_one, (July1, 1000), (July1.AddDays(10), 1100), (July31, 1200));
        _history.ConfirmedFrom[_one.Id] = July1.AddDays(10);
        var group = new HouseholdReturns(_history, [_one], "USD", July1, July31);
        var result = await group.MeasureAsync("Account", "one", "One", [_one], CancellationToken.None);
        result.Figures.Should().BeEmpty();
        result.MissingHistory.Should().ContainSingle().Which.Should().Contain("2026-07-01");
    }

    [Fact]
    public async Task MissingExplicitEndpointNamesDateAndFullWindowHasNoTruncationWarning()
    {
        Values(_one, (July1, 1000));
        var group = new HouseholdReturns(_history, [_one], "USD", July1, July31);
        var result = await group.MeasureAsync("Account", "one", "One", [_one], CancellationToken.None);
        result.MissingHistory.Should().ContainSingle().Which.Should().Contain("2026-07-31");
        Values(_one, (July1, 1000), (July31, 1100));
        (await MeasureAsync(_one)).Notes.Should().NotContain(n => n.StartsWith("Ends "));
    }

    private void Values(HouseholdReturns.Account account, params (DateOnly, decimal)[] values)
        => _history.Valuations[account.Id] = [.. values.Select(static row => new AccountValuation(row.Item1, row.Item2))];

    private void Flow(HouseholdReturns.Account account, int julyDay, decimal amount, bool transfer = true)
        => _history.Flows.Add(new(account.Id, $"{account.Name}-{julyDay}", new(2026, 7, julyDay), amount, transfer));

    private Task<FamilyReturnScopeDto> MeasureAsync(params HouseholdReturns.Account[] accounts)
        => new HouseholdReturns(_history, [_one, _two, .. accounts], "USD", null, null)
            .MeasureAsync("Total", "t", "Total", accounts, CancellationToken.None);

    private static PerformanceReturnFigureDto TimeWeighted(FamilyReturnScopeDto scope)
        => scope.Figures.Should().ContainSingle(figure => figure.Convention != "MoneyWeighted").Subject;

    internal sealed class FakeHistory : IAccountReturnHistorySource
    {
        public Dictionary<Guid, AccountValuation[]> Valuations { get; } = [];
        public List<AccountCapitalFlow> Flows { get; } = [];
        public Dictionary<Guid, string> Currencies { get; } = [];
        public Dictionary<Guid, DateOnly> ConfirmedFrom { get; } = [];
        public Dictionary<Guid, DateOnly> ConfirmedTo { get; } = [];

        public Task<IReadOnlyList<DateOnly>> ReadValuationDatesAsync(Guid id, DateOnly? from, DateOnly? to, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DateOnly>>([.. Valuations.GetValueOrDefault(id, [])
                .Select(static row => row.Date).Where(date => (from is null || date >= from) && (to is null || date <= to))]);

        public Task<AccountReturnHistory> ReadReturnHistoryAsync(Guid id, DateOnly from, DateOnly to, CancellationToken ct)
            => Task.FromResult(from < ConfirmedFrom.GetValueOrDefault(id) || to > ConfirmedTo.GetValueOrDefault(id, DateOnly.MaxValue)
                ? new AccountReturnHistory([], [], ["Cash activity is not confirmed."], [])
                : new AccountReturnHistory([.. Valuations[id].Where(row => row.Date >= from && row.Date <= to)],
                    [.. Flows.Where(row => row.AccountId == id && row.Date >= from && row.Date <= to)], [], [])
                { Currency = Currencies.GetValueOrDefault(id) });

        public Task<IReadOnlyList<AccountCapitalFlow>> ReadCapitalFlowsAsync(Guid id, DateOnly from, DateOnly to, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<AccountCapitalFlow>>([.. Flows.Where(row => row.AccountId == id && row.Date >= from && row.Date <= to)]);
    }
}
