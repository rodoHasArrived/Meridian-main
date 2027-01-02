using FluentAssertions;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

public sealed partial class AtomicTaxLotJournalStoreTests
{
    private const string UsageTenant = "synthetic-tenant";
    private const string UsageCompany = "synthetic-company";
    private const string UsageFund = "acquisition-admission";

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task PostedLotAndJournalLines_KeepTheirExactRevisionAcrossDisposalReplayAndRestart()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        await new PostgresFundProfileTenancyRegistry(database.Options).BindAsync(UsageFund, UsageTenant, UsageCompany);
        var (command, authority) = await PrepareReferencePostingAsync(database, disposal: true);
        var posted = await database.JournalStore.AppendAssetPostingAsync(command);
        var retry = await database.RestartJournalStore().AppendAssetPostingAsync(command);
        retry.IsExactReplay.Should().BeTrue();
        retry.CanonicalFingerprint.Should().Be(posted.CanonicalFingerprint);
        var reader = new PostgresLedgerJournalStore(database.Options, new RevisionUsageTenant(), TenantScopeEnforcementOptions.FailClosed);
        var revision = authority.Versions.SecurityMasterVersion;
        var reads = new List<Guid>();
        Task<string?> AuthorizeAsync(Guid id)
        {
            reads.Add(id);
            return Task.FromResult(id == command.LedgerBookId ? UsageFund : null);
        }

        var result = await reader.FindLotAndJournalUsesAsync(TestSecurityId, revision, UsageTenant, UsageCompany, AuthorizeAsync, 201);

        reads.Should().Equal(command.LedgerBookId);
        result.Should().HaveCount(6, "an acquisition and a disposal each produce one lot mutation and two journal lines");
        result.Should().OnlyContain(row => row.LedgerBookId == command.LedgerBookId && row.PeriodId == command.Journal.PeriodId);
        result.Select(row => row.JournalEntryId).Distinct().Should().HaveCount(2);
        var lot = posted.MutatedLots.Single();
        result.Where(row => row.TaxLotRecordId == lot.TaxLotRecordId).Select(row => row.MutationKind)
            .Should().Equal("Disposal", "Acquisition");
        var disposal = result.Where(row => row.MutationBatchId == command.MutationBatchId).ToArray();
        disposal.Should().OnlyContain(row => row.JournalEntryId == command.Journal.Entry.JournalEntryId);
        disposal.Where(row => row.JournalLegId.HasValue).Select(row => row.JournalLegId!.Value)
            .Should().BeEquivalentTo(command.Journal.Entry.Lines.Select(line => line.EntryId));
        (await reader.FindLotAndJournalUsesAsync(TestSecurityId, revision, UsageTenant, UsageCompany, AuthorizeAsync, 2))
            .Should().Equal(result.Take(2));
        (await reader.FindLotAndJournalUsesAsync(TestSecurityId, revision, UsageTenant, UsageCompany,
            _ => Task.FromResult<string?>(null), 1)).Should().BeEmpty();

        reads.Clear();
        (await reader.FindLotAndJournalUsesAsync(TestSecurityId, revision + 1, UsageTenant, UsageCompany, AuthorizeAsync, 201)).Should().BeEmpty();
        (await reader.FindLotAndJournalUsesAsync(Guid.NewGuid(), revision, UsageTenant, UsageCompany, AuthorizeAsync, 201)).Should().BeEmpty();
        (await reader.FindLotAndJournalUsesAsync(TestSecurityId, revision, UsageTenant, "another-company", AuthorizeAsync, 201)).Should().BeEmpty();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.FindLotAndJournalUsesAsync(
            TestSecurityId, revision, "foreign-tenant", UsageCompany, AuthorizeAsync, 201));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.FindLotAndJournalUsesAsync(
            TestSecurityId, revision, UsageTenant, "all", AuthorizeAsync, 201));
        reads.Should().BeEmpty("foreign or missing matches never become candidate books");

        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync();
        await using var pins = connection.CreateCommand();
        pins.CommandText = $"""
            select count(*) from "{database.Options.SchemaName}".atomic_tax_lot_posting_batches
            where ledger_book_id = @book and security_master_version = @security and book_position_version = @position;
            """;
        pins.Parameters.AddWithValue("book", command.LedgerBookId);
        pins.Parameters.AddWithValue("security", revision);
        pins.Parameters.AddWithValue("position", authority.Versions.BookPositionVersion);
        (await pins.ExecuteScalarAsync()).Should().Be(2L);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task PostedLotAndJournalLines_AfterARevision_TraceEachPostingToItsOwnAuthority()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        await new PostgresFundProfileTenancyRegistry(database.Options).BindAsync(UsageFund, UsageTenant, UsageCompany);
        var (command, authority) = await PrepareReferencePostingAsync(database, disposal: true);
        var originalVersion = authority.Versions.SecurityMasterVersion;
        var revised = authority.Security with { Version = originalVersion + 1 };
        await authority.Securities.UpsertProjectionAsync(revised);
        var disposal = (command with
        {
            ReferenceVersions = new(revised.Version, authority.Position.Version)
        }).WithComputedFingerprint();
        var posted = await database.RestartJournalStore().AppendAssetPostingAsync(disposal);

        var reader = new PostgresLedgerJournalStore(database.Options, new RevisionUsageTenant(), TenantScopeEnforcementOptions.FailClosed);
        Task<IReadOnlyList<LedgerSecurityRevisionUse>> Lookup(long version)
            => reader.FindLotAndJournalUsesAsync(TestSecurityId, version, UsageTenant, UsageCompany, _ => Task.FromResult<string?>(UsageFund), 201);

        var opening = await Lookup(originalVersion);
        var relief = await Lookup(revised.Version);
        var lotId = posted.MutatedLots.Single().TaxLotRecordId;
        opening.Should().ContainSingle(row => row.TaxLotRecordId == lotId && row.MutationKind == "Acquisition");
        relief.Should().ContainSingle(row => row.TaxLotRecordId == lotId && row.MutationKind == "Disposal");
        opening.Should().HaveCount(3).And.OnlyContain(row => row.JournalEntryId != disposal.Journal.Entry.JournalEntryId);
        relief.Should().HaveCount(3).And.OnlyContain(row => row.JournalEntryId == disposal.Journal.Entry.JournalEntryId);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task HistoricalBatchWithoutReferenceVersions_ReplayNeverAssignsOne()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        await new PostgresFundProfileTenancyRegistry(database.Options).BindAsync(UsageFund, UsageTenant, UsageCompany);
        var command = await PrepareFactFreeAcquisitionAsync(database, face: false);
        await SeedHistoricalAcquisitionReceiptAsync(database, command);

        var replay = await database.JournalStore.AppendAssetPostingAsync(command);
        replay.IsExactReplay.Should().BeTrue();
        var reader = new PostgresLedgerJournalStore(database.Options, new RevisionUsageTenant(), TenantScopeEnforcementOptions.FailClosed);
        var uses = await reader.FindLotAndJournalUsesAsync(TestSecurityId, 1, UsageTenant, UsageCompany, _ => Task.FromResult<string?>(UsageFund), 201);
        uses.Should().BeEmpty();

        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync();
        await using var pins = connection.CreateCommand();
        pins.CommandText = $"""
            select security_master_version is null and book_position_version is null
            from "{database.Options.SchemaName}".atomic_tax_lot_posting_batches where mutation_batch_id = @batch;
            """;
        pins.Parameters.AddWithValue("batch", command.MutationBatchId);
        (await pins.ExecuteScalarAsync()).Should().Be(true);
    }

    private sealed class RevisionUsageTenant : IFundScopeTenantAccessor
    {
        public string ResolveCallerTenant() => UsageTenant;
    }
}
