using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using static Meridian.Application.Integrations.ProviderIntegrationIdentityResolutionPreviewService;

namespace Meridian.Application.Integrations;

public sealed record StatementDeliveryAccount(string ScopeKey, string AccountCode, string Institution, string Currency);

/// <summary>Only projections with a review surface may leave staging. No accounting writes.</summary>
public static class ProviderStatementDelivery
{
    public const string PositionReview = "Position review";
    public const string BondReview = "Bond holding review";
    public const string CashReview = "Bank statement review";

    internal static IntegrationReviewDestinationDto? Describe(IntegrationStagingRecordDto record)
    {
        var source = record.MappedRecord;
        if (source.ValueKind != JsonValueKind.Object)
            return null;
        var digest = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            record.ConnectionId,
            record.SyncRunId,
            record.StagingRecordId,
            record.RawPayloadId,
            record.Capability,
            record.MappedRecord
        }));
        if (record.Capability is ProviderCapabilityKindDto.Holdings or ProviderCapabilityKindDto.Positions)
        {
            var bond = source.TryGetProperty("bond", out var economics) && economics.ValueKind == JsonValueKind.Object;
            var quantity = TryReadString(source, bond ? "bond.originalFace" : "quantity");
            var asOf = TryReadString(source, "asOfDate") ?? TryReadString(source, "asOf");
            return new(bond ? BondReview : PositionReview, digest, Date(asOf),
                Number(quantity, out var units) ? units.ToString(CultureInfo.InvariantCulture) : null);
        }
        if (record.Capability != ProviderCapabilityKindDto.Transactions || Cash(source) is not { } cash)
            return null;
        var key = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new[] { cash.Account, cash.TransactionId }));
        return new(CashReview, digest, cash.StatementDate, null, key);
    }

    internal static async Task<bool> HasSourceFieldsAsync(IProviderIntegrationManifestStore store,
        ProviderIntegrationSyncRunDto run, CancellationToken ct, bool retained = false)
    {
        if (!run.AuthenticatedStatementSource || run.ManifestReference is not { } reference ||
            await store.GetManifestVersionAsync(reference.ManifestId, reference.ManifestVersion, ct).ConfigureAwait(false) is not { } manifest ||
            manifest.IntegrationType is not (IntegrationTypeDto.Rest or IntegrationTypeDto.OpenApiRest) ||
            manifest.State != ProviderIntegrationActivationStateDto.Active || manifest.ApprovedAt is null ||
            string.IsNullOrWhiteSpace(manifest.ApprovedBy) || manifest.ProviderId != run.ProviderId ||
            !ProviderIntegrationManifestIdentity.Matches(reference, ProviderIntegrationManifestIdentity.Create(manifest)))
            return false;
        // After approval the retained version remains the source of truth. A later edit to the
        // connection must not reinterpret a statement or break recovery of an existing receipt.
        if (!retained && (
            await store.GetConnectionAsync(run.ConnectionId, ct).ConfigureAwait(false) is not { } connection ||
            connection.ManifestId != manifest.ManifestId || connection.ProviderId != manifest.ProviderId ||
            connection.State != ProviderIntegrationActivationStateDto.Active || string.IsNullOrWhiteSpace(connection.ApprovalEvidenceId) ||
            !connection.EnabledCapabilities.Contains(ProviderCapabilityKindDto.Transactions) ||
            await store.GetManifestAsync(manifest.ManifestId, ct).ConfigureAwait(false) is not { } active ||
            !ProviderIntegrationManifestIdentity.Matches(reference, ProviderIntegrationManifestIdentity.Create(active))))
            return false;
        string[] fields = ["providerAccountId", "providerTransactionId", "status", "transactionType", "postingDate",
            "statementDate", "amount.amount", "amount.currency", "description"];
        var mappings = manifest.FieldMappings.Where(m => m.Capability == ProviderCapabilityKindDto.Transactions)
            .ToLookup(m => m.TargetField, StringComparer.OrdinalIgnoreCase);
        return fields.All(name => mappings[name].Count() == 1 && mappings[name].Single() is
        { Required: true, DefaultValue: null, ConstantValue: null, SourcePath.Length: > 0 });
    }

    internal static async Task<bool> IsCompleteCashStatementAsync(IProviderIntegrationManifestStore store,
        string connection, string runId, IReadOnlyCollection<string> selected, StatementDeliveryAccount account, CancellationToken ct,
        bool retained = false)
    {
        var run = await store.GetSyncRunAsync(runId, ct).ConfigureAwait(false);
        if (run is not { Capability: ProviderCapabilityKindDto.Transactions, SourceSyncRunId: null } ||
            run.SyncRunId != runId || run.ConnectionId != connection)
            return false;
        if (!await HasSourceFieldsAsync(store, run, ct, retained).ConfigureAwait(false))
            return false;
        var records = await store.ListStagingRecordsAsync(runId, ct).ConfigureAwait(false);
        if (records.Count == 0 || !selected.ToHashSet(StringComparer.Ordinal).SetEquals(records.Select(r => r.StagingRecordId)) ||
            await ProviderIntegrationRunCompleteness.GetIssueAsync(store, run, records, ct).ConfigureAwait(false) is not null)
            return false;
        var rows = records.Select(r => Cash(r.MappedRecord)).OfType<Movement>().ToArray();
        return rows.Length == records.Count &&
            StatementPublicationValidation.TryTotal(rows.Select(r => r.Amount), true, out _) &&
            StatementPublicationValidation.TryTotal(rows.Select(r => r.Amount), false, out _) &&
            rows.All(r => r.Account == account.AccountCode && r.Currency == account.Currency && r.Institution == account.Institution) &&
            rows.Select(r => r.TransactionId).Distinct(StringComparer.Ordinal).Count() == rows.Length &&
            rows.Select(r => (r.Account, r.AccountId, r.StatementDate, r.Currency, r.Institution)).Distinct().Count() == 1;
    }

    /// <summary>Re-read the approved population, without trusting file contents or account claims from the browser.</summary>
    public static async Task<byte[]> ReadCashAsync(IProviderIntegrationManifestStore store, string connection,
        string handoff, Guid accountId, StatementDeliveryAccount account, CancellationToken ct)
    {
        var approved = (await store.ListReconciliationHandoffRecordsAsync(connection, ct).ConfigureAwait(false))
            .Where(r => r.HandoffId == handoff && r.Destination?.Name == CashReview).ToArray();
        var runs = approved.Select(r => r.SyncRunId).Distinct(StringComparer.Ordinal).ToArray();
        if (runs.Length != 1 || approved.Any(r => r.ConnectionId != connection || r.StatementAccountKey != account.ScopeKey ||
                string.IsNullOrWhiteSpace(r.ApprovalEvidenceId)) ||
            !await IsCompleteCashStatementAsync(store, connection, runs[0], approved.Select(r => r.StagingRecordId).ToArray(), account, ct, retained: true).ConfigureAwait(false))
            throw new InvalidDataException("Review requires one complete retained cash statement.");
        var rows = await store.ListStagingRecordsAsync(runs[0], ct).ConfigureAwait(false);
        var decisions = approved.ToDictionary(r => r.StagingRecordId, StringComparer.Ordinal);
        var movements = new List<Movement>();
        foreach (var row in rows)
        {
            if (!decisions.TryGetValue(row.StagingRecordId, out var decision) || Describe(row) != decision.Destination ||
                Cash(row.MappedRecord) is not { } cash || cash.AccountId != accountId || cash.Account != account.AccountCode ||
                cash.Currency != account.Currency || cash.Institution != account.Institution)
                throw new InvalidDataException("The approved source no longer matches this bank account.");
            movements.Add(cash);
        }
        if (movements.Count != approved.Length)
            throw new InvalidDataException("The approved row count changed.");
        var file = new StringBuilder("account,transaction_date,amount,currency,transaction_type,description,transaction_id,reference,statement_date\n");
        foreach (var m in movements.OrderBy(m => m.Posted).ThenBy(m => m.TransactionId, StringComparer.Ordinal))
        {
            string[] fields = [m.Account, Iso(m.Posted), m.Amount.ToString("0.######", CultureInfo.InvariantCulture),
                m.Currency, m.Kind, m.Description, m.TransactionId, m.TransactionId, Iso(m.StatementDate)];
            file.AppendJoin(',', fields.Select(value => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")).Append('\n');
        }
        return Encoding.UTF8.GetBytes(file.ToString());
    }

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly? Date(string? text) => DateOnly.TryParseExact(text, "yyyy-MM-dd",
        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static bool Number(string? value, out decimal result) => decimal.TryParse(value,
        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out result);

    private static Movement? Cash(JsonElement source)
    {
        string? Field(string name) => TryReadString(source, name) is { Length: > 0 and <= 250 } value &&
            !value.Any(char.IsControl) && value == value.Trim() ? value : null;
        if (!Guid.TryParse(Field("internalAccountId"), out var accountId) || accountId == Guid.Empty ||
            Field("providerAccountId") is not { } account || Field("providerTransactionId") is not { } id ||
            Field("institution") is not { } institution || Field("description") is not { } description ||
            Field("status") is not ("posted" or "booked") || Field("transactionType") is not { } kind ||
            kind is not ("deposit" or "withdrawal" or "fee" or "interest" or "transfer") ||
            Date(Field("postingDate")) is not { } posted || Date(Field("statementDate")) is not { } date || posted == default || posted > date ||
            Field("amount.currency") is not { Length: 3 } currency || !currency.All(char.IsAsciiLetterUpper) ||
            Field("amount.amount") is not { Length: <= 26 } raw || !Number(raw, out var amount) || !BankStatementLineDto.CanRetainAmount(amount) ||
            (kind == "deposit" && amount < 0) || (kind is "withdrawal" or "fee" && amount > 0))
            return null;
        return new(accountId, account, institution, id, posted, date, currency, kind, description, amount);
    }

    private sealed record Movement(Guid AccountId, string Account, string Institution, string TransactionId, DateOnly Posted,
        DateOnly StatementDate, string Currency, string Kind, string Description, decimal Amount);
}
