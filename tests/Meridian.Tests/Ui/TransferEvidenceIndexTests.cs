using FluentAssertions;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class TransferEvidenceIndexTests
{
    private static readonly Guid First = Guid.NewGuid();
    private static readonly Guid Second = Guid.NewGuid();
    private static readonly Guid Third = Guid.NewGuid();
    private static readonly DateOnly Opening = new(2026, 7, 1);

    private static AccountCapitalFlow Leg(Guid account, string id, int day, decimal amount) =>
        new(account, id, Opening.AddDays(day), amount, true) { Currency = "USD" };

    [Fact]
    public async Task Discovery_FollowsEveryDayOfAChainAndRemoteIdentity_WithoutOtherAmountsOrAccounts()
    {
        var measured = Leg(First, "out", 1, -100m);
        var chain = new[] { Leg(Third, "a", 6, 100), Leg(Second, "b", 11, -100), Leg(Third, "c", 16, 100) };
        var duplicate = Leg(Third, "c", -1_000, 50) with { IsTransfer = false };
        var source = Substitute.For<IAccountReturnHistorySource>();
        source.ReadCapitalFlowsAsync(First, DateOnly.MinValue, DateOnly.MaxValue, default)
            .Returns(new[] { measured, Leg(Guid.NewGuid(), "wrong account", 4, 100) });
        source.ReadCapitalFlowsAsync(Second, DateOnly.MinValue, DateOnly.MaxValue, default)
            .Returns(new[] { chain[1], Leg(Second, "euros", 4, 100) with { Currency = "EUR" }, Leg(Second, "far", 22, -100) });
        source.ReadCapitalFlowsAsync(Third, DateOnly.MinValue, DateOnly.MaxValue, default)
            .Returns(new[] { chain[0], chain[2], duplicate, Leg(Third, "other", 2, 101) });
        var index = await TransferEvidenceIndex.ReadAsync(source, [First, Second, Third, Third], "USD", default);
        foreach (var _ in Enumerable.Range(0, 2))
        {
            var observations = new List<AccountCapitalFlow> { measured };
            index.Expand(observations, [First, Second], Opening, Opening.AddDays(3), default).Should().BeNull();
            observations.Should().BeEquivalentTo(new[] { measured, chain[0], chain[1], chain[2], duplicate });
        }
        await source.Received(3).ReadCapitalFlowsAsync(Arg.Any<Guid>(), DateOnly.MinValue, DateOnly.MaxValue, default);
    }

    [Fact]
    public async Task Discovery_KeepsEveryJournalMemberIncludingUnrelatedAmountsAndRepeatedRows()
    {
        var journal = Guid.NewGuid();
        var selected = Leg(First, "posted", 1, -100) with { TransferJournal = journal };
        var other = Leg(Third, "posted", 1, 100) with { TransferJournal = journal };
        var disputed = Leg(Third, "unexpected", -500, 200) with { TransferJournal = journal };
        var source = new HouseholdReturnsTests.FakeHistory();
        source.Flows.AddRange([selected, other, disputed, disputed]);
        var index = await TransferEvidenceIndex.ReadAsync(source, [First, Second, Third], "USD", default);
        var observations = new List<AccountCapitalFlow> { selected };
        index.Expand(observations, [First, Second], Opening, Opening.AddDays(5), default).Should().BeNull();
        observations.Should().BeEquivalentTo(new[] { selected, other, disputed, disputed });
    }

    [Fact]
    public async Task OrdinaryCapitalAddedAfterMeasurement_CannotHideADuplicateInTheSelectedPeriod()
    {
        var measured = Leg(First, "out", 1, -100);
        var source = new HouseholdReturnsTests.FakeHistory();
        source.Flows.AddRange([measured, measured with { IsTransfer = false, Amount = 50m }]);
        var index = await TransferEvidenceIndex.ReadAsync(source, [First, Second], "USD", default);
        index.Expand([measured], [First, Second], Opening, Opening.AddDays(5), default)
            .Should().Contain("cash activity disagree");
    }

    [Fact]
    public async Task ChangedRevisionBetweenMeasuredAndRetainedReads_RejectsTheSnapshot()
    {
        var measured = Leg(First, "out", 1, -100) with { Revision = "one" };
        var source = new HouseholdReturnsTests.FakeHistory();
        source.Flows.Add(measured with { Revision = "two" });
        var index = await TransferEvidenceIndex.ReadAsync(source, [First, Second], "USD", default);
        index.Expand([measured], [First, Second], Opening, Opening.AddDays(5), default)
            .Should().Contain("cash activity disagree");
    }
}
