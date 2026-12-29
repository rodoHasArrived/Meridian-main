using System.Data.Common;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.DataIntegration.FinancialSync;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;

namespace Meridian.Application.Integrations;

/// <summary>Coordinates the integration and accounting adapters without a storage dependency in the provider reader.</summary>
public sealed partial class FinancialSyncOrchestrator(IFinancialSyncStore store, IFundAccountService accounts)
{
    /// <summary>The failure code of a run the bank refused until someone signs in again.</summary>
    public const string ConsentRequiredCode = "consent-required";

    public async Task<FinancialSyncRun> ExecuteAsync(FinancialSyncRequest request,
        IFinancialActivitySource source, Func<CancellationToken, Task<IDisposable>> reauthorize,
        Func<CancellationToken, Task<IReadOnlyList<AccountBalanceSnapshotDto>>>? readBalances,
        FinancialRecovery? recovery, CancellationToken ct)
    {
        if (source.Scope != request.Scope)
            throw new UnauthorizedAccessException("The activity source belongs to a different connection or account stream.");
        var claim = await store.BeginAsync(request, recovery, ct).ConfigureAwait(false);
        if (claim.Lease is null)
            return claim.Run with { IsReplay = true };
        var lease = claim.Lease;
        try
        {
            if (recovery?.Revalidate != true)
            {
                await source.ReadAsync(lease.Checkpoint, lease.Attempt,
                    (page, cancellation) => store.StageAsync(lease, page, cancellation),
                    async cancellation =>
                    {
                        lease = await store.RestartAsync(lease, cancellation).ConfigureAwait(false);
                        return lease.Attempt;
                    }, cancellation => store.RenewAsync(lease, cancellation), ct).ConfigureAwait(false);
            }
            var pages = await store.ReadStagedAsync(lease, ct).ConfigureAwait(false);
            var current = await store.CurrentAsync(request.Scope, ct).ConfigureAwait(false);
            if (lease.Checkpoint.Cursor is null && current.Count > 0)
            {
                // A controlled rebaseline cannot quietly strand a legacy booking outside provider coverage.
                var observed = pages.SelectMany(p => p.Records)
                    .Where(r => r.IssueCode is null && !string.IsNullOrWhiteSpace(r.ExternalAccountId) && !string.IsNullOrWhiteSpace(r.TransactionId))
                    .Select(r => request.Scope.SourceKey(r.ExternalAccountId, r.TransactionId)).ToHashSet(StringComparer.Ordinal);
                if (current.Any(r => r.Observation.IsPosted && !observed.Contains(r.SourceKey)))
                    throw new InvalidDataException("The initial provider snapshot omits legacy bank activity.");
            }
            var exclusions = await store.ExclusionsAsync(lease, ct).ConfigureAwait(false);
            var anchors = await ClosingEvidenceAsync(request, ct).ConfigureAwait(false);
            var plan = FinancialImportControlService.Validate(request, lease.Attempt, pages, current, anchors, exclusions);
            var assessed = await store.AssessAsync(lease, plan, ct).ConfigureAwait(false);
            if (assessed.Status == FinancialSyncStatus.NeedsReview)
                return assessed;

            var deliveries = new List<FinancialFeedDelivery>();
            foreach (var account in request.Accounts)
            {
                var summary = await accounts.GetAccountAsync(account.AccountId, ct).ConfigureAwait(false);
                if (summary is null || !summary.IsActive || summary.EntityId != account.EntityId || summary.BaseCurrency != account.Currency)
                    throw new UnauthorizedAccessException();
                var batch = FinancialFeedProjection.Prepare(summary, lease.RunId, plan.Revisions, claim.Run.StartedAt, request.Actor, request.Scope.SourceName);
                if (batch is not null)
                    deliveries.Add(batch);
            }

            IReadOnlyList<AccountBalanceSnapshotDto> balances = readBalances is null
                ? [] : await readBalances(ct).ConfigureAwait(false);
            using var authority = await reauthorize(ct).ConfigureAwait(false);
            return await store.PublishAsync(lease, plan, deliveries, balances, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException
            or InvalidDataException or JsonException or UnauthorizedAccessException or InvalidOperationException
            or DbException or IOException or OverflowException or ArgumentException)
        {
            // Resolve a lost commit response through the durable receipt. Never resubmit a financial write here.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var retained = await store.FindAsync(request.Scope, lease.RunId, cleanup.Token).ConfigureAwait(false);
            if (retained?.ReceiptId is not null)
                return retained;
            var (status, code) = Classify(ex, ct);
            var result = await store.FailAsync(lease, status, code, cleanup.Token).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                ct.ThrowIfCancellationRequested();
            return result;
        }
    }

    private static (FinancialSyncStatus, string) Classify(Exception ex, CancellationToken ct) => ex switch
    {
        OperationCanceledException when ct.IsCancellationRequested => (FinancialSyncStatus.Cancelled, "cancelled"),
        FinancialActivityReadException { Failure: FinancialReadFailure.ConsentRequired } => (FinancialSyncStatus.Blocked, ConsentRequiredCode),
        FinancialActivityReadException { Failure: FinancialReadFailure.Rejected } => (FinancialSyncStatus.Blocked, "provider-rejected"),
        FinancialActivityReadException { Failure: FinancialReadFailure.PaginationMutation } => (FinancialSyncStatus.Retryable, "pagination-mutated"),
        FinancialActivityReadException { Failure: FinancialReadFailure.RateLimited } => (FinancialSyncStatus.Retryable, "rate-limited"),
        UnauthorizedAccessException => (FinancialSyncStatus.Blocked, "ownership-changed"),
        InvalidDataException or JsonException or OverflowException => (FinancialSyncStatus.Blocked, "invalid-evidence"),
        DbException => (FinancialSyncStatus.Retryable, "storage-failure"),
        _ => (FinancialSyncStatus.Retryable, "interrupted")
    };

    private async Task<List<FinancialBalanceWindow>> ClosingEvidenceAsync(
        FinancialSyncRequest request, CancellationToken ct)
    {
        var windows = new List<FinancialBalanceWindow>();
        foreach (var account in request.Accounts)
        {
            var statements = await store.StatementAnchorsAsync(request.Scope, account, ct).ConfigureAwait(false);
            if (statements is [var closing, var opening])
                windows.Add(new(account.AccountId, account.Currency, opening.Date, opening.Balance, closing.Date,
                    closing.Balance, opening.BatchId, closing.BatchId));
        }
        return windows;
    }
}
