using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>Review B1: the shadow comparison reports agreement, per-date differences and one-sided blocks.</summary>
[Trait("Category", "Unit")]
public sealed class CashFlowEngineShadowComparerTests
{
    private static readonly DateOnly Valuation = new(2026, 1, 1);
    private static readonly DateTimeOffset Opening = new(Valuation.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    [Fact]
    public async Task SameCash_Matches_AndDifferentCash_ReportsTheDate()
    {
        var id = Guid.NewGuid();
        var (comparer, legacy, contractual) = Compose(id);
        legacy.EvaluateProjectionAsync(Arg.Any<SecurityDetailDto>(), Arg.Any<SecurityCashFlowSourceDto>(), StructuredCashFlowScenario.Base, Arg.Any<BondCalculationContext>(), Arg.Any<CancellationToken>())
            .Returns(call => Calculation(id, call.Arg<BondCalculationContext>(), Projection(id, (new DateOnly(2026, 7, 1), 3_000m, 0m), (new DateOnly(2027, 1, 1), 3_000m, 100_000m))));
        contractual.PreviewSecurityAsync(id, Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>())
            .Returns(Result([(new DateOnly(2026, 7, 1), 3_000m, 0m), (new DateOnly(2027, 1, 1), 3_000m, 100_000m)]));

        (await comparer.CompareAsync(id, Valuation)).Outcome.Should().Be(CashFlowShadowOutcome.Match);

        contractual.PreviewSecurityAsync(id, Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>())
            .Returns(Result([(new DateOnly(2026, 7, 1), 2_958.90m, 0m), (new DateOnly(2027, 1, 1), 3_000m, 100_000m)]));
        var differing = await comparer.CompareAsync(id, Valuation);

        differing.Outcome.Should().Be(CashFlowShadowOutcome.Differs);
        differing.Differences.Should().ContainSingle(d => d.Date == new DateOnly(2026, 7, 1) && d.ContractualInterest == 2_958.90m);
    }

    [Fact]
    public async Task OneSidedBlock_IsReportedWithItsReason()
    {
        var id = Guid.NewGuid();
        var (comparer, legacy, contractual) = Compose(id);
        legacy.EvaluateProjectionAsync(Arg.Any<SecurityDetailDto>(), Arg.Any<SecurityCashFlowSourceDto>(), StructuredCashFlowScenario.Base, Arg.Any<BondCalculationContext>(), Arg.Any<CancellationToken>())
            .Returns(call => Calculation(id, call.Arg<BondCalculationContext>(), Projection(id, (new DateOnly(2026, 7, 1), 3_000m, 0m))));
        contractual.PreviewSecurityAsync(id, Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>())
            .Returns(Result([], new CashFlowCalculationBlocker("UnitUndeclared", "Rate unit is undeclared.")));

        var comparison = await comparer.CompareAsync(id, Valuation);

        comparison.Outcome.Should().Be(CashFlowShadowOutcome.ContractualOnlyBlocked);
        comparison.ContractualBlockers.Should().ContainSingle().Which.Should().StartWith("UnitUndeclared");
    }

    [Fact]
    public async Task AProjectionForAnotherDayCannotReportAgreement()
    {
        var id = Guid.NewGuid();
        var (comparer, legacy, contractual) = Compose(id);
        legacy.EvaluateProjectionAsync(Arg.Any<SecurityDetailDto>(), Arg.Any<SecurityCashFlowSourceDto>(), StructuredCashFlowScenario.Base, Arg.Any<BondCalculationContext>(), Arg.Any<CancellationToken>())
            .Returns(call => Calculation(id, call.Arg<BondCalculationContext>(), Projection(id) with { AsOf = Opening.AddDays(1) }));
        contractual.PreviewSecurityAsync(id, Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>())
            .Returns(Result([]));

        var row = await comparer.CompareAsync(id, Valuation);
        row.Outcome.Should().Be(CashFlowShadowOutcome.LegacyOnlyBlocked);
        row.LegacyBlocker.Should().Contain("valuation date");
        row.OpeningPrincipal.Should().BeNull();
    }

    private static (CashFlowEngineShadowComparer, ISecurityMasterCashFlowService, IContractualCashFlowPreviewService) Compose(Guid id)
    {
        var legacy = Substitute.For<ISecurityMasterCashFlowService>();
        var contractual = Substitute.For<IContractualCashFlowPreviewService>();
        legacy.GetCashFlowSourceAsync(id, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(id, StructuredCashFlowSourceKind.CalculatedBullet, Opening, false, null, null));
        return (new CashFlowEngineShadowComparer(legacy, contractual, validTime: Timeline(ValuationTestSecurities.Equity(id))), legacy, contractual);
    }

    internal static ISecurityTermsValidTimeReader Timeline(params SecurityDetailDto[] securities)
    {
        var timeline = Substitute.For<ISecurityTermsValidTimeReader>();
        var empty = System.Text.Json.JsonSerializer.SerializeToElement(new { });
        foreach (var security in securities)
        {
            var definition = new SecurityEconomicDefinitionRecord(security.SecurityId, security.AssetClass, null,
                security.AssetClass, security.AssetClass, null, null, security.Status, security.DisplayName,
                security.Currency, empty, security.CommonTerms, empty, empty, security.Version,
                security.EffectiveFrom, security.EffectiveTo, security.Identifiers, security.AssetClass, security.AssetSpecificTerms);
            var period = new SecurityTermsValidTimeSegment(security.SecurityId, security.Version, security.EffectiveFrom,
                security.EffectiveFrom, security.EffectiveTo, definition);
            timeline.GetTimelineAsync(security.SecurityId, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
                .Returns(new[] { period });
        }
        return timeline;
    }

    [Fact]
    public async Task MissingHistoryCannotBecomeAnAgreementBetweenLatestSnapshots()
    {
        var legacy = Substitute.For<ISecurityMasterCashFlowService>();
        var contractual = Substitute.For<IContractualCashFlowPreviewService>();
        var comparison = await new CashFlowEngineShadowComparer(legacy, contractual).CompareAsync(Guid.NewGuid(), Valuation);
        comparison.Outcome.Should().Be(CashFlowShadowOutcome.BothBlocked);
        comparison.LegacyBlocker.Should().Contain("valid-time");
        comparison.OpeningPrincipal.Should().BeNull();
        legacy.ReceivedCalls().Should().BeEmpty();
        contractual.ReceivedCalls().Should().BeEmpty();
    }

    private static SecurityCashFlowCalculationReceipt Calculation(Guid id, BondCalculationContext context,
        StructuredCashFlowProjectionDto projection)
        => new("fixture", ValuationTestSecurities.Equity(id),
            new(id, StructuredCashFlowSourceKind.CalculatedBullet, Opening, false, null, null),
            StructuredCashFlowScenario.Base, context, [], projection, string.Empty);

    private static StructuredCashFlowProjectionDto Projection(Guid id, params (DateOnly Date, decimal Interest, decimal Principal)[] rows)
        => new(id, StructuredCashFlowSourceKind.CalculatedBullet, StructuredCashFlowScenario.Base, Opening,
            rows.Select(row => new StructuredCashFlowScheduleEntry(
                new DateTimeOffset(row.Date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), row.Principal, row.Interest, 1m)).ToArray(),
            StructuredCashFlowStaleness.Fresh, null, [], null);

    private static ContractualCashFlowResult Result(
        IReadOnlyList<(DateOnly Date, decimal Interest, decimal Principal)> rows, params CashFlowCalculationBlocker[] blockers)
        => new(
            rows.Select(row => new ContractualCashFlowEvent($"e-{row.Date}", "s", null, row.Date, null, null, 0m, row.Interest, 0m,
                row.Principal, 0m, 0m, 0m, 0m, 0m, CashFlowLegDirection.Receive)).ToArray(),
            [], [], blockers,
            new ContractualCashFlowEvidence("e", "m", "p", "k", "i", "o", "t", "v", false, [], [], []));
}
