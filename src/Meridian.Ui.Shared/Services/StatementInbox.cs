using System.Text.Json;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Archival;

namespace Meridian.Ui.Shared.Services;

internal sealed record StatementInboxItem(string Id, string Name, string Channel, string ProfileId,
    DateTimeOffset ReceivedAt, string SourceId, string Owner, DateTimeOffset? LastModified = null, long? Length = null,
    string? RunId = null, StatementInboxRecovery? Recovery = null);

internal sealed record StatementInboxRecovery(string ReviewId, DateOnly PeriodStart, DateOnly PeriodEnd,
    string? ToleranceProfileId, IReadOnlyList<StatementImportRowDispositionDto> RowDispositions);

internal sealed record StatementInboxIntent(string Digest, StatementInboxRecovery Recovery);

internal sealed record StatementInboxView(IReadOnlyList<StatementInboxItem> Items,
    IReadOnlyList<StatementPickupStatus> Schedules);

/// <summary>
/// Immutable inputs for the existing statement preview and commit commands. Receipts are navigation
/// hints only. The canonical statement workflow owns idempotency, review versions and publication.
/// </summary>
internal sealed class StatementInbox(string root, IProviderIntegrationManifestStore? manifests)
{
    internal static string Institution(AccountSummaryDto account) =>
        !string.IsNullOrWhiteSpace(account.Institution) ? account.Institution : account.BankDetails?.BankName ?? "";

    internal static string Scope(AccountSummaryDto account, string tenant, string company) =>
        Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            StatementAccountScope.From(account, tenant, company).Key,
            account.AccountType,
            account.CustodianDetails,
            Institution = Institution(account)
        }));

    internal static StatementDeliveryAccount Binding(AccountSummaryDto account, string tenant, string company)
        => new(Scope(account, tenant, company), account.AccountCode, Institution(account), account.BaseCurrency);

    private static string Key(string key) => Sha256Digest.ComputeUtf8(key);
    private string Folder(string scope) => Path.Combine(root, "statement-inbox", scope);
    private string Index(string scope, string schedule, string label)
        => Path.Combine(Folder(scope), "files", Key(JsonSerializer.Serialize(new[] { schedule, label })) + ".json");
    private string StatusPath(string scope, string schedule) => Path.Combine(Folder(scope), "status", Key(schedule) + ".json");
    private string IntentPath(string scope, string id) => Path.Combine(Folder(scope), "intents", Key(id) + ".json");
    private string ReceiptPath(string scope, string id) => Path.Combine(Folder(scope), "receipts", Key(id) + ".json");

    internal Task<FileStream> LockAsync(string scope, CancellationToken ct) =>
        CrossProcessFileLock.AcquireAsync(Path.Combine(Folder(scope), "pickup.lock"), TimeSpan.FromSeconds(10), ct);

    internal Task<FileStream> CommitLockAsync(string scope, string id, CancellationToken ct) =>
        CrossProcessFileLock.AcquireAsync(Path.Combine(Folder(scope), "commits", Key(id) + ".lock"),
            TimeSpan.FromSeconds(10), ct);

    internal Task<StatementPickupStatus?> StatusAsync(string scope, string schedule, CancellationToken ct) =>
        ReadAsync<StatementPickupStatus>(StatusPath(scope, schedule), ct);

    internal Task RecordStatusAsync(string scope, StatementPickupStatus status, CancellationToken ct) =>
        AtomicFileWriter.WriteAsync(StatusPath(scope, status.Schedule), JsonSerializer.Serialize(status), ct);

    internal Task<StatementInboxItem?> FileAsync(string scope, string schedule, string label, CancellationToken ct) =>
        ReadAsync<StatementInboxItem>(Index(scope, schedule, label), ct);

    // Only the original period, normalized review choices and verified book can recover an interrupted commit.
    internal async Task PinAsync(string scope, string id, StatementImportCommitRequest request, CancellationToken ct)
    {
        var path = IntentPath(scope, id);
        var intent = Key(JsonSerializer.Serialize(new
        {
            request.SourceKind,
            request.PeriodStart,
            request.PeriodEnd,
            request.AccountingScope,
            request.ToleranceProfileId,
            request.ReviewId,
            Dispositions = request.RowDispositions.OrderBy(row => row.RowId, StringComparer.Ordinal),
            Digest = Sha256Digest.Compute(request.Document.Content.Span)
        }));
        if (await ReadAsync<StatementInboxIntent>(path, ct).ConfigureAwait(false) is { } previous)
        {
            if (previous.Digest != intent)
                throw new InvalidDataException("This delivery was already submitted. Recover the original review and period.");
            return;
        }
        var recovery = new StatementInboxRecovery(request.ReviewId!, request.PeriodStart, request.PeriodEnd,
            request.ToleranceProfileId, request.RowDispositions);
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(new StatementInboxIntent(intent, recovery)), ct)
            .ConfigureAwait(false);
    }

    internal Task RecordRunAsync(string scope, string id, string run, CancellationToken ct) =>
        AtomicFileWriter.WriteAsync(ReceiptPath(scope, id), JsonSerializer.Serialize(run), ct);

    internal async Task<bool> RetainAsync(string scope, StatementInboxItem item, byte[] bytes, CancellationToken ct)
    {
        if (item.Id != Sha256Digest.Compute(bytes))
            throw new InvalidDataException("Content changed during pickup.");
        var path = Path.Combine(Folder(scope), item.Id + ".csv");
        var isNew = !File.Exists(path);
        if (isNew)
            await AtomicFileWriter.WriteAsync(path, bytes, ct).ConfigureAwait(false);
        // If interrupted between the writes, a retry completes the index without replacing other evidence.
        await AtomicFileWriter.WriteAsync(Index(scope, item.SourceId, item.Name), JsonSerializer.Serialize(item), ct).ConfigureAwait(false);
        return isNew;
    }

    private static async Task<T?> ReadAsync<T>(string path, CancellationToken ct) where T : class =>
        !File.Exists(path) ? null : JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false))
            ?? throw new InvalidDataException("Incomplete statement inbox entry.");

    private static async Task<List<T>> EntriesAsync<T>(string path, CancellationToken ct) where T : class
    {
        var result = new List<T>();
        if (Directory.Exists(path))
        {
            foreach (var file in Directory.EnumerateFiles(path, "*.json"))
            {
                if (await ReadAsync<T>(file, ct).ConfigureAwait(false) is { } entry)
                    result.Add(entry);
            }
        }
        return result;
    }

    internal async Task<StatementInboxView> ListAsync(AccountSummaryDto account, string tenant, string company, CancellationToken ct)
    {
        var scope = Scope(account, tenant, company);
        var folder = Folder(scope);
        var items = await EntriesAsync<StatementInboxItem>(Path.Combine(folder, "files"), ct).ConfigureAwait(false);
        var statuses = await EntriesAsync<StatementPickupStatus>(Path.Combine(folder, "status"), ct).ConfigureAwait(false);
        if (account.AccountType == AccountTypeDto.Bank && manifests is IProviderIntegrationTenantManifestStoreFactory factory)
        {
            var store = factory.ForTenant(tenant);
            foreach (var connection in await store.ListConnectionsAsync(ct).ConfigureAwait(false))
            {
                var rows = await store.ListReconciliationHandoffRecordsAsync(connection.ConnectionId, ct).ConfigureAwait(false);
                foreach (var row in rows.Where(r => r.StatementAccountKey == scope && r.Destination?.Name == ProviderStatementDelivery.CashReview &&
                    r.ConnectionId == connection.ConnectionId && Guid.TryParse(r.InternalAccountId, out var id) && id == account.AccountId)
                    .DistinctBy(r => r.HandoffId))
                {
                    items.Add(new(row.HandoffId, row.SyncRunId, "REST", StatementBuiltInProfiles.BankCsvV1ProfileId,
                        row.RequestedAt, row.ConnectionId, row.RequestedBy));
                }
            }
        }
        var results = new List<StatementInboxItem>();
        foreach (var item in items.OrderBy(i => i.ReceivedAt).ThenBy(i => i.SourceId, StringComparer.Ordinal).DistinctBy(i => i.Id))
        {
            var run = await ReadAsync<string>(ReceiptPath(scope, item.Id), ct).ConfigureAwait(false);
            var pending = run is null ? await ReadAsync<StatementInboxIntent>(IntentPath(scope, item.Id), ct)
                .ConfigureAwait(false) : null;
            results.Add(item with { RunId = run, Recovery = pending?.Recovery });
        }
        return new(results.OrderByDescending(i => i.ReceivedAt).ToArray(), statuses);
    }

    internal async Task<StatementSourceDocument> OpenAsync(AccountSummaryDto account, string tenant, string company,
        string delivery, CancellationToken ct)
    {
        var binding = Binding(account, tenant, company);
        var entry = (await ListAsync(account, tenant, company, ct).ConfigureAwait(false)).Items.SingleOrDefault(i => i.Id == delivery)
            ?? throw new InvalidDataException("This delivery is unavailable for this account.");
        byte[] bytes;
        if (entry.Channel == "REST" && manifests is IProviderIntegrationTenantManifestStoreFactory factory)
        {
            bytes = await ProviderStatementDelivery.ReadCashAsync(factory.ForTenant(tenant), entry.SourceId, delivery, account.AccountId,
                binding, ct).ConfigureAwait(false);
        }
        else
        {
            if (!Sha256Digest.IsCanonical(delivery))
                throw new InvalidDataException("Unknown statement file.");
            var path = Path.Combine(Folder(binding.ScopeKey), delivery + ".csv");
            if (new FileInfo(path).Length > StatementIngressLimits.Default.MaxDocumentBytes)
                throw new InvalidDataException("File exceeds the statement limit.");
            bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (Sha256Digest.Compute(bytes) != delivery)
                throw new InvalidDataException("Statement contents changed.");
        }
        if (bytes.Length == 0 || bytes.Length > StatementIngressLimits.Default.MaxDocumentBytes)
            throw new InvalidDataException("Invalid statement length.");
        return new($"delivery-{Key(delivery)}.csv", bytes, entry.ProfileId, account.AccountCode)
        {
            ExpectedBankCurrency = account.AccountType == AccountTypeDto.Bank ? account.BaseCurrency : null
        };
    }
}
