using FluentAssertions;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Plaid;
using Meridian.Storage.FundAccounts;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFinancialSyncStoreTests
{
    [FundAccountDatabaseFact]
    public async Task MigrationReceipt_IsRepeatableAndCannotBeReplacedByAnUnverifiedCursor()
    {
        var request = await MappedAsync("bank");
        var digest = Sha256Digest.ComputeUtf8("synthetic receipt");
        var store = Store();
        (await store.HasBaselineAsync(request.Scope, default)).Should().BeFalse();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.EstablishBaselineAsync(request, [], "file-only", "Rebaseline", digest, default));
        await store.EstablishBaselineAsync(request, [], "verified", "VerifiedHistory", digest, default);
        await Store().EstablishBaselineAsync(request, [], "verified", "VerifiedHistory", digest, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.EstablishBaselineAsync(request, [], "changed", "VerifiedHistory", Sha256Digest.ComputeUtf8("other"), default));
        (await Store().HasBaselineAsync(request.Scope, default)).Should().BeTrue();
        var next = await store.BeginAsync(request, null, default);
        next.Lease!.Checkpoint.Cursor.Should().Be("verified");
    }

    [FundAccountDatabaseFact]
    public async Task DuplicateWebhooksAndSchedules_AreClaimedOnlyOnceAcrossWorkers()
    {
        var scope = Request().Scope;
        var store = Store();
        (await store.EnqueueVerifiedWebhookAsync(scope, "event", default)).Should().BeTrue();
        (await Store().EnqueueVerifiedWebhookAsync(scope, "event", default)).Should().BeFalse();
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Store().ClaimTriggerAsync(scope, 0, default)));
        var claim = results.Single(r => r is not null)!;
        await store.FinishTriggerAsync(scope, claim, false, default);
        (await Store().EnqueueVerifiedWebhookAsync(scope, "event", default)).Should().BeFalse();
        var schedule = await Store().ClaimTriggerAsync(scope, 15, default);
        schedule.Should().NotBeNull();
        (await Store().ClaimTriggerAsync(scope, 15, default)).Should().BeNull();
        await store.FinishTriggerAsync(scope, schedule!, true, default);
        (await Store().ClaimTriggerAsync(scope, 15, default)).Should().BeNull();
    }

    [FundAccountDatabaseFact]
    public async Task CorrectingMapping_RevalidatesRetainedRowsWithoutAnotherProviderRead()
    {
        var all = await MappedAsync("bank", "other");
        var request = all with { Accounts = [all.Accounts[0]] };
        var row = Row("deposit", -5) with { PlaidAccountId = "other" };
        var review = await ExecuteAsync(request, [Page("updated", added: [Row("charge", 10), row])]);
        review.Status.Should().Be(FinancialSyncStatus.NeedsReview);
        review.Counts.Quarantined.Should().Be(1);
        await AssertPostedAsync(request, 0, 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store().BeginAsync(request with { CommandId = Guid.NewGuid() }, null, default));
        var complete = await ExecuteAsync(all with { BindingVersion = "v2" }, [], new(review.RunId, review.Version, true));
        complete.Status.Should().Be(FinancialSyncStatus.Completed);
        complete.Counts.Posted.Should().Be(2);
        await AssertPostedAsync(all, 1, -10);
        (await Store().GetBankStatementLinesAsync(all.Accounts[1].AccountId, null, null)).Single().Amount.Should().Be(5);
    }
}
