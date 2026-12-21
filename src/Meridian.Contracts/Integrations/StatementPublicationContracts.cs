using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Integrations;

/// <summary>Admission is account-scoped, across all authorized file channels. No provider cursor is involved.</summary>
public sealed record StatementAccountScope(
    string TenantId, string CompanyId, Guid AccountId, Guid? EntityId, string Currency, string AccountBindingDigest)
{
    public static StatementAccountScope From(AccountSummaryDto account, string tenant, string company)
    {
        var details = account.BankDetails;
        var digest = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            account.FundId,
            account.AccountCode,
            Number = details?.AccountNumber,
            Iban = details?.Iban,
            Routing = details?.RoutingNumber,
            SortCode = details?.SortCode,
            Bic = details?.BicSwift
        }));
        return new(tenant, company, account.AccountId, account.EntityId, account.BaseCurrency, digest);
    }

    [JsonIgnore]
    public string Key
    {
        get
        {
            if (AccountId == Guid.Empty || EntityId == Guid.Empty || AccountBindingDigest is not { Length: 64 } ||
                Currency is not { Length: 3 } ||
                Currency.Any(c => c is < 'A' or > 'Z') ||
                new[] { TenantId, CompanyId }.Any(s => string.IsNullOrWhiteSpace(s) ||
                    s != s.Trim() || s.Equals("all", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("An explicit statement account, company, tenant and currency are required.");
            return Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(this));
        }
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<StatementPublicationStatus>))]
public enum StatementPublicationStatus { Staged, ReviewOnly, Retryable, Published, Conflict }

[JsonConverter(typeof(JsonStringEnumConverter<StatementSourceOutcome>))]
public enum StatementSourceOutcome { Movement, Balance, Duplicate, Quarantined, Excluded }

/// <summary>One record per source row, including rows that do not contribute cash.</summary>
public sealed record StatementPublicationRow(
    int Ordinal, StatementSourceOutcome Outcome, string RowDigest,
    BankStatementLineDto? Line = null, string? ExternalId = null, string? Counterparty = null,
    int? DuplicateOf = null, string? Reason = null, decimal? Balance = null, bool IsAvailableBalance = false);

/// <summary>Retained server-side plan. Retry verifies this plan and its original bytes without invoking a connector.</summary>
public sealed record StatementPublicationPlan(
    StatementAccountScope Scope, string BankName, Guid BatchId, DateOnly StatementDate, int Revision,
    string Connector, string ProfileId, int ProfileVersion, string ProfileDigest, string SourceDigest,
    string NormalizedDigest, string? ReviewId, string? RepairOf, FinancialImportCounts Counts,
    IReadOnlyList<StatementPublicationRow> Rows, decimal Inflows, decimal Outflows, decimal? ClosingBalance)
{
    [JsonIgnore]
    public bool IsComplete => Counts.Quarantined == 0 && Counts.Excluded == 0;

    [JsonIgnore]
    public string CommandKey => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
    {
        Scope.Key,
        BankName,
        BatchId,
        SourceDigest,
        Connector,
        ProfileId,
        ProfileDigest,
        ProfileVersion,
        NormalizedDigest,
        StatementDate,
        Revision,
        Counts,
        Rows,
        Inflows,
        Outflows,
        ClosingBalance
    }));
}

/// <summary>Operator receipt. Source bytes, file paths, descriptions and external identifiers stay server-side.</summary>
public sealed record StatementPublicationRun(
    Guid RunId, Guid AccountId, DateOnly StatementDate, int Revision, string Currency, string Channel,
    string ProfileId, int ProfileVersion, string SourceDigest, StatementPublicationStatus Status,
    long Version, FinancialImportCounts Counts, DateTimeOffset UpdatedAt, string? FailureCode = null,
    Guid? ReceiptId = null, Guid? BatchId = null, Guid? ReplacesBatchId = null,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? ClosingBalance = null);

public sealed record RetryStatementPublicationRequest(long ExpectedVersion, string Reason);
