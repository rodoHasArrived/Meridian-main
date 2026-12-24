using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

/// <summary>
/// Settlement instructions, netting permissions and netting runs behave the same in the file store and the PostgreSQL
/// store (ADR-039): versions follow one another, an exact replay is idempotent, a stale write loses, the active
/// instructions pinned to one confirmation never exceed its confirmed amount, only one permission per profile is open,
/// and another tenant or company sees nothing.
/// </summary>
public abstract class IntercompanySettlementStoreContract
{
    protected const string Tenant = "tenant-a";
    protected const string Company = "company-a";
    private static readonly DateTimeOffset At = new(2026, 7, 2, 9, 0, 0, TimeSpan.Zero);
    private readonly Guid _arrangement = Guid.NewGuid();
    private readonly Guid _confirmation = Guid.NewGuid();

    protected abstract Task<IIntercompanySettlementStore> OpenAsync(string? tenant = Tenant);

    protected async Task InstructionVersionsAppendAndReplayCore()
    {
        var store = await OpenAsync();
        var proposed = Instruction(600m);
        Assert.Equal(proposed.InstructionId, (await store.AppendInstructionAsync(proposed, 0)).InstructionId);
        Assert.Equal(1, (await store.AppendInstructionAsync(proposed, 0)).Version);
        var approved = IntercompanySettlementRules.Apply(proposed, new(Guid.NewGuid(), IntercompanySettlementActionDto.Approve, null, 1), "checker", At);
        await store.AppendInstructionAsync(approved, 1);

        Assert.Equal(IntercompanySettlementStatusDto.Approved, (await store.GetInstructionAsync(proposed.InstructionId, Company))!.Status);
        Assert.Equal([2L], (await store.ListInstructionsAsync(_arrangement, Company)).Select(item => item.Version));
        // A competing step built from the earlier read loses, and pinned terms cannot change.
        var competing = IntercompanySettlementRules.Apply(proposed, new(Guid.NewGuid(), IntercompanySettlementActionDto.Reject, null, 1, "No"), "checker", At);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendInstructionAsync(competing, 1));
        var rewritten = IntercompanySettlementRules.Apply(approved with { Status = IntercompanySettlementStatusDto.Proposed },
            new(Guid.NewGuid(), IntercompanySettlementActionDto.Cancel, null, 2, "Changed"), "checker", At) with
        { Amount = 1m };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendInstructionAsync(rewritten, 2));
        // Another company and another tenant see nothing.
        Assert.Null(await store.GetInstructionAsync(proposed.InstructionId, "company-b"));
        Assert.Empty(await (await OpenAsync("tenant-b")).ListInstructionsAsync(_arrangement, Company));
    }

    protected async Task ActiveInstructionsNeverExceedTheConfirmedAmountCore()
    {
        var store = await OpenAsync();
        var first = Instruction(600m);
        await store.AppendInstructionAsync(first, 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendInstructionAsync(Instruction(400.01m), 0));
        await store.AppendInstructionAsync(Instruction(400m), 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendInstructionAsync(Instruction(0.01m), 0));
        // The cap covers the profile, not one confirmation; only instructions already in the confirmed balance are left out.
        var otherDate = Instruction(600m) with { ConfirmationId = Guid.NewGuid() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendInstructionAsync(otherDate, 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendInstructionAsync(otherDate with { Amount = 600.01m }, 0, [first.InstructionId]));
        await store.AppendInstructionAsync(otherDate, 0, [first.InstructionId]);
        await store.AppendInstructionAsync(IntercompanySettlementRules.Apply(otherDate,
            new(Guid.NewGuid(), IntercompanySettlementActionDto.Reject, null, 1, "Wrong date"), "checker", At), 1);

        // Rejecting the first frees its amount.
        await store.AppendInstructionAsync(IntercompanySettlementRules.Apply(first,
            new(Guid.NewGuid(), IntercompanySettlementActionDto.Reject, null, 1, "Wrong date"), "checker", At), 1);
        await store.AppendInstructionAsync(Instruction(600m), 0);
        Assert.Equal(1_000m, (await store.ListInstructionsAsync(_arrangement, Company)).Where(item => item.IsActive).Sum(item => item.Amount));
    }

    protected async Task PermissionsAndRunsAreRetainedOnceCore()
    {
        var store = await OpenAsync();
        var permission = IntercompanySettlementRules.ProposePermission(Tenant, Company, "maker", new(Guid.NewGuid(), _arrangement, "Netting agreement"), null, At);
        await store.AppendNettingPermissionAsync(permission, 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendNettingPermissionAsync(
            IntercompanySettlementRules.ProposePermission(Tenant, Company, "maker", new(Guid.NewGuid(), _arrangement, "Again"), null, At), 0));
        var active = IntercompanySettlementRules.DecidePermission(permission, "checker", new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Approve, 1), At);
        await store.AppendNettingPermissionAsync(active, 1);
        Assert.Equal(IntercompanyNettingPermissionStatusDto.Active, (await store.GetNettingPermissionAsync(permission.PermissionId))!.Status);
        Assert.Single(await store.ListNettingPermissionsAsync(_arrangement));

        var run = new IntercompanyNettingRunDto(Guid.NewGuid(), Guid.NewGuid(), Tenant, Company, new(2026, 6, 30), new(2026, 7, 3), "USD",
            [], [], [], [], "treasury", At, "digest-1");
        await store.SaveNettingRunAsync(run);
        Assert.Equal("digest-1", (await store.SaveNettingRunAsync(run with { RecordedAt = At.AddMinutes(1) })).RunDigest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveNettingRunAsync(run with { RunDigest = "digest-2" }));
        Assert.NotNull(await store.GetNettingRunAsync(run.RunId, Company));
        Assert.Null(await store.GetNettingRunAsync(run.RunId, "company-b"));

        var proposed = Instruction(100m) with { NettingRunId = run.RunId };
        await store.AppendInstructionAsync(proposed, 0);
        await store.AppendInstructionAsync(Instruction(100m), 0);
        Assert.Equal(proposed.InstructionId, Assert.Single(await store.ListNettingRunInstructionsAsync(run.RunId, Company)).InstructionId);
        Assert.Empty(await store.ListNettingRunInstructionsAsync(run.RunId, "company-b"));
    }

    protected async Task AWriteForAnotherTenantIsRefusedCore()
    {
        var store = await OpenAsync();
        await Assert.ThrowsAsync<TenantScopeRejectedException>(() => store.AppendInstructionAsync(Instruction(1m) with { TenantId = "tenant-b" }, 0));
    }

    private IntercompanySettlementInstructionDto Instruction(decimal amount)
    {
        var side = new IntercompanySettlementSideDto(Guid.NewGuid(), Guid.NewGuid(), IntercompanyAccountRoleDto.Receivable, 1_000m, "one", "cash");
        return new(Guid.NewGuid(), Tenant, Company, _arrangement, Guid.NewGuid(), _confirmation, 3, "digest", new(2026, 6, 30), new(2026, 7, 3),
            "USD", amount, 1_000m, side, side with { Role = IntercompanyAccountRoleDto.Payable, ConfirmedSignedBalance = -1_000m }, 1,
            IntercompanySettlementStatusDto.Proposed,
            [new(Guid.NewGuid(), Guid.NewGuid(), IntercompanySettlementActionDto.Propose, null, "maker", At, null)]);
    }

    protected sealed class TenantAccessor(string? tenant) : IFundScopeTenantAccessor
    {
        public string? ResolveCallerTenant() => tenant;
    }
}

public sealed class FileIntercompanySettlementStoreTests : IntercompanySettlementStoreContract, IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "meridian-settlements-" + Guid.NewGuid().ToString("N"));

    protected override Task<IIntercompanySettlementStore> OpenAsync(string? tenant = Tenant)
        => Task.FromResult<IIntercompanySettlementStore>(new FileIntercompanySettlementStore(_directory, new TenantAccessor(tenant)));

    [Fact] public Task InstructionVersionsAppendAndReplay() => InstructionVersionsAppendAndReplayCore();
    [Fact] public Task ActiveInstructionsNeverExceedTheConfirmedAmount() => ActiveInstructionsNeverExceedTheConfirmedAmountCore();
    [Fact] public Task PermissionsAndRunsAreRetainedOnce() => PermissionsAndRunsAreRetainedOnceCore();
    [Fact] public Task AWriteForAnotherTenantIsRefused() => AWriteForAnotherTenantIsRefusedCore();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}

[Trait("Category", "Integration")]
public sealed class PostgresIntercompanySettlementStoreTests : IntercompanySettlementStoreContract, IAsyncLifetime
{
    private LedgerPostgresTestDatabase? _database;

    public async Task InitializeAsync()
    {
        if (new LedgerDatabaseFactAttribute().Skip is null)
            _database = await LedgerPostgresTestDatabase.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    protected override Task<IIntercompanySettlementStore> OpenAsync(string? tenant = Tenant)
        => Task.FromResult<IIntercompanySettlementStore>(new PostgresIntercompanySettlementStore(_database!.Options, new TenantAccessor(tenant)));

    [LedgerDatabaseFact] public Task InstructionVersionsAppendAndReplay() => InstructionVersionsAppendAndReplayCore();
    [LedgerDatabaseFact] public Task ActiveInstructionsNeverExceedTheConfirmedAmount() => ActiveInstructionsNeverExceedTheConfirmedAmountCore();
    [LedgerDatabaseFact] public Task PermissionsAndRunsAreRetainedOnce() => PermissionsAndRunsAreRetainedOnceCore();
    [LedgerDatabaseFact] public Task AWriteForAnotherTenantIsRefused() => AWriteForAnotherTenantIsRefusedCore();

    [LedgerDatabaseFact]
    public async Task RetainedRecordsCannotBeRewrittenInTheDatabase()
    {
        await InstructionVersionsAppendAndReplayCore();
        await using var connection = new Npgsql.NpgsqlConnection(_database!.Options.ConnectionString);
        await connection.OpenAsync();
        foreach (var statement in new[] { "update {0} set payload='{{}}'::jsonb", "delete from {0}", "truncate {0}" })
        {
            await using var command = new Npgsql.NpgsqlCommand(string.Format(statement,
                $"\"{_database.Options.SchemaName}\".intercompany_settlement_records"), connection);
            var refusal = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => command.ExecuteNonQueryAsync());
            Assert.Contains("append-only", refusal.MessageText);
        }
    }
}
