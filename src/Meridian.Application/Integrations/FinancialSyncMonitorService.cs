using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.Storage.FundAccounts;

namespace Meridian.Application.Integrations;

/// <summary>Recovery is always requested on behalf of the current operator.</summary>
public delegate Task<PlaidSyncResult> FinancialSyncRecoveryHandler(
    PlaidSyncRequest request, FinancialRecovery recovery, CancellationToken ct);

public sealed class FinancialSyncMonitorService(PlaidSyncScopeResolver scopes, IPlaidConnectionRepository repository,
    IFinancialSyncStore? store, FinancialSyncRecoveryHandler recover)
{
    private IFinancialSyncStore Store => store ??
        throw new InvalidOperationException("Durable financial storage is not configured.");

    public async Task<IReadOnlyList<FinancialConnectionSummary>> ConnectionsAsync(CancellationToken ct)
    {
        if (store is null)
            return [];
        var result = new List<FinancialConnectionSummary>();
        foreach (var binding in scopes.Bindings)
        {
            try
            {
                var access = await scopes.ResolveAsync(binding.ItemId, false, ct).ConfigureAwait(false);
                var item = await repository.GetItemAsync(binding.ItemId, ct).ConfigureAwait(false);
                if (item is null || item.PendingExternalAccountId is not null || item.Environment != access.Credentials.Environment ||
                    (item.FinancialOwnerKey is not null && item.FinancialOwnerKey != binding.Scope.Key))
                    continue;
                var health = await Store.HealthAsync(new(binding.Scope, access.Accounts), ct).ConfigureAwait(false);
                var last = (await Store.ListAsync(new(binding.Scope, access.Accounts), 0, 1, ct).ConfigureAwait(false)).FirstOrDefault();
                var connected = item.Status == PlaidItemStatusDto.Linked &&
                    !(item.ConsentExpiresAt <= DateTimeOffset.UtcNow) && !string.IsNullOrWhiteSpace(access.Read.Get(item.AccessTokenKey));
                var canSync = connected && !health.InProgress && last?.Status != FinancialSyncStatus.NeedsReview &&
                    await scopes.CanManageAsync(access, ct).ConfigureAwait(false);
                result.Add(new(binding.ItemId, item.InstitutionName, binding.ConnectionId, binding.Environment,
                    access.Accounts.Select(a => a.AccountId).ToArray(), health.LastPublishedAt, last,
                    connected ? "Linked" : "Reconnect", canSync, binding.IntervalMinutes > 0 ? health.NextDueAt : null)
                { AccountNames = access.AccountNames, Delivery = health.Delivery });
            }
            catch (UnauthorizedAccessException) { /* Other companies' bindings are invisible. */ }
        }
        return result;
    }

    public async Task<IReadOnlyList<FinancialSyncRun>> RunsAsync(string itemId, int offset, int limit, CancellationToken ct)
    {
        var access = await scopes.ResolveAsync(itemId, false, ct).ConfigureAwait(false);
        return await Store.ListAsync(new(access.Binding.Scope, access.Accounts), offset, limit, ct).ConfigureAwait(false);
    }

    public async Task<FinancialSyncRunView> DetailAsync(string itemId, Guid id, CancellationToken ct)
    {
        var access = await scopes.ResolveAsync(itemId, false, ct).ConfigureAwait(false);
        var detail = await Store.DetailAsync(new(access.Binding.Scope, access.Accounts), id, ct).ConfigureAwait(false) ??
            throw new KeyNotFoundException();
        var manage = await scopes.CanManageAsync(access, ct).ConfigureAwait(false);
        var health = await Store.HealthAsync(new(access.Binding.Scope, access.Accounts), ct).ConfigureAwait(false);
        return Describe(detail, manage, health.InProgress, detail.Attempts.LastOrDefault()?.CheckpointVersion == health.CheckpointVersion);
    }

    internal static FinancialSyncRunView Describe(FinancialRunDetail detail, bool manage, bool inProgress, bool checkpointCurrent = true)
    {
        var run = detail.Run;
        var review = run.Status == FinancialSyncStatus.NeedsReview;
        var completed = run.Status == FinancialSyncStatus.Completed;
        var retry = manage && checkpointCurrent && !inProgress && !review && !completed && run.ReceiptId is null;
        var guidance = (run.FailureCode, run.Status, run.Verification) switch
        {
            _ when !completed && !checkpointCurrent => "A newer run published this window. Inspect the latest publication.",
            (FinancialSyncOrchestrator.ConsentRequiredCode, _, _) => "In the browser, choose Sign in to bank again for this bank under Settings, Your connections. Then retry.",
            ("ownership-changed", _, _) => "Check the connection owner, credentials and bank account mappings.",
            (_, FinancialSyncStatus.NeedsReview, _) => "Review the affected source rows. Correct mappings before revalidation.",
            (_, FinancialSyncStatus.Completed, FinancialVerification.Variance) => "Published with a difference. Reconcile the bank account.",
            (_, FinancialSyncStatus.Completed, FinancialVerification.Verified) => "The original import agreed with the balances available at publication.",
            (_, FinancialSyncStatus.Completed, _) => "Published. Comparable opening and closing balances are unavailable.",
            _ when inProgress => "Synchronization is in progress. Refresh to check its status.",
            _ => "Publication did not complete. Review the failure before retrying."
        };
        var balanceWarning = detail.BalanceAssessments.Any(a => a.Control.Verification == FinancialVerification.Variance)
            ? "A current statement comparison shows a difference. Reconcile the affected bank account."
            : detail.BalanceRefreshPending ? "Bank evidence changed. Refresh shortly for current comparisons."
            : detail.BalanceAssessments.Any(a => a.Control.Verification == FinancialVerification.Unavailable)
                ? "Current balances are unverified. Check the statement windows and bank activity."
                : null;
        if (balanceWarning is not null)
            guidance = completed ? balanceWarning : $"{balanceWarning} {guidance}";
        else if (completed && detail.BalanceAssessments.Count > 0)
            guidance = "Current statement comparisons agree with booked activity.";
        var held = manage && checkpointCurrent && review && !inProgress;
        var canReview = manage && !inProgress && detail.Exceptions.Any(e => !e.Resolved &&
            ((held && e.Blocking) || (completed && e.Code == "balance-variance")));
        return new(detail, retry, held, canReview, held, guidance,
            canReview && review ? detail.Exceptions.Where(e => !e.Resolved && e.Code == "unknown-removal").Select(e => e.IssueId).ToArray() : [])
        {
            RetryableDelivery = manage && completed && !inProgress
                ? detail.FailedDeliveries.FirstOrDefault(d => d.Code is "worker-expired" or "delivery-interrupted") : null
        };
    }

    public async Task<FinancialSyncRunView> RecoverAsync(Guid id, FinancialRecoveryRequest request, bool revalidate, CancellationToken ct)
    {
        var previous = await DetailAsync(request.ItemId, id, ct).ConfigureAwait(false);
        if (request.Delivery is { } retry)
        {
            if (revalidate || request.RefetchReason is not null || previous.Detail.Run.Version != request.ExpectedVersion ||
                previous.RetryableDelivery is not { } failure || retry.AccountId != failure.AccountId ||
                retry.Currency != failure.Currency || retry.Cycle != failure.Cycle)
                throw new InvalidOperationException("Refresh before retrying delivery.");
            var access = await scopes.ResolveAsync(request.ItemId, false, ct).ConfigureAwait(false);
            if (!await scopes.CanManageAsync(access, ct).ConfigureAwait(false))
                throw PlaidSyncScopeResolver.Denied();
            await Store.RetryActivityAsync(new(access.Binding.Scope, access.Accounts), id, request.ExpectedVersion,
                retry, access.Actor, ct).ConfigureAwait(false);
            return await DetailAsync(request.ItemId, id, ct).ConfigureAwait(false);
        }
        var permitted = revalidate ? previous.CanRevalidate :
            request.RefetchReason is not null ? previous.CanRefetch : previous.CanRetry;
        if (previous.Detail.Run.Version != request.ExpectedVersion || !permitted)
            throw new InvalidOperationException("Refresh before recovery.");
        await recover(new PlaidSyncRequest(request.ItemId, SyncBalances: false, SyncInvestments: false,
            SyncIdentity: false), new(id, request.ExpectedVersion, revalidate, request.RefetchReason), ct).ConfigureAwait(false);
        return await DetailAsync(request.ItemId, id, ct).ConfigureAwait(false);
    }

    public async Task<FinancialSyncRunView> ResolveAsync(Guid issueId, FinancialResolutionRequest request, CancellationToken ct)
    {
        var access = await scopes.ResolveAsync(request.ItemId, false, ct).ConfigureAwait(false);
        if (!await scopes.CanManageAsync(access, ct).ConfigureAwait(false))
            throw PlaidSyncScopeResolver.Denied();
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        await Store.DecideAsync(new(access.Binding.Scope, access.Accounts), request.RunId, request.ExpectedVersion,
            new(issueId, request.Action, access.Actor, request.Reason.Trim(), DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
        return await DetailAsync(request.ItemId, request.RunId, ct).ConfigureAwait(false);
    }
}
