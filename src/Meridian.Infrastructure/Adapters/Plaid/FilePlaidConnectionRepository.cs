using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Plaid;
using Meridian.Core.IO;

namespace Meridian.Infrastructure.Adapters.Plaid;

/// <summary>
/// Persists Plaid items, accounts, sync cursors, and webhook state in files under the data root.
/// </summary>
/// <remarks>
/// Concurrency posture: item leases serialize sync and relink, and a separate exclusive
/// state-file lease protects shared checkpoint updates across workers.
/// </remarks>
public sealed partial class FilePlaidConnectionRepository : IPlaidConnectionRepository
{
    private readonly IAtomicFileWriter _atomicFileWriter;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions TransferLineJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _directory;
    private readonly string _statePath;
    private readonly string _webhookPath;
    private readonly string _transferPath;

    public FilePlaidConnectionRepository(string dataRoot, IAtomicFileWriter atomicFileWriter)
    {
        _atomicFileWriter = atomicFileWriter ?? throw new ArgumentNullException(nameof(atomicFileWriter));
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _directory = Path.Combine(Path.GetFullPath(dataRoot), "plaid");
        _statePath = Path.Combine(_directory, "connections.json");
        _webhookPath = Path.Combine(_directory, "webhooks.jsonl");
        _transferPath = Path.Combine(_directory, "transfers.jsonl");
    }

    public async Task<IReadOnlyList<PlaidItemDto>> ListItemsAsync(CancellationToken ct = default)
    {
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        return state.Items.Values.OrderBy(static item => item.InstitutionName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<PlaidItemDto?> GetItemAsync(string itemId, CancellationToken ct = default)
    {
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        return state.Items.TryGetValue(itemId, out var item) ? item : null;
    }

    public async Task<IReadOnlyList<PlaidAccountDto>> ListAccountsAsync(string? itemId = null, CancellationToken ct = default)
    {
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        return state.Accounts.Values
            .Where(account => string.IsNullOrWhiteSpace(itemId) || string.Equals(account.ItemId, itemId, StringComparison.Ordinal))
            .OrderBy(static account => account.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // The item lease spans external reads and local financial evidence writes. The shorter state lock
    // serializes replacement of the shared JSON file, including writes by workers on different items.
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    public async Task<IAsyncDisposable> AcquireItemSyncLeaseAsync(string itemId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        // Credential keys are case-insensitive; serialize colliding exchanges before credential storage.
        var key = Sha256Digest.ComputeUtf8(itemId.ToUpperInvariant());
        return await ExclusiveFileLock.AcquireAsync(Path.Combine(_directory, "sync-" + key + ".lock"), LockTimeout, ct)
            .ConfigureAwait(false);
    }

    public async Task<Guid> BeginLinkAttemptAsync(string tenantId, string companyId, string connectionId, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await MutateStateAsync(state => state.UnresolvedLinkAttempts.Add(id,
            new(tenantId, companyId, connectionId, DateTimeOffset.UtcNow)), ct).ConfigureAwait(false);
        return id;
    }

    public Task RetainExchangedItemAsync(Guid attemptId, PlaidItemDto item, IReadOnlyList<PlaidAccountDto> accounts,
        CancellationToken ct) => MutateStateAsync(state =>
    {
        if (!state.UnresolvedLinkAttempts.Remove(attemptId) || item.Status != PlaidItemStatusDto.ExchangeIncomplete ||
            item.FinancialOwnerKey is null || item.PendingExternalAccountId is null ||
            state.Items.Keys.Contains(item.ItemId, StringComparer.OrdinalIgnoreCase) ||
            state.Removals.Keys.Contains(item.ItemId, StringComparer.OrdinalIgnoreCase) ||
            accounts.Any(a => a.EntityId.HasValue || a.MeridianAccountId.HasValue))
            throw new InvalidOperationException("The Plaid exchange could not be retained. Review unresolved link attempts.");
        state.Items.Add(item.ItemId, item);
        StoreAccounts(state, item.ItemId, accounts);
    }, ct);

    public Task UpsertItemAsync(PlaidItemDto item, IReadOnlyList<PlaidAccountDto> accounts, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        return MutateStateAsync(state =>
        {
            if (item.InvestmentBindingKey is not null || item.Status == PlaidItemStatusDto.InvestmentOnly ||
                state.Items.GetValueOrDefault(item.ItemId)?.InvestmentBindingKey is not null)
                throw new InvalidOperationException("Change an investment mapping through the investment review.");
            if (state.Removals.Keys.Contains(item.ItemId, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("This Plaid item has a removal record.");
            if (state.Items.TryGetValue(item.ItemId, out var prior))
            {
                if (prior.FinancialOwnerKey is not null && prior.FinancialOwnerKey != item.FinancialOwnerKey)
                    throw new UnauthorizedAccessException("The Plaid item belongs to another financial scope.");
                if (prior.Environment != item.Environment)
                    throw new InvalidOperationException("A Plaid item cannot move between environments.");

                if (prior.PendingExternalAccountId is not null && item.Status == PlaidItemStatusDto.Linked)
                {
                    // Check under the shared state lock. A legacy item may own a bank account
                    // even if it no longer appears in the host's configured bindings.
                    var ids = accounts.Select(a => a.MeridianAccountId).ToHashSet();
                    if (prior.Status != PlaidItemStatusDto.PendingMapping || item.PendingExternalAccountId is not null ||
                        ids.Contains(null) || ids.Count != accounts.Count ||
                        state.Accounts.Values.Any(a => a.ItemId != item.ItemId && ids.Contains(a.MeridianAccountId)))
                        throw new UnauthorizedAccessException("The Plaid account mapping is unavailable.");
                }

                item = item with
                {
                    TransactionsCursor = prior.TransactionsCursor,
                    LastSyncedAt = prior.LastSyncedAt,
                    TransactionsSyncIncomplete = prior.TransactionsSyncIncomplete
                };
            }

            state.Items[item.ItemId] = item;
            StoreAccounts(state, item.ItemId, accounts);
        }, ct);
    }

    public Task UpdateAccountsAsync(string itemId, IReadOnlyList<PlaidAccountDto> accounts, CancellationToken ct = default)
        => MutateStateAsync(state =>
        {
            if (RequireItem(state, itemId).InvestmentBindingKey is not null)
                throw new UnauthorizedAccessException("Investment mappings are read-only.");
            StoreAccounts(state, itemId, accounts);
        }, ct);

    public Task UpdateConsentExpiryAsync(string itemId, DateTimeOffset expiresAt, CancellationToken ct = default)
        => MutateStateAsync(state =>
        {
            var item = RequireItem(state, itemId);
            state.Items[itemId] = item with { ConsentExpiresAt = expiresAt };
        }, ct);

    public Task RestoreItemAccessAsync(string itemId, DateTimeOffset? consentExpiresAt, CancellationToken ct = default)
        => MutateStateAsync(state =>
        {
            var item = RequireItem(state, itemId);
            if (item.PendingExternalAccountId is not null || item.InvestmentBindingKey is not null)
                throw new UnauthorizedAccessException("Approve the account mapping before renewing access.");
            state.Items[itemId] = item with
            {
                Status = PlaidItemStatusDto.Linked,
                ConsentExpiresAt = consentExpiresAt,
                LastError = null
            };
        }, ct);

    private static void StoreAccounts(PlaidRepositoryState state, string itemId, IReadOnlyList<PlaidAccountDto> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        foreach (var account in accounts)
        {
            if (!string.Equals(account.ItemId, itemId, StringComparison.Ordinal))
                throw new InvalidOperationException("A Plaid account belongs to a different item.");

            state.Accounts[AccountKey(account)] = account;
        }
    }

    private static string AccountKey(PlaidAccountDto account)
        => $"{Uri.EscapeDataString(account.ItemId)}:{Uri.EscapeDataString(account.PlaidAccountId)}";

    public Task BeginTransactionSyncAsync(string itemId, string? expectedCursor, CancellationToken ct = default)
        => MutateStateAsync(state =>
        {
            var item = RequireCursor(state, itemId, expectedCursor);
            state.Items[itemId] = item with { TransactionsSyncIncomplete = true };
        }, ct);

    public Task TouchLastSyncAsync(string itemId, DateTimeOffset syncedAt, CancellationToken ct = default)
        => MutateStateAsync(state =>
        {
            var item = RequireItem(state, itemId);
            state.Items[itemId] = item with { LastSyncedAt = syncedAt };
        }, ct);

    private static PlaidItemDto RequireItem(PlaidRepositoryState state, string itemId)
        => state.Items.TryGetValue(itemId, out var item) ? item : throw new InvalidOperationException("Plaid item is no longer linked.");

    private static PlaidItemDto RequireCursor(PlaidRepositoryState state, string itemId, string? expectedCursor)
    {
        var item = RequireItem(state, itemId);
        if (item.FinancialOwnerKey is not null)
            throw new InvalidOperationException("This item's transaction checkpoint is governed by the financial store.");
        if (!string.Equals(item.TransactionsCursor, expectedCursor, StringComparison.Ordinal))
            throw new InvalidOperationException("Plaid transaction checkpoint changed. Reload the item before retrying.");
        return item;
    }

    public async Task UpdateTransactionsCursorAsync(string itemId, string? cursor, DateTimeOffset syncedAt, CancellationToken ct = default)
    {
        await using var lease = await AcquireItemSyncLeaseAsync(itemId, ct).ConfigureAwait(false);
        await MutateStateAsync(state =>
        {
            if (state.Items.TryGetValue(itemId, out var item))
            {
                if (item.FinancialOwnerKey is not null || item.TransactionsSyncIncomplete)
                    throw new InvalidOperationException("Resume the incomplete Plaid transaction update before replacing its checkpoint.");

                state.Items[itemId] = item with { TransactionsCursor = cursor, LastSyncedAt = syncedAt, Status = PlaidItemStatusDto.Linked, LastError = null };
            }
        }, ct).ConfigureAwait(false);
    }

    public Task UpdateItemStatusAsync(
        string itemId,
        PlaidItemStatusDto status,
        string? webhookType,
        string? webhookCode,
        string? error,
        CancellationToken ct = default)
        => MutateStateAsync(state =>
        {
            if (state.Items.TryGetValue(itemId, out var item))
            {
                if (state.Removals.ContainsKey(itemId))
                    return;
                if (item.InvestmentBindingKey is not null)
                {
                    if (status is not (PlaidItemStatusDto.Revoked or PlaidItemStatusDto.RequiresUpdate or PlaidItemStatusDto.Error))
                        return;
                    state.Investments.Remove(itemId);
                }
                if (item.PendingExternalAccountId is not null && status is not (PlaidItemStatusDto.Revoked or PlaidItemStatusDto.RequiresUpdate))
                    return;
                state.Items[itemId] = item with
                {
                    Status = status,
                    LastWebhookType = webhookType,
                    LastWebhookCode = webhookCode,
                    LastError = error
                };
            }
        }, ct);

    private async Task MutateStateAsync(Action<PlaidRepositoryState> mutate, CancellationToken ct)
    {
        await using var lease = await ExclusiveFileLock.AcquireAsync(_statePath + ".lock", LockTimeout, ct).ConfigureAwait(false);
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        mutate(state);
        await WriteStateCoreAsync(state, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryAppendWebhookAsync(PlaidWebhookEventDto webhook, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        Directory.CreateDirectory(_directory);
        var seen = File.Exists(_webhookPath)
            ? await File.ReadAllLinesAsync(_webhookPath, ct).ConfigureAwait(false)
            : [];
        foreach (var line in seen)
        {
            if (line.Contains($"\"eventId\":\"{webhook.EventId}\"", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        await _atomicFileWriter.AppendLinesAsync(
            _webhookPath,
            [JsonSerializer.Serialize(webhook, JsonOptions)],
            ct).ConfigureAwait(false);
        await MutateStateAsync(state =>
        {
            if (!state.Removals.ContainsKey(webhook.ItemId) && state.Items.TryGetValue(webhook.ItemId, out var item) && IsNewAccessLoss(item, webhook))
            {
                state.Investments.Remove(webhook.ItemId);
                state.Items[webhook.ItemId] = item with
                {
                    Status = webhook.WebhookCode == "ERROR" ? PlaidItemStatusDto.Error : LossStatus(webhook.WebhookCode),
                    LastWebhookType = webhook.WebhookType,
                    LastWebhookCode = webhook.WebhookCode,
                    LastError = null
                };
            }
        }, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Whether a webhook reports a loss of access the item does not already record. A notice that needs more
    /// proof of renewal replaces one that needs less, never the reverse. No webhook restores access.
    /// </summary>
    public static bool IsNewAccessLoss(PlaidItemDto item, PlaidWebhookEventDto webhook)
        => webhook.WebhookType == "ITEM" && LossRank(webhook.WebhookCode) is > 0 and var rank
            && (item.Status == PlaidItemStatusDto.Linked || rank > LossRank(item.LastWebhookCode));

    public static PlaidItemStatusDto LossStatus(string webhookCode)
        => webhookCode is "USER_PERMISSION_REVOKED" or "USER_ACCOUNT_REVOKED" ? PlaidItemStatusDto.Revoked : PlaidItemStatusDto.RequiresUpdate;

    private static int LossRank(string? webhookCode) => webhookCode switch
    {
        "ERROR" => 1,
        "PENDING_EXPIRATION" => 2,
        "PENDING_DISCONNECT" => 3,
        "USER_ACCOUNT_REVOKED" => 4,
        "USER_PERMISSION_REVOKED" => 5,
        _ => 0
    };

    public async Task RecordTransferAsync(PlaidTransferResult result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        await using var lease = await AcquireTransferJournalLeaseAsync(ct).ConfigureAwait(false);
        await AppendTransferAsync(result, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PlaidTransferResult>> GetTransfersForPaymentAsync(
        Guid pendingPaymentId,
        CancellationToken ct = default)
    {
        await using var lease = await AcquireTransferJournalLeaseAsync(ct).ConfigureAwait(false);
        return await ReadTransfersForPaymentAsync(pendingPaymentId, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryBeginTransferAsync(PlaidTransferResult authorized, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(authorized);
        if (authorized.Status != PlaidTransferStatusDto.Authorized || authorized.PendingPaymentId is not Guid paymentId)
        {
            throw new ArgumentException(
                "A write-ahead transfer record must be Authorized and carry the Meridian payment id.",
                nameof(authorized));
        }

        await using var lease = await AcquireTransferJournalLeaseAsync(ct).ConfigureAwait(false);
        var existing = await ReadTransfersForPaymentAsync(paymentId, ct).ConfigureAwait(false);
        if (BlocksFurtherTransfers(existing))
        {
            return false;
        }

        await AppendTransferAsync(authorized, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    // Serializes the transfer journal across workers, so the duplicate check and the write-ahead
    // append in TryBeginTransferAsync are atomic.
    private Task<FileStream> AcquireTransferJournalLeaseAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_directory);
        return ExclusiveFileLock.AcquireAsync(_transferPath + ".lock", LockTimeout, ct);
    }

    private async Task AppendTransferAsync(PlaidTransferResult result, CancellationToken ct)
    {
        Directory.CreateDirectory(_directory);
        await _atomicFileWriter.AppendLinesAsync(
            _transferPath,
            [JsonSerializer.Serialize(result, TransferLineJsonOptions)],
            ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<PlaidTransferResult>> ReadTransfersForPaymentAsync(Guid pendingPaymentId, CancellationToken ct)
    {
        if (!File.Exists(_transferPath))
        {
            return [];
        }

        // Older records were written indented, so a record can span several lines. Read the file as a
        // sequence of top-level JSON values instead of line by line.
        var records = new List<PlaidTransferResult>();
        await using var stream = new FileStream(
            _transferPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            useAsync: true);
        await foreach (var record in JsonSerializer
                           .DeserializeAsyncEnumerable<PlaidTransferResult>(stream, topLevelValues: true, JsonOptions, ct)
                           .ConfigureAwait(false))
        {
            if (record?.PendingPaymentId == pendingPaymentId)
            {
                records.Add(record);
            }
        }

        return records;
    }

    public static string BuildAccessTokenKey(string itemId)
        => $"AccessToken:{itemId}";

    public static string BuildWebhookEventId(string itemId, string webhookType, string webhookCode, string payload)
    {
        var hash = Sha256Digest.ComputeUtf8(payload);
        return $"{itemId}:{webhookType}:{webhookCode}:{hash[..16]}";
    }

    private async Task<PlaidRepositoryState> ReadStateAsync(CancellationToken ct)
    {
        if (!File.Exists(_statePath))
        {
            return new PlaidRepositoryState();
        }

        await using var stream = new FileStream(_statePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var state = await JsonSerializer.DeserializeAsync<PlaidRepositoryState>(stream, JsonOptions, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The Plaid connection repository has no state.");
        // Rebuild from the recorded scope, including legacy unescaped item:account keys.
        state.Accounts = state.Accounts.Values.ToDictionary(AccountKey, StringComparer.Ordinal);
        return state;
    }

    private async Task WriteStateCoreAsync(PlaidRepositoryState state, CancellationToken ct)
    {
        Directory.CreateDirectory(_directory);
        await using var stream = new MemoryStream();
        await JsonSerializer.SerializeAsync(stream, state, JsonOptions, ct).ConfigureAwait(false);
        await _atomicFileWriter.WriteAsync(_statePath, stream.ToArray(), ct).ConfigureAwait(false);
    }

    private sealed record LinkAttempt(string TenantId, string CompanyId, string ConnectionId, DateTimeOffset StartedAt);

    private sealed class PlaidRepositoryState
    {
        public Dictionary<string, PlaidInvestmentCapture> Investments { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, RemovalRecord> Removals { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<Guid, LinkAttempt> UnresolvedLinkAttempts { get; set; } = new();
        public Dictionary<string, WindowPointer> PendingTransactions { get; set; } = new();
        public Dictionary<string, string> CompletedTransactions { get; set; } = new();
        public Dictionary<string, PlaidItemDto> Items { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, PlaidAccountDto> Accounts { get; set; } = new(StringComparer.Ordinal);
    }
}
