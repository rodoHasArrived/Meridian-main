using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.FixedIncome;
using Meridian.Instruments.FixedIncome.Verification;
using Meridian.Optimization;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.FixedIncome;

[Trait("Category", "Unit")]
public sealed class AssetLiabilityScenarioMatchingTests
{
    private static readonly Guid A = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid B = new("00000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset Cutoff = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Half = Start.AddMonths(6);
    private static readonly DateOnly End = Start.AddYears(1);

    private static AssetLiabilityScenarioMatchingService Service(bool verify = true, bool zero = false)
    {
        var query = Substitute.For<ISecurityMasterQueryService>();
        foreach (var id in new[] { A, B })
        {
            var terms = JsonSerializer.SerializeToElement(new
            {
                assetClassTermsVersion = 2,
                issueDate = "2026-01-01",
                maturity = "2027-01-01",
                couponType = zero ? "ZeroCoupon" : "Fixed",
                couponRate = zero ? (decimal?)null : 10m,
                dayCount = "30/360",
                par = 100m,
                paymentFrequency = zero ? "AtMaturity" : "SemiAnnual",
                isCallable = false,
                scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent", couponCashBasis = "Level" }
            });
            query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(
                new SecurityDetailDto(id, "Bond", SecurityStatusDto.Active, "Synthetic", "USD",
                    JsonSerializer.SerializeToElement(new { }), terms, [], [], 1, Cutoff, null));
        }
        var analytics = new BondAnalyticsService(query, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]),
            scheduleCheck: verify ? new QlNetBondScheduleCheck() : null);
        return new(analytics, OptimizationEngine.CreateDefault());
    }

    private static AlmMatchingScenario Path(string id, Guid haircut, decimal early = 9.5m, decimal late = 199.5m) =>
        new(id, new(id, "Synthetic liabilities", "v1", "fixture", ["Final benefit is the supplied scenario estimate."],
            [new("first", Half, "USD", early, AlmLiabilityBasis.Contractual, "benefit"),
             new("last", End, "USD", late, AlmLiabilityBasis.Projected, "benefit")]),
            ReceiptHaircuts: new Dictionary<Guid, decimal> { [haircut] = .1m });

    private static AlmScenarioMatchingRequest Study() => new(new(Cutoff, Start, Cutoff),
        new("USD", 0, "fixture"), [new(A, 90, 100), new(B, 90, 100)], [Path("loss-a", A), Path("loss-b", B)]);

    [Fact]
    public void Bond_workflow_registers_scenario_matching()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IBondAnalyticsService>());
        services.AddBondWorkflowServices();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<AssetLiabilityScenarioMatchingService>().Should().NotBeNull();
    }

    [Fact]
    public async Task Agreed_schedules_fund_both_paths_with_one_shared_purchase()
    {
        var result = await Service().ProposeAsync(Study());
        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join(" ", result.Diagnostics));
        result.NewMoney.Should().Be(180);
        result.PurchaseCost.Should().Be(180);
        result.Purchases.Select(p => p.Face).Should().Equal(100m, 100m);
        result.Solver!.Name.Should().Be("HiGHS");
        result.BondEvidence.Should().OnlyContain(b => b.IndependentScheduleCheck!.Engine == "QLNet");
        result.Ledgers.Select(l => l.ScenarioId).Should().Equal("loss-a", "loss-b");
        foreach (var ledger in result.Ledgers)
        {
            ledger.Rows.Select(r => r.ClosingCash).Should().Equal(0m, 0m, 0m);
            ledger.Rows.Select(r => r.ProposedReceipts).Should().Equal(0m, 9.5m, 199.5m);
            ledger.Rows.Sum(r => r.NewMoney).Should().Be(180);
        }
    }

    [Fact]
    public async Task Independently_cheapest_single_bonds_cannot_be_switched_between_paths()
    {
        var left = Path("left", A, 0, 110);
        var right = Path("right", B, 0, 110);
        var service = Service();
        foreach (var path in new[] { left, right })
            (await service.ProposeAsync(Study() with { Scenarios = [path] })).NewMoney.Should().Be(90);
        var joint = await service.ProposeAsync(Study() with { Scenarios = [right, left] });
        joint.NewMoney.Should().Be(101);
        joint.Purchases.Should().ContainSingle();
        joint.Ledgers.Min(l => l.Rows.Last().ClosingCash).Should().Be(0);
    }

    [Fact]
    public async Task A_cent_of_extra_need_or_an_earlier_deadline_cannot_be_hidden_by_later_surplus()
    {
        var service = Service();
        var study = Study() with { MaxNewMoney = 180 };
        var earlier = Path("early", A) with { CommittedFlows = new Dictionary<DateOnly, decimal> { [Half.AddDays(-1)] = -.01m, [End] = 1 } };
        foreach (var path in new[] { earlier, Path("extra", A, 9.51m) })
        {
            var result = await service.ProposeAsync(study with { Scenarios = [study.Scenarios[1], path] });
            result.Status.Should().Be(OptimizationStatus.Infeasible);
            result.Purchases.Should().BeEmpty();
            result.Ledgers.Should().BeEmpty();
            result.NewMoney.Should().BeNull();
        }
    }

    [Fact]
    public async Task Reserves_signed_flows_after_last_payment_and_cash_only_are_enforced()
    {
        var path = Path("late-debit", A) with { CommittedFlows = new Dictionary<DateOnly, decimal> { [End.AddDays(1)] = -10 } };
        var request = Study() with { Scenarios = [path], Opening = new("USD", 50, "fixture", 5) };
        var result = await Service().ProposeAsync(request);
        result.NewMoney.Should().Be(145);
        result.Ledgers.Single().Rows.Last().ClosingCash.Should().Be(5);
        var cash = await Service().ProposeAsync(request with { MaxPurchaseCost = 0 });
        cash.NewMoney.Should().Be(174);
        cash.Purchases.Should().BeEmpty();
    }

    [Fact]
    public async Task Generated_whole_lot_results_match_direct_enumeration_of_cash_requirements()
    {
        var random = new Random(4955);
        var service = Service();
        for (var sample = 0; sample < 40; sample++)
        {
            var early = random.Next(0, 21);
            var late = random.Next(60, 330);
            var opening = random.Next(0, 151);
            var paths = new[] { Path("left", A, early, late), Path("right", B, 0, late + 10) };
            var study = Study() with
            {
                Candidates = [new(B, 90, 200), new(A, 90, 200)],
                Opening = new("USD", opening, "fixture"),
                Scenarios = paths
            };
            // Per 100 face each path receives 5 at midyear and 105 at maturity before losses.
            var feasible = from a in Enumerable.Range(0, 3)
                           from b in Enumerable.Range(0, 3)
                           let cost = 90 * (a + b)
                           let left = .9m * a + b
                           let right = a + .9m * b
                           let shortage = Math.Max(0m, Math.Max(early - 5 * left,
                               Math.Max(early + late - 110 * left, late + 10 - 110 * right)))
                           let cash = Math.Max(0m, cost + shortage - opening)
                           orderby cash, cost
                           select (cash, cost);
            var expected = feasible.First();
            var result = await service.ProposeAsync(study);
            result.NewMoney.Should().Be(expected.cash);
            result.PurchaseCost.Should().Be(expected.cost);
        }
    }

    [Fact]
    public async Task Zero_coupon_and_fractional_face_lots_obey_hard_inventory_and_concentration()
    {
        var study = Study() with
        {
            LotFace = 50,
            MaxSecurityCostShare = .5m,
            Candidates = [new(A, 90, 99), new(B, 90, 100)],
            Scenarios = [Path("left", A, 0, 95), Path("right", B, 0, 95)]
        };
        var result = await Service(zero: true).ProposeAsync(study);
        result.NewMoney.Should().Be(90);
        result.Purchases.Select(p => p.Face).Should().Equal(50m, 50m);
    }

    [Fact]
    public async Task Invalid_scenario_inputs_and_missing_verification_fail_closed()
    {
        var service = Service();
        var study = Study();
        var path = study.Scenarios[0];
        foreach (var invalid in new[] { study with { Scenarios = [path, path] },
            study with { Scenarios = [Path("unknown", Guid.Empty)] },
            study with { Opening = new("EUR", 0, "fixture") } })
            await Assert.ThrowsAsync<ArgumentException>(() => service.ProposeAsync(invalid));
        var refused = await Service(false).ProposeAsync(study);
        refused.Status.Should().Be(OptimizationStatus.InvalidProblem);
        refused.Purchases.Should().BeEmpty();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ProposeAsync(study, new CancellationToken(true)));
    }
}
