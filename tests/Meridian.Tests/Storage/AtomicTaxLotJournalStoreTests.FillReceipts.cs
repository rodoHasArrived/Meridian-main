using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed partial class AtomicTaxLotJournalStoreTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task FillReceipts_ReadOnlyBatchRequiresTenantBookPeriodAndUncorrectedComponents()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var registry = new PostgresFundProfileTenancyRegistry(database.Options);
        await registry.BindAsync("fund-receipts", "tenant-alpha");
        var book = Guid.NewGuid();
        var now = DateTimeOffset.Parse("2026-05-01T00:00:00Z");
        await database.JournalStore.SaveLedgerBookAsync(new LedgerBookRecord(book, "fund-receipts",
            Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Receipts", "USD", now, now));
        var period = await database.JournalStore.SavePeriodAsync(new LedgerAccountingPeriod(
            Guid.NewGuid(), book, 2026, 5, "May", new(2026, 5, 1), new(2026, 5, 31), "Open", now, null, 0), 0);
        var authority = await database.SeedLotReferenceAuthorityAsync(book, TestSecurityId, TestBookPositionId);
        var original = BuildAcquisitionCommand(book, period.PeriodId, period.Version);
        var entry = original.Journal.Entry;
        var fill = Guid.NewGuid();
        var command = (original with
        {
            ReferenceVersions = authority.Versions,
            Journal = original.Journal with
            {
                Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines,
                    entry.Metadata with { FillId = fill })
            }
        }).WithComputedFingerprint();
        await database.JournalStore.AppendAssetPostingAsync(command);
        var owner = new PostgresLedgerJournalStore(database.Options, new ReceiptTenant("tenant-alpha"),
            TenantScopeEnforcementOptions.FailClosed);
        var foreign = new PostgresLedgerJournalStore(database.Options, new ReceiptTenant("tenant-other"),
            TenantScopeEnforcementOptions.FailClosed);
        var batches = new[] { command.MutationBatchId };
        var initial = await owner.GetPeriodAsync(period.PeriodId);
        var receipt = (await owner.ReadUncorrectedFillReceiptsAsync("tenant-alpha", book, period.PeriodId, batches, default))
            .Should().ContainSingle().Which;
        receipt.Components.Should().Equal(entry.JournalEntryId);
        receipt.Fingerprint.Should().Be(command.CanonicalFingerprint);
        (await foreign.ReadUncorrectedFillReceiptsAsync("tenant-other", book, period.PeriodId, batches, default)).Should().BeEmpty();
        (await foreign.ReadUncorrectedFillReceiptsAsync("tenant-alpha", book, period.PeriodId, batches, default)).Should().BeEmpty();
        (await owner.ReadUncorrectedFillReceiptsAsync("tenant-alpha", Guid.NewGuid(), period.PeriodId, batches, default)).Should().BeEmpty();
        (await owner.ReadUncorrectedFillReceiptsAsync("tenant-alpha", book, Guid.NewGuid(), batches, default)).Should().BeEmpty();
        (await owner.GetPeriodAsync(period.PeriodId)).Should().Be(initial);
    }

    private sealed class ReceiptTenant(string tenant) : IFundScopeTenantAccessor
    {
        public string? ResolveCallerTenant() => tenant;
    }
}
