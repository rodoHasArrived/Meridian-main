using System.Collections.Immutable;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Operations;

/// <summary>Versioned, allowlisted evidence captured from a single terminal execution.</summary>
public sealed record ProviderProvenanceReceipt(
    int SchemaVersion,
    Guid ReceiptId,
    string Capability,
    string RoutingDecision,
    ImmutableArray<ProviderProvenanceSource> Providers,
    ImmutableArray<string> FallbackChain,
    bool FallbackOccurred,
    ProviderProvenanceValidation ValidationProfile,
    ProviderProvenanceRequest Request,
    DateTimeOffset StartedUtc,
    DateTimeOffset CompletedUtc,
    string DataSemantics,
    string? ReproductionUnavailableReason = null,
    bool RoutingHistoryComplete = true,
    ImmutableArray<ProviderCrossValidationResult>? CrossValidationResults = null)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>Daily acquisition attempts, absent on legacy receipts and non-daily requests.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HistoricalAcquisitionReceipt[]? Acquisitions { get; init; }
}

/// <summary>Acquisition evidence and admission decision, independent of calendar coverage.</summary>
public sealed record HistoricalAcquisitionReceipt(
    string Symbol, DateOnly? From, DateOnly? To, string SourceId, string PriceBasis, string Currency,
    string[]? PermittedUses, string? IntendedUse, string? Requirement, string Outcome, string Completeness,
    int? RowsReceived, int RowsAdmitted, int RowsRejected, int DuplicateRowsCollapsed,
    AcquisitionGapReceipt[] Gaps, string Evidence, string? ReceiptId,
    int? ExpectedSessions, int? ObservedSessions, DateOnly[]? MissingSessions);

public sealed record AcquisitionGapReceipt(DateOnly? From, DateOnly? To, string Code, bool Dated);

/// <summary>
/// Outcome labels for a cross-provider comparison of one symbol's daily bars. Each label is distinct:
/// a missing comparison is never recorded as agreement.
/// </summary>
public static class ProviderCrossValidationStatus
{
    /// <summary>Every compared session was within tolerance.</summary>
    public const string Agreed = "Agreed";

    /// <summary>At least one compared session exceeded tolerance.</summary>
    public const string Discrepant = "Discrepant";

    /// <summary>No other provider of the same evidence type was configured to compare against.</summary>
    public const string NoComparisonProvider = "NoComparisonProvider";

    /// <summary>The comparison provider returned no bars.</summary>
    public const string ComparisonEmpty = "ComparisonEmpty";

    /// <summary>The comparison provider failed; the source data was still accepted.</summary>
    public const string ComparisonFailed = "ComparisonFailed";

    /// <summary>No shared session had an unambiguous instrument identity and a common known price basis.</summary>
    public const string NotCompared = "NotCompared";

    /// <summary>
    /// The comparison provider was in failure backoff, rate limited, or had no free shared admission slot,
    /// so no comparison request was sent.
    /// </summary>
    public const string ComparisonSkipped = "ComparisonSkipped";
}

/// <summary>
/// Retained evidence of one cross-provider close comparison. <see cref="Samples"/> is bounded to
/// <see cref="MaxSamples"/> entries; <see cref="Discrepancies"/> is the full count.
/// </summary>
public sealed record ProviderCrossValidationResult(
    string Symbol,
    string SourceProviderId,
    string? ComparisonProviderId,
    string Status,
    int BarsCompared,
    int Discrepancies,
    double TolerancePercent,
    int? BarsToCompare,
    ImmutableArray<ProviderCrossValidationDiscrepancy> Samples)
{
    public const int MaxSamples = 20;
}

/// <summary>One out-of-tolerance session. <see cref="DifferenceBps"/> is measured against the midpoint of both closes.</summary>
public sealed record ProviderCrossValidationDiscrepancy(
    DateOnly SessionDate,
    decimal SourceClose,
    decimal ComparisonClose,
    decimal DifferenceBps);

public sealed record ProviderProvenanceSource(
    string ProviderId,
    string? ConnectionId,
    string Environment,
    string FeedLabel,
    string EntitlementLabel,
    string DataSemantics,
    int? Priority = null,
    long Requests = 0,
    long ResponsesWithData = 0,
    long Unavailable = 0,
    long EmptyResponses = 0,
    long StaleResponses = 0,
    long StaleResponsesAccepted = 0,
    long ReplayEvents = 0,
    int? StaleToleranceDays = null);

/// <summary>
/// Only typed execution settings belong in a receipt. Free-form configuration stays in its owner.
/// When <see cref="CrossValidation"/> is true, <see cref="CrossValidationCloseTolerancePercent"/> is the close
/// tolerance in effect and <see cref="CrossValidationBarsToCompare"/> the bar limit (null: every bar), so a clone
/// is refused when either has since changed.
/// </summary>
public sealed record ProviderProvenanceValidation(
    string Version,
    int? StaleToleranceDays = null,
    int? FutureToleranceDays = null,
    bool? TryOtherProvidersForStaleBars = null,
    bool? SymbolResolution = null,
    bool? CrossValidation = null,
    bool? RateLimitRotation = null,
    double? RateLimitRotationThreshold = null,
    int? RateLimitRetries = null,
    double? RateLimitRetryBudgetSeconds = null,
    double? FailureBackoffSeconds = null,
    bool? PreflightEnabled = null,
    bool? CorporateActionsApplied = null,
    bool? FailOnUnknownSymbols = null,
    int? OptionsStrikeRange = null,
    double? CrossValidationCloseTolerancePercent = null,
    int? CrossValidationBarsToCompare = null);

public sealed record ProviderProvenanceRequest(
    DateOnly? From,
    DateOnly? To,
    ImmutableArray<string> Symbols,
    string? Granularity = null,
    int? MaxConcurrentSymbols = null,
    ImmutableArray<ProviderProvenanceSymbolPriority>? SymbolPriorities = null,
    bool? ResumeFromCheckpoint = null,
    decimal? InitialCash = null,
    bool? AdjustForCorporateActions = null,
    bool? FailOnUnknownSymbols = null,
    int WithheldSymbolCount = 0,
    bool UsesDiscoveredUniverse = false,
    bool? SkipExistingData = null,
    bool? FillGapsOnly = null);

public sealed record ProviderProvenanceSymbolPriority(string Symbol, int Priority);

/// <summary>Storage-only ownership and runtime revision checks. This is never part of an exported receipt.</summary>
public sealed record ProviderProvenanceAccess(
    ImmutableArray<string> TenantIds,
    ImmutableDictionary<string, string> RuntimeRevisions)
{
    public static ProviderProvenanceAccess Public { get; } = new([], ImmutableDictionary<string, string>.Empty);

    public bool IsVisibleTo(string? tenantId) => !TenantIds.IsDefault &&
        TenantIds.All(id => string.Equals(id, tenantId, StringComparison.Ordinal));

    public ProviderProvenanceAccess ForRequestTenant(string? tenantId) =>
        string.IsNullOrWhiteSpace(tenantId) || TenantIds.Contains(tenantId, StringComparer.Ordinal)
            ? this : this with { TenantIds = TenantIds.Add(tenantId) };
}

public static class ProviderProvenanceLabels
{
    public const string Unknown = "Unknown";

    // Replay event tags can come from imported files. Only recognized public provider IDs are
    // exported verbatim. A registered adapter with a private ID receives an opaque alias.
    public static string? PublicProviderId(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "ib" or "interactivebrokers" or "ibkr" => "ibkr",
        "alpaca" or "polygon" or "stooq" or "yahoo" or "nasdaq" or "tiingo" or "twelvedata" or
        "alphavantage" or "finnhub" or "fred" or "robinhood" or "nyse" or "synthetic" or "sample" or "seeded"
            => value.Trim().ToLowerInvariant(),
        _ => null
    };

    public static string ProviderId(string value) => PublicProviderId(value) ?? OpaqueId("provider", value);

    // Connection IDs may be operator-supplied strings. Receipt IDs deliberately use an opaque,
    // namespaced alias so a connection named after an external account never exposes that name.
    public static string ConnectionId(string providerId, string tenantId, string connectionId) =>
        OpaqueId("connection", $"{providerId}\n{tenantId}\n{connectionId}");

    public static string? RuntimeRevision(string? generation) => string.IsNullOrWhiteSpace(generation)
        ? null : OpaqueId("runtime", generation);

    public static string Environment(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "live" => "Live",
        "production" => "Production",
        "paper" => "Paper",
        "sandbox" => "Sandbox",
        "demo" => "Demo",
        "test" => "Test",
        _ => Unknown
    };

    public static bool IsSymbol(string? value)
    {
        if (value is not { Length: > 0 and <= 20 } ||
            value.Any(static ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '-' or '/' or '^' or '=')))
            return false;

        // Ticker syntax can overlap with brokerage account IDs and API key prefixes.
        if (value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("pk-", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("AKIA", StringComparison.OrdinalIgnoreCase) && value.Length == 20)
            return false;

        var consecutiveDigits = 0;
        foreach (var ch in value)
        {
            consecutiveDigits = char.IsAsciiDigit(ch) ? consecutiveDigits + 1 : 0;
            if (consecutiveDigits > 6)
                return false;
        }

        return value.Any(char.IsAsciiLetterOrDigit);
    }

    private static string OpaqueId(string kind, string value) =>
        $"{kind}-{Sha256Digest.ComputeUtf8($"{kind}:v1:{value}")[..24]}";
}
