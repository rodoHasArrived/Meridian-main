using System.Text.Json;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Provider-agnostic interface for fetching corporate-action observations for staged review.
/// </summary>
/// <remarks>
/// <para>
/// Implementations should be decorated with <see cref="DataSourceAttribute"/> so they
/// are discoverable via the attribute-based provider registry (ADR-005). Native provider event
/// identity and version preserve independent observations and their amendment chains. Agreement
/// between providers is term evidence and does not authorize accounting acceptance.
/// </para>
/// <para>
/// Coverage-aware callers use <see cref="FetchWithOutcomeAsync"/> to distinguish an empty
/// successful response from an unavailable or incomplete fetch. The collection-only API
/// remains a compatibility surface and cannot establish coverage.
/// </para>
/// </remarks>
[ImplementsAdr("ADR-001", "Provider-agnostic corporate action abstraction follows IHistoricalDataProvider pattern")]
[ImplementsAdr("ADR-005", "Attribute-based discovery via DataSourceAttribute")]
public interface ICorporateActionProvider
{
    /// <summary>
    /// Returns the provider identifier string used to tag corporate action events when
    /// multiple sources contribute data for the same security.
    /// </summary>
    string ProviderId { get; }

    /// <summary>
    /// Declares whether this adapter release is certified to supply acceptance-grade event
    /// identity and retained raw evidence. The safe default is review-only.
    /// </summary>
    CorporateActionProviderReleaseStatusDto ReleaseStatus =>
        CorporateActionProviderReleaseStatusDto.ReviewOnly;

    /// <summary>
    /// Upstream source this provider redistributes. Providers with the same lineage count as one
    /// source when independent confirmations are counted, so two connections to one vendor (or
    /// two resellers of one feed) never confirm each other. Null means the provider is its own
    /// lineage (<see cref="ProviderId"/>).
    /// </summary>
    string? UpstreamLineage => null;

    /// <summary>
    /// Fetches all available corporate actions (dividends, splits, mergers, etc.) for
    /// <paramref name="ticker"/> and <paramref name="securityId"/> from the upstream
    /// data source.
    /// </summary>
    /// <param name="ticker">The canonical ticker string (e.g., "AAPL").</param>
    /// <param name="securityId">The Security Master identifier for the security.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Zero or more <see cref="CorporateActionCommand"/> objects ready to be dispatched
    /// to the Security Master event store.  The caller is responsible for deduplication.
    /// </returns>
    Task<IReadOnlyList<CorporateActionCommand>> FetchAsync(
        string ticker,
        Guid securityId,
        CancellationToken ct = default);

    /// <summary>
    /// Fetches observations with explicit coverage for this adapter's supported request scope.
    /// Legacy adapters retain unknown coverage until they implement this method; an empty
    /// legacy collection never establishes that no actions exist.
    /// </summary>
    async Task<CorporateActionFetchResult> FetchWithOutcomeAsync(
        string ticker,
        Guid securityId,
        CancellationToken ct = default)
        => new(await FetchAsync(ticker, securityId, ct).ConfigureAwait(false),
            CorporateActionFetchStatus.Unknown, [new("coverage-unreported")]);
}

/// <summary>
/// Command model produced by an <see cref="ICorporateActionProvider"/> implementation.
/// Contains the fields needed to raise a <c>CorporateActionDeclared</c> domain event.
/// </summary>
public sealed record CorporateActionCommand(
    Guid SecurityId,
    string ActionType,
    DateOnly ExDate,
    DateOnly? RecordDate,
    DateOnly? PayableDate,
    decimal? Amount,
    string? Currency,
    decimal? SplitFromFactor,
    decimal? SplitToFactor,
    string? Description,
    string SourceProvider,
    string? SourceEventId = null,
    string? SourceEventVersion = null,
    DateTimeOffset? ObservedAtUtc = null,
    string? EvidenceHash = null,
    string? EvidenceReference = null,
    CorporateActionProviderReleaseStatusDto ReleaseStatus = CorporateActionProviderReleaseStatusDto.ReviewOnly)
{
    /// <summary>Type-specific economic terms, separate from retained provider evidence.</summary>
    public JsonElement? Payload { get; init; }

    public decimal? DistributionRatio { get; init; }

    public decimal? ExchangeRatio { get; init; }

    public CorporateActionRetainedSourceEvidenceDto? SourceEvidence { get; init; }

    /// <summary>When true, an omitted upstream currency must remain unknown through staging.</summary>
    public bool PreserveUnknownCurrency { get; init; }
}
