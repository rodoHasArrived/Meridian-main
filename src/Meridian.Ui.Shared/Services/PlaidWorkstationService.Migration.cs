using Meridian.Application.Integrations;
using System.Text.Json;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Plaid;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.Storage.FundAccounts;

namespace Meridian.Ui.Shared.Services;

public sealed partial class PlaidWorkstationService
{
    private async Task<PlaidItemDto> EnsureBaselineAsync(FinancialSyncRequest command, PlaidScopedAccess access,
        PlaidItemDto item, IReadOnlyList<PlaidAccountDto> accounts, bool background, CancellationToken ct)
    {
        var scope = command.Scope;
        var store = _syncStore!;
        if (!await store.HasBaselineAsync(scope, ct).ConfigureAwait(false))
        {
            var windows = _repository is FilePlaidConnectionRepository file
                ? await file.ReadCompletedWindowsAsync(item.ItemId, ct).ConfigureAwait(false) : [];
            var complete = !item.TransactionsSyncIncomplete && windows.Count > 0 && windows[0].StartCursor is null
                && item.TransactionsCursor == windows[^1].NextCursor;
            var fresh = !item.TransactionsSyncIncomplete && windows.Count == 0 && item.TransactionsCursor is null;
            var baseline = new Dictionary<string, FinancialTransactionRevision>(StringComparer.Ordinal);
            var allLinks = await _repository.ListAccountsAsync(ct: ct).ConfigureAwait(false);
            foreach (var target in command.Accounts)
            {
                if (allLinks.Any(link => link.MeridianAccountId == target.AccountId &&
                    (link.ItemId != item.ItemId || link.PlaidAccountId != target.ExternalAccountId)))
                    throw new InvalidOperationException("Legacy account ownership is ambiguous.");
                var lines = await _fundAccountService!.GetBankStatementLinesAsync(target.AccountId, ct: ct).ConfigureAwait(false);
                foreach (var line in lines.Where(l => l.IsTransactionFeed == true))
                {
                    if (store is not IFundAccountStore ledger)
                        throw new InvalidOperationException("Bank delivery provenance cannot be verified.");
                    var batch = await ledger.GetBankStatementBatchAsync(target.AccountId, line.BatchId, ct).ConfigureAwait(false);
                    if (batch?.BankName != "Plaid")
                        continue;
                    if (batch.IsTransactionFeed != true || string.IsNullOrWhiteSpace(line.Reference) || line.Currency != target.Currency ||
                        (line.LineId != ScopedIdentity("line", item.ItemId, target.ExternalAccountId, target.AccountId, line.Reference) &&
                         line.LineId != DeterministicGuid($"plaid-bank-line:{line.Reference}")))
                        throw new InvalidOperationException("Ambiguous Plaid transaction lineage requires review.");
                    var key = scope.SourceKey(target.ExternalAccountId, line.Reference);
                    var observed = new FinancialObservation(target.ExternalAccountId, line.Reference, FinancialOperation.Added,
                        line.TransactionDate, null, -line.Amount, line.Currency, false, Description: line.Description, Kind: line.TransactionType);
                    if (!baseline.TryAdd(key, new(key, target.AccountId, 1, observed, line.LineId, null, 0)))
                        throw new InvalidOperationException("Several retained lines share the same provider identity.");
                    fresh = false;
                }
            }

            var verified = complete ? VerifyHistory(scope, command.Accounts, windows, baseline) : null;
            if (!fresh && verified is null && !access.Binding.AllowRebaseline)
                throw new InvalidOperationException("The legacy cursor lacks complete coverage. Review the source history and authorize a rebaseline.");
            var decision = fresh ? "Fresh" : verified is null ? "Rebaseline" : "VerifiedHistory";
            var rows = (verified ?? baseline).Values.OrderBy(r => r.SourceKey, StringComparer.Ordinal).ToArray();
            var digest = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { scope.Key, item.TransactionsCursor, decision, rows }));
            using var authority = await _scopes!.RecheckAsync(access, background, ct).ConfigureAwait(false);
            await store.EstablishBaselineAsync(command, rows, verified is null ? null : item.TransactionsCursor, decision, digest, ct)
                .ConfigureAwait(false);
        }
        // Idempotent completion after a crash between the database receipt and the file ownership marker.
        if (item.FinancialOwnerKey is null)
        {
            item = item with { FinancialOwnerKey = scope.Key };
            await _repository.UpsertItemAsync(item, accounts, ct).ConfigureAwait(false);
        }
        return item;
    }

    private static Dictionary<string, FinancialTransactionRevision>? VerifyHistory(FinancialSyncScope scope,
        IReadOnlyList<FinancialAccountBinding> targets, IReadOnlyList<PlaidTransactionSyncWindow> windows,
        Dictionary<string, FinancialTransactionRevision> baseline)
    {
        var expected = new Dictionary<string, FinancialTransactionRevision>(StringComparer.Ordinal);
        foreach (var window in windows)
        {
            foreach (var (external, rows) in CollectTransactionChanges(window.Pages))
            {
                var target = targets.SingleOrDefault(a => a.ExternalAccountId == external);
                if (target is null || !window.AccountBindings.TryGetValue(external, out var id) || id != target.AccountId)
                    return null;
                foreach (var (transactionId, row) in rows)
                {
                    var key = scope.SourceKey(external, transactionId);
                    var observed = row is null ? new FinancialObservation(external, transactionId, FinancialOperation.Removed) :
                        new FinancialObservation(external, transactionId, FinancialOperation.Added, row.Date, row.AuthorizedDate,
                            row.Amount, row.Currency, row.Pending, row.PendingTransactionId, row.MerchantName ?? row.Name,
                            row.TransactionType ?? row.PaymentChannel);
                    var lineId = baseline.GetValueOrDefault(key)?.LineId ??
                        ScopedIdentity("line", scope.ItemId, external, id, transactionId);
                    expected[key] = new(key, id, 1, observed, lineId, null, 0);
                }
            }
        }
        var effective = expected.Values.Where(r => r.Observation.IsPosted).ToArray();
        if (effective.Length != baseline.Count || effective.Any(r => !baseline.TryGetValue(r.SourceKey, out var actual) ||
            r.Observation.ProviderAmount != actual.Observation.ProviderAmount || r.Observation.BookingDate != actual.Observation.BookingDate ||
            r.Observation.Currency != actual.Observation.Currency))
            return null;
        return expected;
    }
}
