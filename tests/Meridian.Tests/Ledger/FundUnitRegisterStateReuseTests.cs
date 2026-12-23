using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// The register normalizes its movements once and reuses them for every reviewed activity and
/// rebuilt statement. These tests hold that to the rule it replaced: each strike and allocation
/// is compared with one priced from movements normalized for it alone.
/// </summary>
public sealed class FundUnitRegisterStateReuseTests
{
    private static readonly PrivateCapitalScopeDto Scope = new("tenant", "company", "entity", "fund", Guid.Parse("99b9fbe5-bd7f-4b36-875d-6d556b81723f"), "USD");
    private static readonly DateOnly Inception = new(2025, 1, 31);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void EveryReview_MatchesTheActivityPricedOnItsOwn_BeforeAndAfterCorrections(int seed)
    {
        var history = new History(seed);
        history.Build(investors: 6, dealings: 9);
        AssertReviews(history);

        var random = new Random(seed);
        var needingReview = 0;
        for (var round = 0; round < 4; round++)
        {
            // Revaluing an early dealing changes the units it issued, so later activities need review.
            var dealings = InEffect(history.State).Where(static item => item.Dealing is not null).ToArray();
            var target = dealings[random.Next(dealings.Length / 2)];
            var input = target.Dealing!.Input;
            var valuation = Math.Round(input.Valuation[0].Amount!.Value * 0.9m, 2);
            history.Deal(input with { CorrectsActivityId = target.ActivityId, Valuation = [input.Valuation[0] with { Amount = valuation }] });
            needingReview += AssertReviews(history);
        }
        needingReview.Should().BePositive("a corrected price must be seen by the activity after it");
    }

    [Fact]
    public void Strike_LeavingOutAnEarlierDealing_DoesNotUseTheUnitsThatDealingIssued()
    {
        var history = new History(7);
        history.Build(investors: 4, dealings: 4);
        // One state, read first: the whole register's movements are already held when it strikes.
        var state = history.State;
        state.Movements();
        var second = InEffect(state).First(static item => item.EffectiveDate > Inception && item.Dealing is not null);
        var last = InEffect(state).Last(static item => item.Dealing is not null);

        var input = last.Dealing!.Input with { CorrectsActivityId = second.ActivityId };
        var strike = state.Strike(input);

        strike.Should().BeEquivalentTo(ExpectedStrike(state, input), static options => options.WithStrictOrdering());
        strike.UnitsBefore.Should().NotBe(last.Dealing.Strike.UnitsBefore);
    }

    [Fact]
    public void Strike_WhenLaterHistoryContradictsItself_StillPricesTheEarlierDealing()
    {
        // The only subscription is withdrawn although its units were redeemed later. The service
        // refuses this, but a strike dated before the contradiction never depended on it.
        var history = new History(8);
        history.Deal(Dealing(Inception, 0m, Subscribe("s1", "a", 1_000m)));
        history.Deal(Dealing(Inception.AddMonths(1), 1_000m, Redeem("r1", "a", 40m)));
        var first = InEffect(history.State).First();
        history.Withdraw(first.ActivityId);

        var state = history.State;
        FluentActions.Invoking(state.Movements).Should().Throw<ArgumentException>().WithMessage("*redeems more units than held*");
        state.Strike(Dealing(Inception.AddDays(5), 0m, Subscribe("s2", "b", 500m))).UnitsAfter.Should().Be(50m);
    }

    [Fact]
    public void Statement_ChecksEachDistributionAgainstTheHoldersAtItsOwnRecordDate()
    {
        FundUnitMovement[] movements =
        [
            new("m1", "a", new(2026, 1, 10), FundDealingOrderKind.Subscription, 10m, 1_000m, 100m),
            new("m2", "b", new(2026, 3, 10), FundDealingOrderKind.Subscription, 10m, 1_000m, 100m),
            new("m3", "a", new(2026, 5, 10), FundDealingOrderKind.Redemption, 10m, 1_000m, 100m),
        ];
        FundInvestorUnitStatement Build(params FundInvestorDistributionEntitlement[] distributions) => FundInvestorUnitStatementBuilder.Build(
            new("fund", "class-a", "USD", new(2026, 1, 1), new(2026, 6, 30), null, 10m, movements, distributions));

        // a and b are holders on different dates; a shared record date must not carry over to another.
        var statement = Build(new("d1", "a", new(2026, 2, 1), 5m), new("d2", "b", new(2026, 4, 1), 7m), new("d2", "a", new(2026, 4, 1), 6m), new("d3", "b", new(2026, 6, 1), 9m));
        statement.Lines.Select(static line => (line.InvestorId, line.Distributions)).Should().Equal(("a", 11m), ("b", 16m));

        FluentActions.Invoking(() => Build(new("d1", "a", new(2026, 2, 1), 5m), new("d1", "b", new(2026, 2, 1), 5m)))
            .Should().Throw<ArgumentException>().WithMessage("Investor 'b' held no units at the record date of 'd1'*");
        FluentActions.Invoking(() => Build(new("d2", "a", new(2026, 4, 1), 5m), new("d3", "a", new(2026, 6, 1), 5m)))
            .Should().Throw<ArgumentException>().WithMessage("Investor 'a' held no units at the record date of 'd3'*");
    }

    [Fact]
    public void Normalize_ReusesOnlyItsOwnResultForTheSameCurrency()
    {
        var source = new List<FundUnitMovement> { new("m1", "a", Inception, FundDealingOrderKind.Subscription, 10m, 10.05m, 1.005m) };
        var normalized = FundUnitMovementRegister.Normalize(source, "USD");

        FundUnitMovementRegister.Normalize(normalized, "USD").Should().BeSameAs(normalized);
        normalized.Should().NotBeAssignableTo<FundUnitMovement[]>("a caller must not be able to change movements that are not checked again");
        // Yen has no cents, so the same movements are refused rather than reused.
        FluentActions.Invoking(() => FundUnitMovementRegister.Normalize(normalized, "JPY")).Should().Throw<ArgumentException>().WithMessage("*more cash precision*");
        source.Clear();
        normalized.Should().ContainSingle("the list is a copy of what was checked");
    }

    [Fact]
    public void Statement_AllocationPerEntitlement_DoesNotGrowWithTheRegister()
    {
        const int investors = 400;
        var movements = Enumerable.Range(0, investors).Select(static index => new FundUnitMovement($"m{index:D4}", $"investor-{index:D4}",
            new(2026, 1, 10), FundDealingOrderKind.Subscription, 10m, 1_000m, 100m)).ToArray();
        long Allocated(int entitlements)
        {
            var distributions = Enumerable.Range(0, entitlements).Select(static index =>
                new FundInvestorDistributionEntitlement("d1", $"investor-{index:D4}", new(2026, 3, 31), 1m)).ToArray();
            var request = new FundInvestorUnitStatementRequest("fund", "class-a", "USD", new(2026, 1, 31), new(2026, 6, 30), 10m, 10m, movements, distributions);
            FundInvestorUnitStatementBuilder.Build(request);
            var before = GC.GetAllocatedBytesForCurrentThread();
            FundInvestorUnitStatementBuilder.Build(request);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        // Rebuilding the 400 holders for every entitlement would cost over 20 KB each.
        ((Allocated(investors) - Allocated(1)) / (investors - 1)).Should().BeLessThan(4_096);
    }

    private static int AssertReviews(History history)
    {
        var state = history.State;
        var needingReview = 0;
        // View holds the movements before it reviews; a fresh fold reviews without them.
        var activities = state.View(DateOnly.MaxValue).Activities;
        activities.Select(static item => item.Review).Should().Equal(history.State.Reviewed().Select(static item => item.Review));
        foreach (var item in activities.Where(static item => item.Status == FundUnitActivityStatus.Approved))
        {
            if (item.Dealing is { } dealing)
            {
                var input = dealing.Input with { CorrectsActivityId = item.ActivityId };
                var expected = ExpectedStrike(state, input);
                state.Strike(input).Should().BeEquivalentTo(expected, static options => options.WithStrictOrdering());
                var same = expected.Status == FundDealingStrikeStatus.Struck && expected.NavPerUnit == dealing.Strike.NavPerUnit
                    && expected.Orders.SequenceEqual(dealing.Strike.Orders);
                (item.Review is null).Should().Be(same);
            }
            else if (item.Distribution is { } distribution)
            {
                var input = distribution.Input with { CorrectsActivityId = item.ActivityId };
                var expected = FundUnitDistributionCalculator.Allocate(new(Scope.FundProfileId, "class-a", input.DistributionId, "USD", input.RecordDate,
                    input.PaymentDate, input.DeclaredAmount, DealtMovements(InEffect(state)), input.NetAssetsAtRecordDate,
                    InEffect(state).Where(other => other.Distribution is not null && other.ActivityId != item.ActivityId)
                        .Select(static other => other.Distribution!.Input.DistributionId).ToArray()));
                state.Allocate(input).Should().BeEquivalentTo(expected, static options => options.WithStrictOrdering());
            }
            needingReview += item.Review is null ? 0 : 1;
        }
        return needingReview;
    }

    // The pricing rule stated on its own: only units dealt before the date, normalized from scratch.
    private static FundDealingStrikeResult ExpectedStrike(FundUnitRegisterState state, FundUnitRegisterDealingInput input)
    {
        var others = InEffect(state).Where(item => item.Dealing is not null && item.ActivityId != input.CorrectsActivityId).ToArray();
        var before = FundUnitMovementRegister.Normalize(DealtMovements(others.Where(item => item.EffectiveDate < input.DealingDate)), "USD");
        var held = before.GroupBy(static movement => movement.InvestorId, StringComparer.Ordinal).OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group => new FundUnitHolding(group.Key, group.Sum(static movement =>
                movement.Kind == FundDealingOrderKind.Subscription ? movement.Units : -movement.Units)))
            .Where(static holding => holding.Units > 0m).ToArray();
        return FundDealingStrikeCalculator.Strike(new(Scope.FundProfileId, "class-a", "USD", input.DealingDate, input.ValuationDate, 10m,
            input.Valuation, held, input.Orders.Select(static order => new FundDealingOrder(order.OrderId, order.InvestorId, order.Kind,
                order.CashAmount, order.Units, order.CashStatus)).ToArray(),
            DealtMovements(others).Select(static movement => movement.MovementId).ToArray()));
    }

    private static FundUnitActivity[] InEffect(FundUnitRegisterState state) => state.Reviewed()
        .Where(static item => item.Status == FundUnitActivityStatus.Approved && (item.Dealing is not null || item.Distribution is not null))
        .OrderBy(static item => item.EffectiveDate).ToArray();

    private static FundUnitMovement[] DealtMovements(IEnumerable<FundUnitActivity> activities) => activities.Where(static item => item.Dealing is not null)
        .SelectMany(static item => item.Dealing!.Strike.Orders.Where(static order => order.Outcome == FundDealingOrderOutcome.Dealt)
            .Select(order => new FundUnitMovement(order.OrderId, order.InvestorId, item.EffectiveDate, order.Kind, item.Dealing.Strike.NavPerUnit!.Value,
                order.CashAmount, order.Kind == FundDealingOrderKind.Subscription ? order.UnitsIssued : order.UnitsCancelled))).ToArray();

    private static FundUnitRegisterDealingInput Dealing(DateOnly date, decimal netAssets, params FundUnitRegisterOrder[] orders) =>
        new(date, date, [new("investments", FundValuationLineKind.Asset, netAssets, "synthetic")], orders, "synthetic");

    private static FundUnitRegisterOrder Subscribe(string id, string investor, decimal cash) =>
        new(id, investor, FundDealingOrderKind.Subscription, cash, null, FundSubscriptionCashStatus.Confirmed, "receipt-" + id);

    private static FundUnitRegisterOrder Redeem(string id, string investor, decimal units) =>
        new(id, investor, FundDealingOrderKind.Redemption, null, units);

    private sealed class History
    {
        private readonly List<FundUnitRegisterEvent> _events = [];
        private readonly Random _random;

        public History(int seed)
        {
            _random = new Random(seed);
            Add(FundUnitRegisterEventKind.Opened, static item => item with { Terms = new("Class A", 10m, Inception) });
        }

        public FundUnitRegisterState State => FundUnitRegisterState.Fold(_events);

        /// <summary>Monthly dealings, a distribution every third month and one retained statement.</summary>
        public void Build(int investors, int dealings)
        {
            var netAssets = 0m;
            for (var month = 0; month < dealings; month++)
            {
                var date = Inception.AddMonths(month);
                var orders = Enumerable.Range(0, month == 0 ? investors : 3).Select(index =>
                    month > 0 && index == 0 ? Redeem($"o{month}-{index}", $"investor-{_random.Next(investors)}", 5m)
                        : Subscribe($"o{month}-{index}", $"investor-{(month == 0 ? index : _random.Next(investors))}", _random.Next(1_000, 9_000))).ToArray();
                var strike = Deal(Dealing(date, Math.Round(netAssets * (1m + _random.Next(-100, 200) / 10_000m), 2), orders));
                netAssets = strike.NetAssetsAfter!.Value;
                if (month % 3 != 2)
                    continue;
                var declared = Math.Round(netAssets * 0.01m, 2);
                var input = new FundUnitRegisterDistributionInput($"d{month}", date, date.AddDays(7), declared, netAssets, "synthetic");
                var allocation = State.Allocate(input);
                Add(FundUnitRegisterEventKind.DistributionProposed, item => item with { Distribution = new(input, allocation) });
                Approve();
                netAssets -= declared;
            }
            var period = new FundUnitRegisterStatementInput(Inception, Inception.AddMonths(dealings - 1));
            var (statement, opening, closing) = State.BuildStatement(period);
            Add(FundUnitRegisterEventKind.StatementRetained, item => item with { Statement = new(item.CommandId, period, opening, closing, statement) });
        }

        public FundDealingStrikeResult Deal(FundUnitRegisterDealingInput input)
        {
            var strike = State.Strike(input);
            strike.Status.Should().Be(FundDealingStrikeStatus.Struck);
            Add(FundUnitRegisterEventKind.DealingProposed, item => item with { Dealing = new(input, strike) });
            Approve();
            return strike;
        }

        public void Withdraw(Guid activityId)
        {
            Add(FundUnitRegisterEventKind.WithdrawalProposed, item => item with { ActivityId = activityId });
            Approve();
        }

        private void Approve()
        {
            var proposal = _events[^1].CommandId;
            Add(FundUnitRegisterEventKind.ActivityApproved, item => item with { ActivityId = proposal });
        }

        private void Add(FundUnitRegisterEventKind kind, Func<FundUnitRegisterEvent, FundUnitRegisterEvent> fill)
        {
            var id = new byte[16];
            _random.NextBytes(id);
            _events.Add(fill(new(_events.Count + 1, new Guid(id), "digest", kind, Scope, "class-a", "maker",
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(_events.Count), "synthetic")));
        }
    }
}
