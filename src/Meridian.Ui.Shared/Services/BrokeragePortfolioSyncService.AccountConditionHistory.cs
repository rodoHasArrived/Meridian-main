using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
    /// <summary>
    /// What changed in each visible linked broker account's reported permissions, restrictions and
    /// margin condition between retained syncs. Read from retained history for each account's
    /// current link; no broker is contacted.
    /// </summary>
    public async Task<BrokerAccountChangeLogDto> GetAccountChangeLogAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        DateTimeOffset generatedAt,
        CancellationToken ct = default)
    {
        // The same visibility and active-link rules as the reported-state read: an account the
        // caller cannot see, or a view left by a replaced link, contributes no history.
        var states = await GetReportedAccountStatesAsync(authorizeFundAccounts, ct).ConfigureAwait(false);
        var sources = new List<BrokerAccountConditionSource>(states.Count);
        foreach (var state in states)
        {
            ct.ThrowIfCancellationRequested();
            var (history, readable) = await TryLoadAccountConditionHistoryAsync(state, ct).ConfigureAwait(false);
            sources.Add(new BrokerAccountConditionSource(state, history, readable));
        }

        return BrokerAccountStateChanges.BuildLog(sources, generatedAt);
    }

    /// <summary>
    /// Adds the account report this sync read to the link's condition history. The history is
    /// supplementary evidence: a failure to read or write it is logged and never fails the sync or
    /// alters the projection.
    /// </summary>
    private async Task AppendAccountConditionAsync(BrokerReportedAccountStateDto? state, CancellationToken ct)
    {
        if (state?.ReportedAt is null)
            return;

        try
        {
            var (existing, readable) = await TryLoadAccountConditionHistoryAsync(state, ct).ConfigureAwait(false);
            if (!readable)
            {
                // Never overwrite a history that could not be read: it may still be recoverable.
                return;
            }

            if (BrokerAccountStateChanges.Append(existing, state) is { } updated)
                await WriteJsonAsync(BuildAccountConditionHistoryPath(state), updated, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                "Broker account condition history could not be updated; the sync projection is unaffected. Failure type {FailureType}",
                ex.GetType().Name);
        }
    }

    private async Task<(BrokerAccountConditionHistory? History, bool Readable)> TryLoadAccountConditionHistoryAsync(
        BrokerReportedAccountStateDto account, CancellationToken ct)
    {
        var path = BuildAccountConditionHistoryPath(account);
        if (!File.Exists(path))
            return (null, true);

        try
        {
            await using var stream = File.OpenRead(path);
            var history = await JsonSerializer
                .DeserializeAsync<BrokerAccountConditionHistory>(stream, JsonOptions, ct)
                .ConfigureAwait(false);
            return history is not null && ConditionHistoryIsFor(history, account) && ConditionsAreOrdered(history)
                ? (history, true)
                : (null, false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                "Broker account condition history could not be read. Failure type {FailureType}", ex.GetType().Name);
            return (null, false);
        }
    }

    // A history filed under one link that names another is evidence for neither.
    private static bool ConditionHistoryIsFor(BrokerAccountConditionHistory history, BrokerReportedAccountStateDto account)
        => history.FundAccountId == account.FundAccountId
            && SameProvider(history.ProviderId, account.ProviderId)
            && history.ExternalAccountId == account.ExternalAccountId
            && history.ConnectionId == account.ConnectionId
            && history.LinkId == account.LinkId
            && string.Equals(history.Environment?.Trim(), account.Environment?.Trim(), StringComparison.Ordinal);

    private static bool ConditionsAreOrdered(BrokerAccountConditionHistory history)
    {
        if (history.Conditions is null)
            return false;
        DateTimeOffset? confirmed = null;
        foreach (var condition in history.Conditions)
        {
            if (condition?.State?.ReportedAt is not { } reportedAt
                || condition.State.FundAccountId != history.FundAccountId
                || condition.LastConfirmedAt < reportedAt
                || (confirmed is { } earlier && reportedAt <= earlier))
            {
                return false;
            }
            confirmed = condition.LastConfirmedAt;
        }
        return true;
    }

    /// <summary>
    /// One file per fund account and link, so replacing a link starts a new history and leaves the
    /// replaced link's history on disk as retained evidence.
    /// </summary>
    private string BuildAccountConditionHistoryPath(BrokerReportedAccountStateDto account)
        => Path.Combine(_options.RootDirectory, "account-condition-history",
            account.FundAccountId.ToString("N"), $"{AccountLinkKey(account)}.json");

    /// <summary>The name evidence for one link is filed under. Retained files depend on it, so it must not change.</summary>
    private static string AccountLinkKey(BrokerReportedAccountStateDto account)
        => account.LinkId is { } linkId
            ? linkId.ToString("N")
            : "unkeyed-" + Sha256Digest.ComputeUtf8(string.Join('\n',
                account.ProviderId?.Trim().ToLowerInvariant(), account.ExternalAccountId,
                account.ConnectionId, account.Environment?.Trim()))[..32];
}
