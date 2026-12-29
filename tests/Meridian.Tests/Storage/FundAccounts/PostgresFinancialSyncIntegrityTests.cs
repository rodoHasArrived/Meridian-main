using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Storage.FundAccounts;
using Meridian.Contracts.Plaid;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Archival;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Meridian.Application.Integrations;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFinancialSyncStoreTests
{
    [FundAccountDatabaseFact]
    public async Task ScopedExchangeThroughMonitor_BindsVaultAndAccountsAndReplaysAllRecordedStreamOutcomes()
    {
        var root = Directory.CreateTempSubdirectory("synthetic-financial-sync-").FullName;
        try
        {
            var request = await MappedAsync("bank");
            var account = request.Accounts.Single();
            var item = request.Scope.ItemId;
            var store = Store();
            var service = new PostgresFundAccountService(store);
            var repository = new FilePlaidConnectionRepository(root, new AtomicFileWriterAdapter());
            var config = new Meridian.Application.UI.ConfigStore(Path.Combine(root, "appsettings.json"));
            await config.SaveAsync(new AppConfig(DataRoot: root)
            {
                ProviderConnections = new ProviderConnectionsConfig([new ProviderConnectionConfig(
                    "connection", "plaid", "Synthetic", ExternalAccountId: "institution", TenantId: "tenant", CredentialEnvironment: "sandbox")])
            });
            var vault = new FileProviderCredentialStore(root, _ => null);
            var key = new ProviderCredentialScope("tenant", "connection", "institution", "sandbox");
            await vault.SaveScopedAsync(new("plaid", new Dictionary<string, string?> { ["ClientId"] = "synthetic", ["Secret"] = "synthetic" },
                "sandbox", "operator"), key);
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.AdminMaintenance;
            var accessor = Substitute.For<IHttpContextAccessor>();
            accessor.HttpContext.Returns(context);
            var binding = new PlaidConnectionBinding("tenant", "company", "connection", "institution", "sandbox", item,
                new Dictionary<string, Guid> { ["bank"] = account.AccountId });
            var scopes = new PlaidSyncScopeResolver(config, vault, new HttpFinancialSyncCaller(accessor), service, PlaidOptions.Default, [binding]);
            var client = Substitute.For<IPlaidClient>();
            client.ExchangePublicTokenAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-public", Arg.Any<CancellationToken>())
                .Returns((item, "synthetic-access", (string?)"request"));
            client.SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", null, Arg.Any<CancellationToken>()).Returns(R1[0]);
            client.GetBalancesForItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", item, Arg.Any<CancellationToken>())
                .Returns(new PlaidBalanceDto[] { new("bank", 100, 100, "USD", DateTimeOffset.UtcNow, true) { AccountType = "depository" } });
            var ingestion = new PlaidWorkstationService(client, repository, vault, PlaidOptions.Default,
                NullLogger<PlaidWorkstationService>.Instance, service, scopes: scopes, syncStore: store);
            var link = new PlaidAccountLinkRequest("bank", "Checking", null, null, "depository", "checking");
            var exchange = new PlaidPublicTokenExchangeRequest("synthetic-public", "institution", "Synthetic", [link], "forged");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ingestion.ExchangePublicTokenAsync(
                exchange with { Accounts = [link with { EntityId = Guid.NewGuid() }] }));
            var linked = await ingestion.ExchangePublicTokenAsync(exchange);
            linked.Accounts.Single().MeridianAccountId.Should().Be(account.AccountId);
            linked.Accounts.Single().EntityId.Should().Be(account.EntityId);
            var credentials = await vault.ReadScopedAsync("plaid", key);
            credentials!.Get(FilePlaidConnectionRepository.BuildAccessTokenKey(item)).Should().Be("synthetic-access");
            credentials.Get("ClientId").Should().Be("synthetic");
            var command = new PlaidSyncRequest(item, SyncInvestments: false, SyncIdentity: false) { CommandId = Guid.NewGuid() };
            var first = await ingestion.SyncItemAsync(command);
            first.TransactionSync!.ReceiptId.Should().NotBeNull();
            first.BalanceSnapshotsRecorded.Should().Be(1);
            var replay = await ingestion.SyncItemAsync(command);
            replay.Should().BeEquivalentTo(first);
            await client.Received(1).SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", null, Arg.Any<CancellationToken>());
            await client.Received(1).GetBalancesForItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", item, Arg.Any<CancellationToken>());
            await AssertPostedAsync(request, 2, 74.90m);
            var stored = (await store.GetBalanceHistoryAsync(account.AccountId, null, null)).Should().ContainSingle().Subject;
            // New commands that read the same bank answer keep the stored balance, with or without transactions.
            client.SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", "c1", Arg.Any<CancellationToken>()).Returns(Page("c1"));
            foreach (var transactions in new[] { true, false })
            {
                var again = await ingestion.SyncItemAsync(command with { CommandId = Guid.NewGuid(), SyncTransactions = transactions });
                again.BalanceSnapshotsRecorded.Should().Be(1);
                again.StreamOutcomes!["balances"].Should().Be(FinancialSyncStatus.Completed);
            }
            (await store.GetBalanceHistoryAsync(account.AccountId, null, null)).Should().ContainSingle()
                .Which.SnapshotId.Should().Be(stored.SnapshotId);
            context.Request.Method = "GET";
            var monitor = new FinancialSyncMonitorService(scopes, repository, store,
                (sync, recovery, ct) => ingestion.SyncGovernedAsync(sync, false, recovery, ct));
            var health = (await monitor.ConnectionsAsync(default)).Single();
            health.LastSuccessfulAt.Should().NotBeNull();
            health.CanSync.Should().BeTrue();
            (await ingestion.ListItemsAsync()).Single().TransactionsSyncIncomplete.Should().BeFalse();
            var view = await monitor.DetailAsync(item, first.TransactionSync.RunId, default);
            view.Detail.Controls.Single().Inflows.Should().Be(100m);
            view.CanRetry.Should().BeFalse();
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "different";
            (await ingestion.ListAccountsAsync(item)).Should().BeEmpty();
            (await monitor.ConnectionsAsync(default)).Should().BeEmpty();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => monitor.DetailAsync(item, first.TransactionSync.RunId, default));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [FundAccountDatabaseFact]
    public async Task HeldAttempt_RequiresExplicitRefetchAndPreservesBothAttemptsAndPendingNotifications()
    {
        var request = await MappedAsync("bank");
        var store = Store();
        var scope = request.Scope;
        var held = await ExecuteAsync(request, [Page("bad", added: [Row("payment", 5) with { Currency = "ZZZ" }])]);
        held.Status.Should().Be(FinancialSyncStatus.NeedsReview);
        (await store.EnqueueVerifiedWebhookAsync(scope, "later", default)).Should().BeTrue();
        for (var i = 0; i < 6; i++)
            (await store.ClaimTriggerAsync(scope, 0, default)).Should().BeNull();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.BeginAsync(request, new(held.RunId, held.Version, false), default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.BeginAsync(request, new(held.RunId, held.Version, false, "  "), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.BeginAsync(request, new(held.RunId, held.Version - 1, false, "Changed source"), default));
        var retry = await ExecuteAsync(request, [Page("fixed", added: [Row("payment", 5)])],
            new(held.RunId, held.Version, false, "Bank corrected currency"));
        retry.Status.Should().Be(FinancialSyncStatus.Completed);
        retry.Attempt.Should().Be(2);
        await AssertPostedAsync(request, 1, -5);
        var detail = await store.DetailAsync(new(scope, request.Accounts), held.RunId, default);
        detail!.Attempts.Select(a => a.CheckpointVersion).Should().Equal(0L, 0L);
        detail.Attempts.Last().RefetchReason.Should().Be("Bank corrected currency");
        detail.Pages.Should().HaveCount(2);
        detail.Exceptions.Single().Resolved.Should().BeTrue();
        var trigger = await store.ClaimTriggerAsync(scope, 0, default);
        trigger!.Claim.Should().Be(1);
    }

    [FundAccountDatabaseFact]
    public async Task HistoricalEvidence_CannotBeReadReplayedOrReviewedAfterDroppingOrRedirectingAnAccount()
    {
        var request = await MappedAsync("bank", "other");
        var store = Store();
        var run = await ExecuteAsync(request, [Page("first", removed: "orphan")]);
        var issue = (await store.DetailAsync(new(request.Scope, request.Accounts), run.RunId, default))!.Exceptions.Single();
        foreach (var restricted in new[] { request.Accounts.Take(1).ToArray(),
                     request.Accounts.Select(a => a with { EntityId = Guid.NewGuid() }).ToArray() })
        {
            var access = new FinancialMonitorScope(request.Scope, restricted);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.HealthAsync(access, default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.ListAsync(access, 0, 25, default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.DetailAsync(access, run.RunId, default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.DecideAsync(access, run.RunId, run.Version,
                new(issue.IssueId, FinancialReviewAction.Exclude, "operator", "Invalid claim", DateTimeOffset.UtcNow), default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.BeginAsync(request with { Accounts = restricted }, null, default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.BeginAsync(request with { Accounts = restricted },
                new(run.RunId, run.Version, true), default));
        }
    }

    [FundAccountDatabaseFact]
    public async Task FailedAttempt_CannotBeRetriedAgainstANewerPublishedCheckpoint()
    {
        var request = await MappedAsync("bank");
        var failed = await ExecuteAsync(request, [new InvalidDataException("missing page")]);
        var next = await ExecuteAsync(request with { CommandId = Guid.NewGuid() }, R1);
        next.Status.Should().Be(FinancialSyncStatus.Completed);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store().BeginAsync(request, new(failed.RunId, failed.Version, false), default));
        await AssertPostedAsync(request, 2, 74.90m);
    }

    private async Task<Guid> StatementAsync(Guid account, DateOnly date, int revision, params decimal?[] balances)
    {
        var id = Guid.NewGuid();
        var batch = new BankStatementBatchDto(id, account, date, "Bank", balances.Length,
            DateTimeOffset.UtcNow, "operator", revision, false);
        var lines = balances.Select((balance, index) => new BankStatementLineDto(Guid.NewGuid(), id, account,
            date, date, index == 0 ? 20m : -5m, "USD", "cash", "Synthetic", null, balance, index + 1)).ToArray();
        await Store().InsertBankStatementBatchAsync(batch, lines);
        return id;
    }

    [FundAccountDatabaseFact]
    public async Task IncompleteOrConflictingStatement_CannotProvideIndependentVerification()
    {
        foreach (var conflict in new[] { true, false })
        {
            var request = await MappedAsync("bank");
            var account = request.Accounts[0].AccountId;
            await StatementAsync(account, Date.AddDays(-1), 1, 100);
            await StatementAsync(account, Date, 1, 120);
            await StatementAsync(account, Date, conflict ? 1 : 2, 120, null);
            var result = await ExecuteAsync(request, [Page("final", added: [Row("incoming", -20)])]);
            result.Status.Should().Be(FinancialSyncStatus.Completed);
            result.Verification.Should().Be(FinancialVerification.Unavailable);
        }
    }

    [FundAccountDatabaseFact]
    public async Task NewStatementRevisionBeforeCommit_InvalidatesVerificationAndRequiresAFreshAssessment()
    {
        var request = await MappedAsync("bank");
        var account = request.Accounts[0].AccountId;
        await StatementAsync(account, Date.AddDays(-1), 1, 100);
        await StatementAsync(account, Date, 1, 120);
        var pages = new[] { Page("final", added: [Row("incoming", -20)]) };
        var result = await ExecuteAsync(request, pages, recheck: async _ =>
        {
            await StatementAsync(account, Date, 2, 119);
            return new MemoryStream();
        });
        result.ReceiptId.Should().BeNull();
        result.Status.Should().Be(FinancialSyncStatus.Retryable);
        (await Store().CurrentAsync(request.Scope, default)).Should().BeEmpty();
        var retried = await ExecuteAsync(request, pages, new(result.RunId, result.Version, false));
        retried.ReceiptId.Should().NotBeNull();
        retried.Verification.Should().Be(FinancialVerification.Variance);
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var detail = (await Store().DetailAsync(access, result.RunId, default))!;
        detail.Controls.Single().Variance.Should().Be(-1m);
        var variance = detail.Exceptions.Single(e => !e.Resolved);
        variance.Blocking.Should().BeFalse();
        await Store().DecideAsync(access, retried.RunId, retried.Version,
            new(variance.IssueId, FinancialReviewAction.AcknowledgeVariance, "operator", "Reconcile statement", DateTimeOffset.UtcNow), default);
        (await Store().DetailAsync(access, result.RunId, default))!.Run.Verification.Should().Be(FinancialVerification.Variance);
    }
}
