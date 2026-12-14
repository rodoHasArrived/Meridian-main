using Meridian.Contracts.Workstation;
using Meridian.Storage.Workstation;
using Meridian.TestSupport;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

[Trait("Category", "Integration")]
public sealed class OperatorTriagePostgresTests
{
    // Integration lanes supply their disposable PostgreSQL service under the ledger variable (the
    // same rule as the rehearsal and ledger database tests). Resolving it here keeps this test on
    // that service instead of pulling its own image from a registry; without it a local
    // Testcontainers server is started, as before.
    private const string ConnectionStringVariable = "MERIDIAN_LEDGER_CONNECTION_STRING";

    [Fact]
    public async Task IndependentWritersRetainOneVersionAndRestartPreservesAuditedTenantIsolation()
    {
        await using var server = await PostgresTestServer.CreateAsync(ConnectionStringVariable);
        var options = new OperatorTriageStoreOptions
        {
            ConnectionString = server.ConnectionString,
            Schema = server.CreateSchemaName("operator_triage")
        };
        var scope = new OperatorTriageScope("tenant-a", "company-a");
        var now = DateTimeOffset.UtcNow;
        var stores = new[] { new PostgresOperatorTriageStore(options), new PostgresOperatorTriageStore(options) };
        var outcomes = await Task.WhenAll(stores.Select(async (store, index) =>
        {
            try
            {
                await store.UpdateAsync(scope, "case-1", (current, cancellationToken) => Task.FromResult(OperatorTriagePolicy.Apply(current,
                    "alice", new($"ack-{index}", OperatorTriageAction.Acknowledge, 0, "Reviewed retained evidence"),
                    OperatorWorkItemToneDto.Warning, now, false, out _)));
                return true;
            }
            catch (OperatorTriageException exception) when (exception.Status == "Conflict") { return false; }
        }));
        Assert.Single(outcomes, success => success);
        var restarted = new PostgresOperatorTriageStore(options);
        var retained = await restarted.GetAsync(scope, "case-1");
        Assert.Equal(1, retained.Version);
        Assert.Single(retained.Activity);
        Assert.Single(retained.Receipts);
        Assert.Equal(now, Assert.Single(retained.Personal).AcknowledgedAt);
        Assert.Equal(0, (await restarted.GetAsync(new("tenant-b", "company-a"), "case-1")).Version);
        Assert.Equal(0, (await restarted.GetAsync(new("tenant-a", "company-b"), "case-1")).Version);
        await Assert.ThrowsAsync<IOException>(() => restarted.UpdateAsync(scope, "case-1", (_, _) =>
            throw new IOException("Synthetic failure before committing metadata.")));
        Assert.Equal(1, (await restarted.GetAsync(scope, "case-1")).Version);
    }
}
