using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Meridian.Core.ReferenceData;

namespace Meridian.Ui.Shared.Services;

public sealed partial class PlaidWorkstationService
{
    private async Task<int> SyncTransactionWindowAsync(
        PlaidItemDto item, IReadOnlyList<PlaidAccountDto> accounts, PlaidClientCredentials credentials,
        string accessToken, string actor, CancellationToken ct)
    {
        var fundAccounts = _fundAccountService
            ?? throw new InvalidOperationException("Transaction sync requires a fund account evidence store.");
        var links = accounts.Where(account => account.ItemId == item.ItemId)
            .ToDictionary(account => account.PlaidAccountId, StringComparer.Ordinal);
        var window = await _repository.GetPendingTransactionsAsync(item.ItemId, ct).ConfigureAwait(false);
        var isNew = window is null;
        if (window is null)
        {
            var pages = await ReadTransactionPagesAsync(credentials, accessToken, item.TransactionsCursor, ct).ConfigureAwait(false);
            var bindings = links.Values.Where(account => account.MeridianAccountId.HasValue)
                .ToDictionary(account => account.PlaidAccountId, account => account.MeridianAccountId!.Value, StringComparer.Ordinal);
            window = new PlaidTransactionSyncWindow(item.TransactionsCursor, pages[^1].NextCursor!, pages, bindings, DateTimeOffset.UtcNow);
        }

        if (window.StartCursor != item.TransactionsCursor)
            throw new InvalidOperationException("The retained Plaid update does not start at the committed cursor.");

        var changes = CollectTransactionChanges(window.Pages);
        var boundAccounts = changes.Count == 0 ? [] : await _repository.ListAccountsAsync(ct: ct).ConfigureAwait(false);
        foreach (var accountId in changes.Keys)
        {
            if (!links.TryGetValue(accountId, out var link) || link.MeridianAccountId is not Guid internalId
                || !window.AccountBindings.TryGetValue(accountId, out var stagedId) || stagedId != internalId)
                throw new InvalidOperationException("A Plaid transaction has no matching fund account binding. Review the item before retrying.");

            var target = await fundAccounts.GetAccountAsync(internalId, ct).ConfigureAwait(false);
            if (target is null || (link.EntityId.HasValue && target.EntityId != link.EntityId))
                throw new InvalidOperationException("The linked fund account is unavailable in the expected entity.");

            // Older importers did not persist external account identity on the line. When multiple
            // connections target the same book, an existing legacy row cannot be attributed safely.
            if (boundAccounts.Any(other => other.MeridianAccountId == internalId &&
                (other.ItemId != item.ItemId || other.PlaidAccountId != accountId)))
            {
                var legacyIds = changes[accountId].Keys.Select(id => DeterministicGuid($"plaid-bank-line:{id}")).ToHashSet();
                var retained = await fundAccounts.GetBankStatementLinesAsync(internalId, ct: ct).ConfigureAwait(false);
                if (retained.Any(line => line.IsTransactionFeed == true && legacyIds.Contains(line.LineId)))
                    throw new InvalidOperationException("A legacy feed row has ambiguous ownership across Plaid account bindings. Review the mapping before retrying.");
            }
        }

        if (isNew && (changes.Count != 0 || window.NextCursor != item.TransactionsCursor))
            await _repository.StageTransactionsAsync(item.ItemId, item.TransactionsCursor, window, ct).ConfigureAwait(false);

        var count = 0;
        foreach (var (externalId, observations) in changes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var accountId = window.AccountBindings[externalId];
            var batchId = ScopedIdentity("batch", item.ItemId, externalId, accountId, window.StartCursor, window.NextCursor);
            var lines = new List<BankStatementLineDto>();
            var removed = new HashSet<Guid>();
            foreach (var (transactionId, transaction) in observations.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var lineId = ScopedIdentity("line", item.ItemId, externalId, accountId, transactionId);
                // The original importer keyed rows by transaction id alone. Removal is constrained
                // by the store to the target account and Plaid feed; statement evidence is immutable.
                removed.Add(DeterministicGuid($"plaid-bank-line:{transactionId}"));
                if (transaction is null || transaction.Pending)
                {
                    removed.Add(lineId);
                    continue;
                }

                lines.Add(new BankStatementLineDto(
                    lineId, batchId, accountId, transaction.Date, transaction.Date,
                    -transaction.Amount, transaction.Currency, transaction.TransactionType ?? transaction.PaymentChannel ?? "PlaidTransaction",
                    transaction.MerchantName ?? transaction.Name, transactionId, ClosingBalance: null));
            }

            var deliveryDate = lines.Count == 0 ? DateOnly.FromDateTime(window.ObservedAt.UtcDateTime) : lines.Max(line => line.StatementDate);
            await fundAccounts.IngestBankStatementAsync(new IngestBankStatementRequest(
                batchId, accountId, deliveryDate, "Plaid", "Plaid transactions/sync", lines, actor,
                IsBackfill: true, IsTransactionFeed: true, RemovedFeedLineIds: removed.Order().ToArray()), ct).ConfigureAwait(false);
            count += lines.Count;
        }

        await _repository.CommitTransactionSyncAsync(item.ItemId, item.TransactionsCursor, window.NextCursor, DateTimeOffset.UtcNow, ct)
            .ConfigureAwait(false);
        return count;
    }

    private async Task<List<PlaidTransactionsSyncResult>> ReadTransactionPagesAsync(
        PlaidClientCredentials credentials, string token, string? startCursor, CancellationToken ct)
    {
        var pages = new List<PlaidTransactionsSyncResult>();
        var visited = new HashSet<string?>(StringComparer.Ordinal) { startCursor };
        var cursor = startCursor;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await _client.SyncTransactionsAsync(credentials, token, cursor, ct).ConfigureAwait(false);
            if (page is null || page.Added is null || page.Modified is null || page.Removed is null || page.RemovedTransactionIds is null)
                throw new InvalidDataException("Plaid returned an incomplete transaction page.");
            if (page.NextCursor == string.Empty && !page.HasMore && pages.Count == 0 && string.IsNullOrEmpty(startCursor)
                && page.Added.Count == 0 && page.Modified.Count == 0 && page.RemovedTransactionIds.Count == 0 && page.Removed.Count == 0)
                throw new InvalidOperationException("Plaid transactions are not ready. Retry after an updates-available notification.");

            var unchanged = !page.HasMore && page.NextCursor == cursor
                && page.Added.Count == 0 && page.Modified.Count == 0 && page.RemovedTransactionIds.Count == 0 && page.Removed.Count == 0;
            if (string.IsNullOrWhiteSpace(page.NextCursor) || (!unchanged && !visited.Add(page.NextCursor)))
                throw new InvalidDataException("Plaid returned an invalid or repeated transaction cursor.");
            pages.Add(page);
            if (!page.HasMore)
                return pages;
            cursor = page.NextCursor;
        }
    }

    private static Dictionary<string, Dictionary<string, PlaidTransactionDto?>> CollectTransactionChanges(
        IReadOnlyList<PlaidTransactionsSyncResult> pages)
    {
        var changes = new Dictionary<string, Dictionary<string, PlaidTransactionDto?>>(StringComparer.Ordinal);
        void Observe(string account, string id, PlaidTransactionDto? value)
        {
            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(id))
                throw new InvalidDataException("A Plaid transaction observation lacks an account or transaction id.");
            if (!changes.TryGetValue(account, out var entries))
                changes[account] = entries = new(StringComparer.Ordinal);
            entries[id] = value;
        }

        foreach (var page in pages)
        {
            if (page.Removed.Any(row => row is null))
                throw new InvalidDataException("A Plaid removal observation is missing.");
            if (page.RemovedTransactionIds.Count != 0 &&
                !page.RemovedTransactionIds.Order(StringComparer.Ordinal).SequenceEqual(
                    page.Removed.Select(row => row.TransactionId).Order(StringComparer.Ordinal), StringComparer.Ordinal))
                throw new InvalidDataException("Plaid removals require an explicit account for every transaction.");
            foreach (var row in page.Added.Concat(page.Modified))
            {
                if (row is null || !CurrencyCodeCatalog.TryNormalizeRecognized(row.Currency, out var currency) || row.Date == default)
                    throw new InvalidDataException("A Plaid transaction lacks a recognized currency or booking date.");
                if (!row.Pending && !BankStatementLineDto.CanRetainAmount(row.Amount))
                    throw new InvalidDataException("A booked Plaid transaction exceeds bank statement amount precision.");
                Observe(row.PlaidAccountId, row.TransactionId, row with { Currency = currency });
            }
            foreach (var row in page.Removed)
                Observe(row.PlaidAccountId, row.TransactionId, null);
        }
        return changes;
    }

    private static Guid ScopedIdentity(string kind, string item, string account, Guid target, params string?[] components) =>
        DeterministicGuid(JsonSerializer.Serialize(new { source = "Plaid", kind, item, account, target, components }));
}
