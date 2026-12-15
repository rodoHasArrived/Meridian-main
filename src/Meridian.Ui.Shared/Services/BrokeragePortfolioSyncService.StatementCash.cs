using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService : IBrokerStatementCashSource
{
    /// <summary>
    /// Reads the last scoped raw delivery for a previously authorized account. The cumulative
    /// activity history can span connections, and a projection can carry forward rows from an
    /// earlier attempt. Neither can establish which cash rows this broker delivery contained.
    /// </summary>
    public async Task<BrokerageStatementCashSource> ReadStatementCashAsync(
        Guid accountId, string tenantId, string companyId, string providerId, string externalAccountId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (accountId == Guid.Empty || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId)
            || string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(externalAccountId))
            throw Unavailable();

        bool SameSource(string? provider, string? account) =>
            string.Equals(provider, providerId, StringComparison.OrdinalIgnoreCase) && account == externalAccountId;

        try
        {
            var scope = await BuildPassportScopeAsync(accountId, tenantId, companyId, ct).ConfigureAwait(false);
            var projection = await LoadProjectionAsync(accountId, ct).ConfigureAwait(false);
            if (scope?.FundProfileId is null || projection?.FundAccountId != accountId
                || projection.Link is not { } observed || observed.FundAccountId != accountId
                || !SameSource(observed.ProviderId, observed.ExternalAccountId)
                || projection.AccountState is not { } state || state.FundAccountId != accountId
                || !SameSource(state.ProviderId, state.ExternalAccountId) || state.ConnectionId != observed.ConnectionId
                || state.SyncedAt != projection.SyncedAt
                || projection.AmountPassportSnapshot is not { } passport || passport.Scope != scope
                || passport.CapturedAt != projection.SyncedAt || passport.AsOf != projection.PortfolioRetrievedAt
                || projection.Status is not { IsLinked: true, IsStale: false } status
                || status.FundAccountId != accountId || !SameSource(status.ProviderId, status.ExternalAccountId)
                || status.LastAttemptedSyncAt != passport.CapturedAt || status.LastSuccessfulSyncAt != passport.CapturedAt)
                throw Unavailable();

            // Reconstruct the path from the authorized account, capture time and digest.
            // ReadPassportSnapshotAsync verifies the SHA-256 before deserializing the observation.
            var raw = await ReadPassportSnapshotAsync(accountId, passport.CapturedAt.UtcTicks, passport.ContentHash, ct)
                .ConfigureAwait(false);
            if (raw is null || raw.PassportScope != scope || raw.CapturedAt != passport.CapturedAt
                || !SameSource(raw.ProviderId, raw.ExternalAccountId)
                || raw.Portfolio is not { Account: { } account } portfolio || portfolio.RetrievedAt != passport.AsOf
                || !SameSource(account.ProviderId, account.AccountId)
                || portfolio.AccountSnapshot is { } report && !SameSource(report.ProviderId, report.AccountId)
                || raw.Activity is not { CashTransactions: not null } activity
                || !SameSource(activity.ProviderId, activity.AccountId)
                || activity.RetrievedAt == default || activity.RetrievedAt - raw.CapturedAt > MaximumProviderFutureSkew
                || activity.CashTransactions.Count != status.CashTransactionCount
                || activity.Activities?.Any(item => item is null || item.Metadata?.TryGetValue(
                    BrokerageActivityMetadataKeys.AccountId, out var named) == true && named != externalAccountId) == true)
                throw Unavailable();

            var linkId = await RequireCurrentCashLinkAsync(observed, raw.CapturedAt, activity.RetrievedAt, ct).ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();
            var captureAge = SnapshotAgeStatus(now - raw.CapturedAt);
            var activityAge = SnapshotAgeStatus(now - activity.RetrievedAt);
            if (captureAge == "blocked" || activityAge == "blocked")
                throw Unavailable();

            return new(linkId, raw.CapturedAt, passport.ContentHash, activity,
                captureAge == "stale" || activityAge == "stale");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException
            or UnauthorizedAccessException or ArgumentException)
        {
            // Storage paths and provider payloads must stay out of operator-facing errors.
            throw Unavailable();
        }

        static InvalidOperationException Unavailable() =>
            new("Verified broker cash activity is unavailable. Check the account link and run a scoped brokerage sync.");
    }

    private async Task<Guid> RequireCurrentCashLinkAsync(
        WorkstationBrokerageAccountLinkDto observed, DateTimeOffset capturedAt, DateTimeOffset retrievedAt, CancellationToken ct)
    {
        // Never seed legacy history on a read. A sync requested with explicit provider/account
        // names may stamp LinkedAt with its request time, but it cannot predate this link.
        var accountId = observed.FundAccountId;
        var history = await LoadLinkHistoryAsync(accountId, ct).ConfigureAwait(false);
        var link = await LoadLinkAsync(accountId, ct).ConfigureAwait(false);
        if (link is null || link.FundAccountId != accountId || link.ProviderId != observed.ProviderId
            || link.ExternalAccountId != observed.ExternalAccountId || link.ConnectionId != observed.ConnectionId
            || history.LastOrDefault() is not { } record || record.LinkId == Guid.Empty
            || record.SchemaVersion != BrokerageAccountLinkRecordDto.CurrentSchemaVersion
            || record.LinkId == LegacyLinkId(link) || record.EffectiveFrom == default
            || record.ProviderId != link.ProviderId || record.ExternalAccountId != link.ExternalAccountId
            || record.ConnectionId != link.ConnectionId || record.EffectiveFrom != link.LinkedAt
            || observed.LinkedAt < record.EffectiveFrom || capturedAt < record.EffectiveFrom
            || retrievedAt < record.EffectiveFrom
            || history.Count > 1 && (capturedAt == record.EffectiveFrom || retrievedAt == record.EffectiveFrom))
            throw new InvalidDataException("A current explicit brokerage link is required.");

        return record.LinkId;
    }
}
