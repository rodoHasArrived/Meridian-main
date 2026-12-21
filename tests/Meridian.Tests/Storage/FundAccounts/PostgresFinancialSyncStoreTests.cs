using FluentAssertions;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.FundAccounts;
using Meridian.Tests.Contracts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace Meridian.Tests.Storage.FundAccounts;

[Trait("Category", "Integration")]
public sealed partial class PostgresFinancialSyncStoreTests(FundAccountDatabaseFixture fixture) : IClassFixture<FundAccountDatabaseFixture>
{
    private readonly FinancialCursorProtector _keys = new(new EphemeralDataProtectionProvider());
    private sealed class Caller(string tenant) : IFundScopeTenantAccessor
    {
        public string ResolveCallerTenant() => tenant;
    }

    private PostgresFundAccountStore Store(string tenant = "tenant") =>
        new(fixture.Options, new Caller(tenant), TenantScopeEnforcementOptions.FailClosed, _keys);

    private static FinancialSyncRequest Request() => new(
        FinancialSyncFixtures.Scope with { ItemId = Guid.NewGuid().ToString("N") }, Guid.NewGuid(), "operator", "test", "v1", []);

    private static FinancialSyncPage Empty(int index, bool more, int attempt = 1) =>
        new(new(attempt, index, "request", 0, more, Sha256Digest.ComputeUtf8($"page {index}")), [], $"secret-{index}");

    [FundAccountDatabaseFact]
    public async Task Claim_OnlyOneWorkerWinsAndAnExpiredWorkerCannotWrite()
    {
        var request = Request();
        var store = Store();
        var claims = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Store().BeginAsync(request, null, default)));
        claims.Select(c => c.Run.RunId).Distinct().Should().ContainSingle();
        var winner = claims.Single(c => c.Lease is not null).Lease!;
        var competing = request with { CommandId = Guid.NewGuid() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.BeginAsync(competing, null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.BeginAsync(request with { Fingerprint = "other" }, null, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Store("another").FindAsync(request.Scope, winner.RunId, default));
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        await using var expire = new NpgsqlCommand(
            $"UPDATE {fixture.Options.Schema}.financial_sync_lease SET expires_at=clock_timestamp()-interval '1 second' WHERE run_id=@run", db);
        expire.Parameters.AddWithValue("run", winner.RunId);
        (await expire.ExecuteNonQueryAsync()).Should().Be(1);
        var takeover = (await Store().BeginAsync(competing, null, default)).Lease!;
        takeover.Fence.Should().BeGreaterThan(winner.Fence);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.StageAsync(winner, Empty(1, false), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RenewAsync(winner, default));
        (await store.FindAsync(request.Scope, winner.RunId, default))!.Status.Should().Be(FinancialSyncStatus.Retryable);
    }

    [FundAccountDatabaseFact]
    public async Task Pages_AreIsolatedVersionedAndRecoverableAcrossInstances()
    {
        var store = Store();
        var request = Request();
        var lease = (await store.BeginAsync(request, null, default)).Lease!;
        await store.StageAsync(lease, Empty(1, true), default);
        await Store().StageAsync(lease, Empty(1, true), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store().StageAsync(lease, Empty(3, false), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadStagedAsync(lease, default));
        var restart = await store.RestartAsync(lease, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RenewAsync(lease, default));
        await Store().StageAsync(restart, Empty(1, false, 2), default);
        var pages = await Store().ReadStagedAsync(restart, default);
        pages.Should().ContainSingle();
        pages[0].Evidence.Attempt.Should().Be(2);
        pages[0].NextCursor.Should().Be("secret-1");
        var failed = await store.FailAsync(restart, FinancialSyncStatus.Retryable, "transient", default);
        var recovery = new FinancialRecovery(failed.RunId, failed.Version, false);
        var retry = await Store().BeginAsync(request, recovery, default);
        retry.Lease!.Checkpoint.Should().Be(new FinancialSyncCheckpoint(0, null));
        retry.Lease.Attempt.Should().Be(3);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.BeginAsync(request, recovery, default));
        await new FundAccountMigrationRunner(fixture.Options).EnsureMigratedAsync();
        (await store.ListAsync(request.Scope, 0, 10, default)).Should().ContainSingle();
    }
}
