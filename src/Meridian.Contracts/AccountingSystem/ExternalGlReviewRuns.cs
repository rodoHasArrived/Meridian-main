using System.Text.Json.Serialization;

namespace Meridian.Contracts.AccountingSystem;

/// <summary>Choose an exact retained import or explicitly ask for a new provider read.</summary>
public sealed record ExternalGlReviewPeriodRequestDto(Guid PeriodId, string? ImportRevisionId = null,
    bool FetchProvider = false, string? OpeningImportRevisionId = null);

public sealed record ExternalGlReviewRunRequestDto(string RequestId, IReadOnlyList<ExternalGlReviewPeriodRequestDto> Periods);

public sealed record ExternalGlReviewRunDto(
    string RunId, ExternalGlReviewScope Scope, string RequestId, string Status, string RequestedBy,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc, IReadOnlyList<ExternalGlPeriodReviewDto> Periods);

public sealed record ExternalGlPeriodReviewDto(
    ExternalGlReviewPeriodRequestDto Selection, string Label, DateOnly PeriodStart, DateOnly PeriodEnd,
    string Status, int Attempts = 0, string? PolicyId = null, string? ImportRevisionId = null,
    string? OpeningImportRevisionId = null, string? LedgerRevision = null, string? ComparisonHash = null,
    ExternalGlPeriodComparisonDto? Comparison = null, string? Recovery = null, string? ReviewedBy = null,
    ExternalGlReviewRevisionDto? SourceReceipt = null, ExternalGlReviewRevisionDto? OpeningReceipt = null,
    string? AccountingBasis = null);

public sealed record ExternalGlPeriodComparisonDto(string Currency, string BalanceBasis, IReadOnlyList<string> Issues,
    IReadOnlyList<ExternalGlAccountVarianceDto> Accounts, IReadOnlyList<ExternalGlReviewLineDto> LedgerActivity)
{
    public bool IsReconciled => Issues.Count == 0 && Accounts.Count > 0 && Accounts.All(a => a.IsMatched);
}

/// <summary>Opening and closing amounts are signed debit less credit. Activity stays gross.</summary>
[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
public sealed record ExternalGlBalanceBridgeDto(decimal? Opening, decimal Debit, decimal Credit, decimal Closing)
{
    public decimal? Unexplained => Closing - (Opening + Debit - Credit);
}

public sealed record ExternalGlContributionDto(string MeridianAccount, ExternalGlBalanceBridgeDto? Balance);

public sealed record ExternalGlGroupResultDto(ExternalGlReconciliationGroupDto Definition,
    IReadOnlyList<ExternalGlContributionDto> Contributions)
{
    public string ComparisonScope => "AggregateOnly";
}

public sealed record ExternalGlAccountVarianceDto(string ExternalAccountId, string ExternalAccountName,
    IReadOnlyList<string> MeridianAccounts, ExternalGlBalanceBridgeDto Meridian, ExternalGlBalanceBridgeDto Provider,
    IReadOnlyList<string> ExternalJournalIds, IReadOnlyList<Guid> MeridianJournalIds, IReadOnlyList<string> Issues,
    DateOnly? FirstObserved = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExternalGlGroupResultDto? Group = null)
{
    public bool IsMatched => Issues.Count == 0 && Meridian.Opening.HasValue && Provider.Opening.HasValue
        && Meridian == Provider && Provider.Unexplained == 0m && Meridian.Unexplained == 0m;
    public ExternalGlBalanceBridgeDto Difference => new(Provider.Opening - Meridian.Opening,
        Provider.Debit - Meridian.Debit, Provider.Credit - Meridian.Credit, Provider.Closing - Meridian.Closing);
}

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
public sealed record ExternalGlReviewLineDto(Guid JournalId, Guid LineId, DateOnly Date, string MeridianAccount,
    string? ExternalAccountId, decimal Debit, decimal Credit, IReadOnlyDictionary<string, string> Dimensions);
