using FluentAssertions;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed partial class LedgerBalanceCheckpointPostgresTests
{
    [LedgerDatabaseFact]
    public async Task StrictCloseEvidence_RejectsAnAuditedPeriodNowPointingAtADifferentBook()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var registry = new PostgresFundProfileTenancyRegistry(database.Options);
        await registry.BindAsync("synthetic-checkpoint-fund", "alpha");
        var (book, period) = await CreateBookAndPeriod(database);
        var other = book with { LedgerBookId = Guid.NewGuid(), FundStructureNodeId = Guid.NewGuid() };
        await database.JournalStore.SaveLedgerBookAsync(other);
        await Append(database, book, period, 100m);
        var closed = await HardClose(database, period);

        var strict = new PostgresLedgerJournalStore(database.Options, new CheckpointReader(),
            TenantScopeEnforcementOptions.FailClosed);
        var snapshot = await strict.GetCloseSnapshotAsync(period.PeriodId);
        snapshot.Should().NotBeNull();
        (await strict.ReadTrialBalanceAsOfAsync(book.LedgerBookId, MayEnd)).Should().HaveCount(2);

        // Simulate an inconsistent legacy import in the disposable test schema.
        // Preserve the snapshot, its audited claim, the journal and all hashes.
        await Execute(database, $$"""
            update {schema}.accounting_periods set ledger_book_id = '{{other.LedgerBookId}}'
            where period_id = '{{period.PeriodId}}'
            """);
        await Assert.ThrowsAsync<LedgerValidationException>(() => strict.GetCloseSnapshotAsync(period.PeriodId));
        await Assert.ThrowsAsync<LedgerValidationException>(() => strict.GetCloseSnapshotAsync(period.PeriodId, closed.Version));
        var read = () => strict.ReadTrialBalanceAsOfAsync(book.LedgerBookId, MayEnd);
        await read.Should().ThrowAsync<LedgerValidationException>().WithMessage("*checkpoint*");
        (await database.JournalStore.GetCloseSnapshotAsync(period.PeriodId))!.ContentHashSha256
            .Should().Be(snapshot!.ContentHashSha256);
    }

    private sealed class CheckpointReader : IFundScopeTenantAccessor
    {
        public string? ResolveCallerTenant() => "alpha";
    }
}
