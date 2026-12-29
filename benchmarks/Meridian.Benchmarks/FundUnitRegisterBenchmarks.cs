using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.Benchmarks;

/// <summary>
/// One share class's retained unit register (<see cref="FundUnitRegisterState"/>): monthly dealings,
/// quarterly distributions to every holder of record and one retained statement per quarter.
/// <see cref="View"/> is what a register read, a class list and the response to every register
/// command compute; <see cref="Statement"/> is one statement for the last year.
/// </summary>
[MemoryDiagnoser]
public class FundUnitRegisterBenchmarks
{
    private FundUnitRegisterState _state = null!;
    private FundUnitRegisterStatementInput _lastYear = null!;

    /// <summary>Investors, monthly dealings and orders per dealing after the first.</summary>
    [Params("100x24x20", "250x60x40")]
    public string Size = "";

    [GlobalSetup]
    public void Setup()
    {
        var size = Size.Split('x').Select(int.Parse).ToArray();
        _state = FundUnitRegisterState.Fold(FundUnitRegisterWorkload.Create(size[0], size[1], size[2]));
        _lastYear = FundUnitRegisterWorkload.Period(size[1] - 13, size[1] - 1);

        // Guard the workload: a review or a blocked statement would measure a different path.
        var view = View();
        if (view.Activities.Any(static item => item.Status != FundUnitActivityStatus.Approved || item.Review is not null)
            || view.Statements.Count != (size[1] - 1) / 3 || view.Statements.Any(static item => item.MatchesCurrentRegister != true)
            || Statement().Status != FundInvestorUnitStatementStatus.Complete)
            throw new InvalidOperationException("The register workload must be consistent, with every retained statement reproducible.");
    }

    [Benchmark]
    public FundUnitRegisterView View() => _state.View(DateOnly.MaxValue);

    [Benchmark]
    public FundInvestorUnitStatement Statement() => _state.BuildStatement(_lastYear).Statement;
}

/// <summary>Seed-42 synthetic register history. Every figure comes from Meridian's own strike and allocation.</summary>
public static class FundUnitRegisterWorkload
{
    private static readonly PrivateCapitalScopeDto Scope = new("tenant", "company", "entity", "fund",
        Guid.Parse("99b9fbe5-bd7f-4b36-875d-6d556b81723f"), "USD");
    private static readonly DateOnly Inception = new(2016, 1, 31);
    private const string ShareClass = "class-a";

    public static FundUnitRegisterStatementInput Period(int firstMonth, int lastMonth) => new(MonthEnd(firstMonth), MonthEnd(lastMonth));

    public static IReadOnlyList<FundUnitRegisterEvent> Create(int investors, int dealings, int ordersPerDealing)
    {
        var random = new Random(42);
        var events = new List<FundUnitRegisterEvent>();
        void Add(FundUnitRegisterEventKind kind, Func<FundUnitRegisterEvent, FundUnitRegisterEvent> fill)
        {
            var id = new byte[16];
            random.NextBytes(id);
            events.Add(fill(new(events.Count + 1, new Guid(id), "digest", kind, Scope, ShareClass, "maker",
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(events.Count), "synthetic")));
        }
        void Approve()
        {
            var proposal = events[^1].CommandId;
            Add(FundUnitRegisterEventKind.ActivityApproved, item => item with { ActivityId = proposal });
        }

        Add(FundUnitRegisterEventKind.Opened, static item => item with { Terms = new("Class A", 10m, Inception) });
        var netAssets = 0m;
        var held = new Dictionary<string, decimal>(StringComparer.Ordinal);
        for (var month = 0; month < dealings; month++)
        {
            var date = MonthEnd(month);
            var orders = Enumerable.Range(0, month == 0 ? investors : ordersPerDealing).Select(index =>
            {
                var investor = $"investor-{(month == 0 ? index : random.Next(investors)):D5}";
                var id = $"order-{month:D4}-{index:D4}";
                // Whole units well below the holding, so repeated redemptions in one dealing stay possible.
                if (month > 0 && random.Next(10) < 3 && Math.Floor(held.GetValueOrDefault(investor) / 100m) is > 0m and var units)
                    return new FundUnitRegisterOrder(id, investor, FundDealingOrderKind.Redemption, null, units);
                var confirmed = month == 0 || random.Next(20) > 0;
                return new FundUnitRegisterOrder(id, investor, FundDealingOrderKind.Subscription, random.Next(10_000, 500_000), null,
                    confirmed ? FundSubscriptionCashStatus.Confirmed : FundSubscriptionCashStatus.NotConfirmed, confirmed ? "receipt-" + id : null);
            }).ToArray();
            var valued = Math.Round(netAssets * (1m + random.Next(-200, 300) / 10_000m), 2);
            var dealing = new FundUnitRegisterDealingInput(date, date,
                [new("net-investments", FundValuationLineKind.Asset, valued, "synthetic")], orders, "synthetic");
            var strike = FundUnitRegisterState.Fold(events).Strike(dealing);
            Add(FundUnitRegisterEventKind.DealingProposed, item => item with { Dealing = new(dealing, strike) });
            Approve();
            netAssets = strike.NetAssetsAfter!.Value;
            held = strike.Positions.ToDictionary(static row => row.InvestorId, static row => row.UnitsAfter, StringComparer.Ordinal);

            if (month == 0 || month % 3 != 0)
                continue;
            var declared = Math.Round(netAssets * 0.01m, 2);
            var distribution = new FundUnitRegisterDistributionInput($"dist-{month:D4}", date, date.AddDays(7), declared, netAssets, "synthetic");
            var allocation = FundUnitRegisterState.Fold(events).Allocate(distribution);
            Add(FundUnitRegisterEventKind.DistributionProposed, item => item with { Distribution = new(distribution, allocation) });
            Approve();
            netAssets -= declared;
        }

        var final = FundUnitRegisterState.Fold(events);
        for (var month = 3; month < dealings; month += 3)
        {
            var input = Period(month - 3, month);
            var (statement, opening, closing) = final.BuildStatement(input);
            Add(FundUnitRegisterEventKind.StatementRetained, item => item with { Statement = new(item.CommandId, input, opening, closing, statement) });
        }
        return events;
    }

    private static DateOnly MonthEnd(int month) => new DateOnly(Inception.Year, 1, 1).AddMonths(month + 1).AddDays(-1);
}
