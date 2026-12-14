using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Posting windows of legacy ticker-keyed accounts (Security Master review Priority 2 step 3) are read
/// from whole journals; only legs inside the requested dimension scope may shape the window.
/// </summary>
public sealed class LedgerLegacyPostingWindowsTests
{
    private static readonly Guid BookId = Guid.NewGuid();
    private static readonly DateTimeOffset AsOf = DateTimeOffset.Parse("2026-07-15T22:00:00Z");
    private static readonly LedgerAccount Legacy = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("ABC"), "broker-a");

    [Fact]
    public async Task ReadAsync_IgnoresLegsOutsideTheRequestedScope()
    {
        var first = AsOf.AddDays(-30);
        var otherEntityOnly = AsOf.AddDays(-5);
        var store = Substitute.For<ILedgerJournalStore>();
        // The store returns a journal whole when any of its legs matches the scope.
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                Journal(first, ("entity-a", 100m), ("entity-b", 50m)),
                Journal(otherEntityOnly, ("entity-a", 0m), ("entity-b", 70m))
            });

        var windows = await LedgerLegacyPostingWindows.ReadAsync(
            store, BookId, [Legacy], AsOf, new LedgerLineDimensionSet(EntityId: "entity-a"));

        windows[Legacy].Should().Be(new LedgerAccountPostingWindow(first, first),
            "entity-b's later posting must not widen entity-a's window");
    }

    [Fact]
    public async Task ReadAsync_WithoutAScope_UsesEveryLeg()
    {
        var first = AsOf.AddDays(-30);
        var last = AsOf.AddDays(-5);
        var store = Substitute.For<ILedgerJournalStore>();
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new[] { Journal(first, ("entity-a", 100m)), Journal(last, ("entity-b", 70m)) });

        var windows = await LedgerLegacyPostingWindows.ReadAsync(store, BookId, [Legacy], AsOf);

        windows[Legacy].Should().Be(new LedgerAccountPostingWindow(first, last));
    }

    private static LedgerJournalEntryRecord Journal(DateTimeOffset occurredAt, params (string EntityId, decimal Amount)[] legs)
    {
        var id = Guid.NewGuid();
        var lines = new List<LedgerEntry>();
        foreach (var (entityId, amount) in legs.Where(static leg => leg.Amount != 0m))
        {
            var dimensions = new LedgerLineDimensionSet(EntityId: entityId);
            lines.Add(new LedgerEntry(Guid.NewGuid(), id, occurredAt, Legacy, amount, 0m, "Retained acquisition", dimensions));
            lines.Add(new LedgerEntry(Guid.NewGuid(), id, occurredAt, LedgerAccounts.Cash, 0m, amount, "Retained acquisition", dimensions));
        }

        return new LedgerJournalEntryRecord(new JournalEntry(id, occurredAt, "Retained acquisition", lines), BookId, Guid.NewGuid(), null, null, 1, occurredAt);
    }
}
