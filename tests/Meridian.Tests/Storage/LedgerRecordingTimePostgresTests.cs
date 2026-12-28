using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

/// <summary>The transaction timestamp is distinct from both the accounting date and commit visibility.</summary>
[Trait("Category", "Integration")]
public sealed class LedgerRecordingTimePostgresTests
{
    [LedgerDatabaseFact]
    public async Task ABackDatedJournal_HasARecordingTimeWithoutProofOfCommitVisibility()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var store = database.JournalStore;
        var now = DateTimeOffset.UtcNow;
        var accountingAt = DateTimeOffset.Parse("2026-05-31T12:00:00Z");
        var book = await store.SaveLedgerBookAsync(new LedgerBookRecord(Guid.NewGuid(), "known-on-fund", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Known-on book", "USD", now, now), ct);
        var period = await store.SavePeriodAsync(new LedgerAccountingPeriod(Guid.NewGuid(), book.LedgerBookId, 2026, 5, "May",
            new(2026, 5, 1), new(2026, 5, 31), "Open", now, null, 0)
        { MutationActor = "period-controller" }, 0, ct: ct);
        var id = Guid.NewGuid();
        await store.AppendAsync(new LedgerJournalEntryWrite(new JournalEntry(id, accountingAt, "Back-dated",
            [
                new(Guid.NewGuid(), id, accountingAt, new("Cash", LedgerAccountType.Asset), 100m, 0m, "Back-dated"),
                new(Guid.NewGuid(), id, accountingAt, new("Management fees", LedgerAccountType.Revenue), 0m, 100m, "Back-dated")
            ]), Guid.NewGuid(), period.PeriodId, LedgerBookId: book.LedgerBookId), ct);

        var records = (await store.LoadFundJournalsAsOfAsync("known-on-fund", accountingAt.AddHours(1), ct: ct)).Records;

        store.StampsRecordingTime.Should().BeTrue();
        store.ProvesCommitVisibility.Should().BeFalse();
        records.Should().ContainSingle().Which.CreatedAt.Should().BeCloseTo(now, TimeSpan.FromMinutes(2));
        LedgerJournalStoreHydrationExtensions.HydrateRecordedBy(records, accountingAt.AddDays(1)).Journal.Should().BeEmpty();
        LedgerJournalStoreHydrationExtensions.HydrateRecordedBy(records, DateTimeOffset.UtcNow.AddMinutes(2)).Journal.Should().ContainSingle();
    }
}
