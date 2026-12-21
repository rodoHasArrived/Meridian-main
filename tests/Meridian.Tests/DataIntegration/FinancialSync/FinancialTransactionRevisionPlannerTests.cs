using FluentAssertions;
using Meridian.Contracts.Integrations;
using Meridian.DataIntegration.FinancialSync;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.DataIntegration.FinancialSync;

public sealed class FinancialTransactionRevisionPlannerTests
{
    private readonly FinancialSyncRequest _request = new(Scope, Guid.NewGuid(), "operator", "input", "v1",
        [new("bank", Guid.NewGuid(), Guid.NewGuid(), "USD")]);

    private static FinancialObservation RowOf(string id, decimal amount, bool pending = false) =>
        new("bank", id, FinancialOperation.Added, Date, Date, amount, "USD", pending);

    [Fact]
    public void PriceCorrections_CompareToCurrentVersionAndKeepEveryDistinctChange()
    {
        var a = RowOf("a", 1);
        var b = a with { ProviderAmount = 2, Operation = FinancialOperation.Modified, BookingDate = Date.AddDays(2) };
        var first = FinancialTransactionRevisionPlanner.Plan(_request, [a, a], []);
        first.Counts.Duplicates.Should().Be(1);
        var second = FinancialTransactionRevisionPlanner.Plan(_request, [b], first.Revisions);
        var third = FinancialTransactionRevisionPlanner.Plan(_request, [a], second.Revisions);
        third.Revisions.Single().Revision.Should().Be(3);
        third.Revisions.Single().PreviousDate.Should().Be(Date.AddDays(2));
        third.Revisions.Single().LineId.Should().Be(first.Revisions.Single().LineId);
        first.Revisions.Single().Observation.ProviderAmount.Should().Be(1);
    }

    [Fact]
    public void PendingAndReplacement_ResolveIndependentOfPageOrder()
    {
        var pending = RowOf("p", 5, true);
        var posted = RowOf("t", 5) with { PendingTransactionId = "p" };
        var prior = FinancialTransactionRevisionPlanner.Plan(_request, [pending], []).Revisions;
        var removal = new FinancialObservation("bank", "p", FinancialOperation.Removed);
        foreach (var rows in new[] { new[] { posted, removal }, new[] { removal, posted }, new[] { posted } })
        {
            var next = FinancialTransactionRevisionPlanner.Plan(_request, rows, prior);
            next.Counts.Balanced.Should().BeTrue();
            next.Counts.Posted.Should().Be(1);
            next.Issues.Should().BeEmpty();
            next.Revisions.Should().ContainSingle(r => r.Observation.IsPosted);
            next.Revisions.Should().ContainSingle(r => r.Observation.TransactionId == "p" && !r.Observation.IsPosted);
        }
    }

    [Fact]
    public void RepeatedPendingPredecessor_CannotBeReusedForASecondPostedSuccessor()
    {
        var pending = RowOf("p", 5, true);
        var posted = RowOf("t", 5) with { PendingTransactionId = "p" };
        var prior = FinancialTransactionRevisionPlanner.Plan(_request, [pending], []).Revisions;
        foreach (var rows in new[] { new[] { pending, posted }, new[] { posted, pending } })
        {
            var next = FinancialTransactionRevisionPlanner.Plan(_request, rows, prior);
            next.Counts.Duplicates.Should().Be(1);
            next.Revisions.Should().ContainSingle(r => r.Observation.Operation == FinancialOperation.Superseded);
            next.Revisions.Should().ContainSingle(r => r.Observation.IsPosted);
            var replay = FinancialTransactionRevisionPlanner.Plan(_request, [pending], next.Revisions);
            replay.Issues.Single().Code.Should().Be("superseded-pending");
            foreach (var attempt in new[] { new[] { posted with { TransactionId = "u" } },
                         new[] { pending, posted with { TransactionId = "u" } } })
            {
                var rejected = FinancialTransactionRevisionPlanner.Plan(_request, attempt, next.Revisions);
                rejected.Revisions.Should().BeEmpty();
                rejected.Issues.Should().Contain(i => i.Code == "ambiguous-pending-link");
            }
        }
        Assert.Throws<InvalidDataException>(() => FinancialTransactionRevisionPlanner.Plan(
            _request, [posted], [], new HashSet<int> { 1 }));
    }

    [Fact]
    public void ConflictingAndUnidentifiableActivity_IsNeverCollapsedByAmountAndDate()
    {
        var plan = FinancialTransactionRevisionPlanner.Plan(_request, [RowOf("t1", 1), RowOf("t2", 1),
            RowOf("t3", 1), RowOf("t3", 2), new("bank", "unknown", FinancialOperation.Removed)], []);
        plan.Counts.Should().Be(new FinancialImportCounts(5, 2, 0, 3, Posted: 2));
        plan.Revisions.Select(r => r.LineId).Should().OnlyHaveUniqueItems();
        plan.Issues.Should().Contain(e => e.Code == "unknown-removal");
    }
}
