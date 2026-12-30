using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

[Trait("Category", "Integration")]
public sealed class LedgerJournalLineSelectionTests
{
    [LedgerDatabaseFact]
    public async Task QueryAsync_RequiresTheSameMatchingLeg_AndHydratesEachCompleteJournalOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var store = db.JournalStore;
        var now = new DateTimeOffset(2026, 5, 10, 12, 0, 0, TimeSpan.Zero);
        var book = new LedgerBookRecord(Guid.NewGuid(), "line-selection", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Queries", "USD", now, now);
        await store.SaveLedgerBookAsync(book, ct);
        var period = await store.SavePeriodAsync(new(Guid.NewGuid(), book.LedgerBookId, 2026, 5,
            "2026-05", new(2026, 5, 1), new(2026, 5, 31), "Open", now, null, 0), 0, ct: ct);

        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in ids)
        {
            const string description = "Split cash";
            var journal = new JournalEntry(id, now, description,
            [
                new LedgerEntry(Guid.NewGuid(), id, now, new("Cash", LedgerAccountType.Asset,
                    FinancialAccountId: "bank-a"), 3m, 0m, description, new(CostCenterId: "east")),
                new LedgerEntry(Guid.NewGuid(), id, now, new("Cash", LedgerAccountType.Asset,
                    FinancialAccountId: "bank-b"), 7m, 0m, description, new(CostCenterId: "west")),
                new LedgerEntry(Guid.NewGuid(), id, now, new("Capital", LedgerAccountType.Equity),
                    0m, 10m, description)
            ]);
            await store.AppendAsync(new(journal, book.LedgerBookId, period.PeriodId, LedgerBookId: book.LedgerBookId), ct);
        }

        var baseline = await store.GetByPeriodAsync(period.PeriodId, ct);
        baseline.Select(row => row.Entry.JournalEntryId).Should().Equal(ids);
        var query = new LedgerJournalEntryQuery(PeriodId: period.PeriodId, AccountName: " Cash ");
        (await store.QueryAsync(query, ct)).Should().BeEquivalentTo(baseline, options => options.WithStrictOrdering());
        var east = query with { LineDimensions = new(CostCenterId: "east"), FinancialAccountIds = ["bank-a"] };
        (await store.QueryAsync(east, ct)).Should().BeEquivalentTo(baseline, options => options.WithStrictOrdering());
        (await store.QueryAsync(east with { FinancialAccountIds = ["bank-b"] }, ct)).Should().BeEmpty();
        (await store.QueryAsync(east with { AccountName = "Capital" }, ct)).Should().BeEmpty();
        (await store.QueryAsync(query with { FinancialAccountIds = [] }, ct)).Should().BeEmpty();
        (await store.QueryAsync(query with { AccountName = null, LineDimensions = new() }, ct))
            .Should().BeEquivalentTo(baseline, options => options.WithStrictOrdering());
    }
}
