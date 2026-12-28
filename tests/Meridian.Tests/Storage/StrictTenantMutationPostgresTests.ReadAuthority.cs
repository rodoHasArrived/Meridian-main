using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

public sealed partial class StrictTenantMutationPostgresTests
{
    [LedgerDatabaseFact]
    public async Task StaleBookAndPeriodStamps_DoNotGrantAccessAfterRegistryDrift()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        var registry = new PostgresFundProfileTenancyRegistry(db.Options);
        await registry.BindAsync("fund-alpha", "tenant-alpha");
        var now = new DateTimeOffset(2026, 5, 15, 12, 0, 0, TimeSpan.Zero);
        var book = new LedgerBookRecord(Guid.NewGuid(), "fund-alpha", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Retained", "USD", now, now);
        var options = new LedgerJournalStoreOptions
        {
            SchemaName = db.Options.SchemaName,
            ConnectionString = new NpgsqlConnectionStringBuilder(db.Options.ConnectionString)
            {
                Pooling = true,
                MaxPoolSize = 1,
                Timeout = 5
            }.ConnectionString
        };
        var strict = new PostgresLedgerJournalStore(options, new WorkerAccessor(), TenantScopeEnforcementOptions.FailClosed,
            postingAuthorities: LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities);
        var periodId = Guid.NewGuid();
        var write = Write(book.LedgerBookId, periodId, now);
        var query = new LedgerJournalEntryQuery(JournalEntryId: write.Entry.JournalEntryId);
        using (FundScopeTenantAuthority.Enter("tenant-alpha", "seed scoped journal"))
        {
            await strict.SaveLedgerBookAsync(book);
            await strict.SavePeriodAsync(new(periodId, book.LedgerBookId, 2026, 5, "2026-05",
                new(2026, 5, 1), new(2026, 5, 31), "Open", now, null, 0), 0);
            await strict.AppendAsync(write);
            (await strict.QueryAsync(query)).Should().ContainSingle();
            (await strict.ListLedgerBookIdentityRevisionsAsync(book.LedgerBookId)).Should().ContainSingle();
        }

        using (FundScopeTenantAuthority.Enter("tenant-beta", "reuse pooled connection"))
            (await strict.QueryAsync(query)).Should().BeEmpty();
        await Assert.ThrowsAsync<TenantScopeRejectedException>(() => strict.QueryAsync(query));
        using (FundScopeTenantAuthority.Enter("TENANT-ALPHA", "recheck retained owner"))
            (await strict.GetByPeriodAsync(periodId)).Should().ContainSingle();

        // Simulate a bad legacy import in this disposable schema. Do not change
        // journal rows, period stamps, revisions or audit evidence.
        await using (var connection = new NpgsqlConnection(db.Options.ConnectionString))
        {
            await connection.OpenAsync();
            await using var change = new NpgsqlCommand($"""
                update "{db.Options.SchemaName}".fund_profile_tenancy
                set tenant_id = 'tenant-beta' where fund_profile_id = 'fund-alpha'
                """, connection);
            (await change.ExecuteNonQueryAsync()).Should().Be(1);
        }

        foreach (var tenant in new[] { "tenant-alpha", "tenant-beta" })
        {
            using var scope = FundScopeTenantAuthority.Enter(tenant, "conflicting authority");
            (await strict.GetLedgerBookAsync(book.LedgerBookId)).Should().BeNull();
            (await strict.ListLedgerBooksAsync(book.FundProfileId)).Should().BeEmpty();
            (await strict.ListLedgerBookIdentityRevisionsAsync(book.LedgerBookId)).Should().BeEmpty();
            (await strict.GetPeriodAsync(periodId)).Should().BeNull();
            (await strict.ListPeriodsAsync(book.LedgerBookId)).Should().BeEmpty();
            (await strict.GetByPeriodAsync(periodId)).Should().BeEmpty();
            (await strict.GetByAggregateAsync(write.AggregateId)).Should().BeEmpty();
            (await strict.QueryAsync(query)).Should().BeEmpty();
            (await strict.ReadAccountActivityAsync(book.LedgerBookId, write.Entry.Lines.First().Account, "USD",
                new DateOnly(2026, 5, 31), now)).LineCount.Should().Be(0);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                strict.FindPostingIdentityCollisionsAsync(LedgerPostingIdentity.FromWrite(write)));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => strict.SaveLedgerBookAsync(book));
        }

        (await db.JournalStore.QueryAsync(query)).Should().ContainSingle("compatibility mode still retains the journal");
    }

    [LedgerDatabaseFact]
    public async Task CollisionLookup_RequiresEveryMatchingPeriodToBelongToTheCaller()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var store = new PostgresLedgerJournalStore(db.Options, new WorkerAccessor(), TenantScopeEnforcementOptions.FailClosed,
            postingAuthorities: LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities);
        var registry = new PostgresFundProfileTenancyRegistry(db.Options);
        var now = new DateTimeOffset(2026, 5, 15, 12, 0, 0, TimeSpan.Zero);

        async Task<LedgerJournalEntryWrite> Seed(string fund, string tenant)
        {
            await registry.BindAsync(fund, tenant, ct: ct);
            using var seed = FundScopeTenantAuthority.Enter(tenant, "seed posting identities");
            var book = new LedgerBookRecord(Guid.NewGuid(), fund, Guid.NewGuid(),
                FundStructureNodeKindDto.Fund, fund, "USD", now, now);
            await store.SaveLedgerBookAsync(book, ct);
            var periodId = Guid.NewGuid();
            await store.SavePeriodAsync(new(periodId, book.LedgerBookId, 2026, 5, "2026-05",
                new(2026, 5, 1), new(2026, 5, 31), "Open", now, null, 0), 0, ct: ct);
            var write = Write(book.LedgerBookId, periodId, now) with { CommandId = Guid.NewGuid() };
            await store.AppendAsync(write, ct);
            return write;
        }

        var first = await Seed("alpha-1", "alpha");
        var second = await Seed("alpha-2", "alpha");
        var foreign = await Seed("beta-1", "beta");
        using var scope = FundScopeTenantAuthority.Enter("alpha", "inspect replay");
        var identity = LedgerPostingIdentity.FromWrite(first);
        var both = await store.FindPostingIdentityCollisionsAsync(identity with { CommandId = second.CommandId }, ct);
        both.Select(x => x.PeriodId).Should().Equal(first.PeriodId, second.PeriodId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.FindPostingIdentityCollisionsAsync(
            identity with { CommandId = foreign.CommandId }, ct));
        (await store.FindPostingIdentityCollisionsAsync(identity, ct)).Should().ContainSingle();
    }
}
