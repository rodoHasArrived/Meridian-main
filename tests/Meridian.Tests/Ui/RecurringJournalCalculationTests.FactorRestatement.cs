using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Pool = Meridian.Tests.SecurityMaster.PrincipalFactorScenario;

namespace Meridian.Tests.Ui;

public sealed partial class RecurringJournalCalculationTests
{
    [Theory]
    [InlineData(1, 874, 4_370)]
    [InlineData(5, 861, 4_305)]
    public async Task FixedIncome_PublishedFactor_DraftsOnlyTheRetainedCoupon(int day, int thousandths, int interest)
    {
        var receipts = new Pool.InMemoryReceipts();
        var factor = thousandths / 1_000m;
        var result = await PoolAccrualAsync(day, factor, factor, receipts);

        result.Draft.Should().NotBeNull();
        result.Draft!.Lines.Should().HaveCount(2);
        result.Draft.TotalDebits.Should().Be(interest);
        result.Draft.TotalCredits.Should().Be(interest);
        var evidence = result.Draft.Metadata.EvidenceReferences.Should().ContainSingle().Which;
        var receipt = await receipts.GetAsync(evidence.ContentHash!);
        receipt!.FactorObservations.Should().ContainSingle().Which.Factor.Should().Be(factor);
        receipt.Projection.Schedule.Last().PrincipalAmount.Should().Be(1_000_000m * factor);
        receipts.Count.Should().Be(1);
    }

    [Theory]
    [InlineData(874, 874, "matching retained interest factor")]
    [InlineData(861, 874, "closing factor inconsistent")]
    public async Task FixedIncome_RestatementBlocksUnreconciledDailyLotHistory(int opening, int closing, string reason)
    {
        var receipts = new Pool.InMemoryReceipts();
        var action = () => PoolAccrualAsync(5, opening / 1_000m, closing / 1_000m, receipts);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{reason}*");
        receipts.Count.Should().Be(1, "a retained calculation is evidence even when a lot prevents drafting");
    }

    private static Task<RecurringJournalCalculationResult> PoolAccrualAsync(
        int day, decimal openingFactor, decimal closingFactor, Pool.InMemoryReceipts receipts)
    {
        var pool = Pool.Bond();
        var clock = new FakeTimeProvider(Pool.KnownNovember1.AddDays(day - 1));
        var flows = Pool.Service(Pool.Restated(), receipts, clock, updated: Pool.KnownNovember1.AddDays(-1));
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(Pool.BondId, Arg.Any<CancellationToken>()).Returns(pool);
        var bridge = new SecurityMasterAmortizationLedgerBridge(flows, NullLogger<SecurityMasterAmortizationLedgerBridge>.Instance);
        var inputs = Substitute.For<IRecurringJournalCalculationInputs>();

        // The 1 October payment is already in the closing lot. Interest for (1 Oct, 1 Nov]
        // belongs to that post-payment balance and uses the full monthly 30/360 interval.
        var end = Pool.October.AddMonths(1);
        var lot = new FaceValueLot("pool", Pool.BondId, Pool.October.AddMonths(-6), 1_000_000m, 100m,
            currentFactor: closingFactor);
        var history = Enumerable.Range(1, end.DayNumber - Pool.October.DayNumber)
            .Select(i => new FaceValueAccrualHolding(Pool.October.AddDays(i), lot, 1m, openingFactor,
                AmortizationMethod: BondAmortizationMethod.NoAmortization)).ToArray();
        inputs.ListAccrualHoldingsAsync(Scope, Pool.BondId, Guid.Parse(Position), Pool.October, end,
            Arg.Any<CancellationToken>()).Returns(history);
        var calculation = new FixedIncomeAccrualCalculation(inputs, bridge, flows, query);
        return calculation.CalculateAsync(new RecurringJournalCalculationContext(Scope, ScheduleId,
            end, Pool.October.AddDays(1), Due(end), "2026-11", new Dictionary<string, decimal>(),
            new Dictionary<string, string> { ["securityId"] = Pool.BondId.ToString("D"), ["ticker"] = Ticker, ["bookPositionId"] = Position },
            [Source()]), default);
    }
}
