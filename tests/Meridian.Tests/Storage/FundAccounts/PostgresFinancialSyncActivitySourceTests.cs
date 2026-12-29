using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.DataIntegration.FinancialSync;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Tests.Contracts;
using Meridian.Storage.FundAccounts;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFinancialSyncStoreTests
{
    [FundAccountDatabaseFact]
    public async Task Alternate_source_is_scoped_and_publishes_its_own_evidence_once()
    {
        var mapped = await MappedAsync("other-bank");
        var request = mapped with { Scope = mapped.Scope with { ProviderId = "example-bank" } };
        var store = Store();
        var service = new FinancialSyncOrchestrator(store, new PostgresFundAccountService(store));
        var source = new ExampleActivitySource(request.Scope);
        Task<FinancialSyncRun> Run(FinancialSyncRequest command) => service.ExecuteAsync(command,
            source, _ => Task.FromResult<IDisposable>(new MemoryStream()), null, null, default);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run(mapped));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Run(request with { Scope = request.Scope with { TenantId = "elsewhere" } }));
        source.Reads.Should().Be(0);
        var run = await Run(request);
        run.Status.Should().Be(FinancialSyncStatus.Completed, run.FailureCode ?? "expected a receipt");
        run.PageCount.Should().Be(2);
        run.Counts.Pending.Should().Be(1);
        await AssertPostedAsync(request, 1, -12.34m);
        var replay = await Run(request);
        replay.IsReplay.Should().BeTrue();
        replay.ReceiptId.Should().Be(run.ReceiptId);
        source.Reads.Should().Be(1);
        (await store.CurrentAsync(mapped.Scope, default)).Should().BeEmpty();

        var delivery = new ExampleDelivery(request);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => FinancialActivityDispatcher.DeliverAsync(
            store, delivery, mapped.Scope, default));
        (await FinancialActivityDispatcher.DeliverAsync(store, delivery, request.Scope, default)).Should().Be(1);
        (await FinancialActivityDispatcher.DeliverAsync(store, delivery, request.Scope, default)).Should().Be(0);
    }

    private sealed class ExampleDelivery(FinancialSyncRequest request) : IFinancialActivityDelivery
    {
        public IReadOnlyList<FinancialSyncScope> Streams => [request.Scope];
        public Task<FinancialMonitorScope> ResolveDeliveryAsync(FinancialSyncScope stream, CancellationToken ct) =>
            Task.FromResult(new FinancialMonitorScope(request.Scope, request.Accounts));
    }

    private sealed class ExampleActivitySource(FinancialSyncScope scope) : IFinancialActivitySource
    {
        public int Reads { get; private set; }
        public FinancialSyncScope Scope => scope;

        public async Task ReadAsync(FinancialSyncCheckpoint checkpoint, int attempt,
            Func<FinancialSyncPage, CancellationToken, Task> stage,
            Func<CancellationToken, Task<int>> restart,
            Func<CancellationToken, Task> renew, CancellationToken ct)
        {
            Reads++;
            checkpoint.Cursor.Should().BeNull();
            await renew(ct);
            var booked = new FinancialObservation("other-bank", "payment", FinancialOperation.Added,
                FinancialSyncFixtures.Date, ProviderAmount: 12.34m, Currency: "USD", Pending: false, Description: "Fee", Kind: "Fee");
            await stage(FinancialSyncPage.Create(attempt, 1, "first", true, [booked], "first-page"), ct);
            await renew(ct);
            await stage(FinancialSyncPage.Create(attempt, 2, "second", false,
                [booked with { TransactionId = "hold", Pending = true }], "complete"), ct);
        }
    }
}
