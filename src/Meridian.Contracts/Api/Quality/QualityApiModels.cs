namespace Meridian.Contracts.Api.Quality;

/// <summary>
/// Request contract for provider comparison queries used by desktop clients.
/// </summary>
public sealed record QualityComparisonRequest(
    string Symbol,
    DateOnly? Date,
    string? EventType);

/// <summary>
/// Request contract for anomaly acknowledgement routes used by desktop clients.
/// </summary>
public sealed record QualityAnomalyAcknowledgeRequest(
    string AnomalyId);

/// <summary>
/// Dashboard payload returned by <c>/api/quality/dashboard</c>.
/// </summary>
public sealed record QualityDashboardResponse(
    DateTimeOffset Timestamp,
    QualityRealTimeMetricsResponse RealTimeMetrics,
    QualityCompletenessSummaryResponse CompletenessStats,
    QualityGapStatisticsResponse GapStats,
    QualitySequenceErrorStatisticsResponse SequenceStats,
    QualityAnomalyStatisticsResponse AnomalyStats,
    QualityLatencyStatisticsResponse LatencyStats,
    IReadOnlyList<QualityGapResponse> RecentGaps,
    IReadOnlyList<QualitySequenceErrorResponse> RecentErrors,
    IReadOnlyList<QualityAnomalyResponse> RecentAnomalies,
    IReadOnlyList<string> StaleSymbols,
    QualityCompositeDashboardResponse? Composite = null);

/// <summary>
/// Canonical cross-source quality projection shared by browser and desktop clients.
/// </summary>
public sealed record QualityCompositeDashboardResponse(
    string Version,
    DateTimeOffset ObservedAt,
    double? CompositeScore,
    string Status,
    bool IsPartial,
    double CoverageWeight,
    IReadOnlyList<QualityComponentResponse> Components,
    IReadOnlyList<QualityCompositeSymbolResponse> Symbols,
    IReadOnlyList<QualityCompositeGapResponse> OpenGaps,
    int AnomalyCount);

/// <summary>
/// Per-symbol composite quality row and its drill-down evidence.
/// </summary>
public sealed record QualityCompositeSymbolResponse(
    string Symbol,
    double? CompositeScore,
    string Status,
    bool IsPartial,
    double CoverageWeight,
    long? ExpectedEvents,
    long? ObservedEvents,
    int AnomalyCount,
    IReadOnlyList<QualityComponentResponse> Components,
    IReadOnlyList<QualityCompositeGapResponse> OpenGaps,
    IReadOnlyList<QualityProviderFreshnessResponse> ProviderFreshness,
    IReadOnlyList<string> Issues);

/// <summary>
/// Normalized evidence emitted by one quality subsystem.
/// </summary>
public sealed record QualityComponentResponse(
    string Kind,
    string Label,
    double Weight,
    double? Score,
    string Availability,
    DateTimeOffset? ObservedAt,
    int IssueCount,
    string Detail);

/// <summary>
/// Stable, server-resolvable gap entry used by contextual remediation actions.
/// </summary>
public sealed record QualityCompositeGapResponse(
    string GapId,
    string Symbol,
    string? Provider,
    string EventType,
    DateTimeOffset From,
    DateTimeOffset To,
    long EstimatedMissingEvents,
    string Severity,
    string Status,
    bool CanBackfill,
    string? DisabledReason);

/// <summary>
/// Provider-specific freshness evidence for one symbol.
/// </summary>
public sealed record QualityProviderFreshnessResponse(
    string Provider,
    DateTimeOffset? LastEventAt,
    double? AgeMilliseconds,
    string Status,
    double? CompletenessScore,
    int GapCount);

/// <summary>
/// Requests remediation of a gap from a specific composite dashboard version.
/// The server resolves provider and range from the retained gap identifier.
/// </summary>
public sealed record QualityGapRemediationRequest(
    string GapId,
    string DashboardVersion);

/// <summary>
/// Truthful outcome returned by a contextual data-quality remediation request.
/// </summary>
public sealed record QualityGapRemediationResponse(
    string GapId,
    string Symbol,
    string Status,
    string Provider,
    DateOnly From,
    DateOnly To,
    string IdempotencyKey,
    string Message,
    string? DashboardVersion = null,
    DateTimeOffset? GapStart = null,
    DateTimeOffset? GapEnd = null);

/// <summary>
/// Real-time quality metrics payload.
/// </summary>
public sealed record QualityRealTimeMetricsResponse(
    DateTimeOffset Timestamp,
    int ActiveSymbols,
    double OverallHealthScore,
    long EventsPerSecond,
    long GapsLast5Minutes,
    long SequenceErrorsLast5Minutes,
    long AnomaliesLast5Minutes,
    double AverageLatencyMs,
    int SymbolsWithIssues,
    IReadOnlyList<QualitySymbolHealthResponse> SymbolHealth);

/// <summary>
/// Symbol-level health entry returned inside dashboard metrics.
/// </summary>
public sealed record QualitySymbolHealthResponse(
    string Symbol,
    byte State,
    double Score,
    DateTimeOffset LastEvent,
    TimeSpan TimeSinceLastEvent,
    IReadOnlyList<string> ActiveIssues);

/// <summary>
/// One symbol whose p99 ingest latency exceeds the requested threshold.
/// </summary>
/// <remarks>
/// The tracker returns these as a <c>ValueTuple</c>. Tuple members are fields, and this
/// endpoint group serializes with the default <c>IncludeFields = false</c>, so returning the
/// tuple directly emitted an empty object per element. Projecting through a named record is
/// how every other payload in this group already crosses the wire.
/// </remarks>
public sealed record QualityHighLatencySymbolResponse(
    string Symbol,
    double P99Ms);

/// <summary>
/// One symbol ranked by retained sequence-error count.
/// </summary>
/// <remarks>
/// Projected from a <c>ValueTuple</c> for the same reason as
/// <see cref="QualityHighLatencySymbolResponse"/>.
/// </remarks>
public sealed record QualityTopErrorSymbolResponse(
    string Symbol,
    int ErrorCount);

/// <summary>
/// Completeness summary returned inside the dashboard.
/// </summary>
public sealed record QualityCompletenessSummaryResponse(
    int TotalSymbolDates,
    double AverageScore,
    double MinScore,
    double MaxScore,
    int SymbolsTracked,
    int DatesTracked,
    long TotalEvents,
    long TotalExpectedEvents,
    double OverallCoverage,
    IReadOnlyDictionary<string, int> GradeDistribution,
    DateTimeOffset CalculatedAt);

/// <summary>
/// Gap statistics payload returned by the dashboard.
/// </summary>
public sealed record QualityGapStatisticsResponse(
    int TotalGaps,
    TimeSpan TotalGapDuration,
    TimeSpan AverageGapDuration,
    TimeSpan MaxGapDuration,
    TimeSpan MinGapDuration,
    IReadOnlyDictionary<byte, int> GapsBySeverity,
    int SymbolsAffected,
    IReadOnlyList<string> MostAffectedSymbols,
    DateTimeOffset CalculatedAt);

/// <summary>
/// Sequence-error statistics payload returned by the dashboard.
/// </summary>
public sealed record QualitySequenceErrorStatisticsResponse(
    long TotalEventsChecked,
    long TotalErrors,
    double ErrorRate,
    IReadOnlyDictionary<byte, long> ErrorsByType,
    int SymbolsWithErrors,
    double AverageGapSize,
    long MaxGapSize,
    DateTimeOffset CalculatedAt)
{
    /// <summary>
    /// Number of error records currently retained after per-stream caps and retention cleanup.
    /// This additive alias preserves the existing meaning of <see cref="TotalErrors"/>.
    /// </summary>
    public long RetainedTotalErrors => TotalErrors;

    /// <summary>
    /// Error rate calculated from retained records. This additive alias preserves the existing
    /// meaning of <see cref="ErrorRate"/>.
    /// </summary>
    public double RetainedErrorRate => ErrorRate;

    /// <summary>Total errors detected over the lifetime of the tracker generation.</summary>
    public long LifetimeTotalErrors { get; init; }

    /// <summary>Lifetime errors as a percentage of all checked events.</summary>
    public double LifetimeErrorRate { get; init; }
}

/// <summary>
/// Anomaly statistics payload returned by the dashboard.
/// </summary>
public sealed record QualityAnomalyStatisticsResponse(
    long TotalAnomalies,
    IReadOnlyDictionary<byte, int> AnomaliesByType,
    IReadOnlyDictionary<byte, int> AnomaliesBySeverity,
    IReadOnlyList<QualityCountBySymbolResponse> SymbolsWithMostAnomalies,
    int UnacknowledgedCount,
    int AnomaliesLast24Hours,
    DateTimeOffset CalculatedAt);

/// <summary>
/// Latency statistics payload returned by the dashboard and latency statistics route.
/// </summary>
public sealed record QualityLatencyStatisticsResponse(
    int SymbolsTracked,
    long TotalSamples,
    double GlobalMeanMs,
    double GlobalP50Ms,
    double GlobalP90Ms,
    double GlobalP99Ms,
    string? FastestSymbol,
    string? SlowestSymbol,
    IReadOnlyDictionary<string, double> DistributionsBySymbol,
    DateTimeOffset CalculatedAt);

/// <summary>
/// Gap row returned by the quality gaps routes.
/// </summary>
public sealed record QualityGapResponse(
    string Symbol,
    string EventType,
    DateTimeOffset GapStart,
    DateTimeOffset GapEnd,
    TimeSpan Duration,
    long MissedSequenceStart,
    long MissedSequenceEnd,
    long EstimatedMissedEvents,
    byte Severity,
    string? PossibleCause);

/// <summary>
/// Sequence-error row returned in dashboard payloads.
/// </summary>
public sealed record QualitySequenceErrorResponse(
    DateTimeOffset Timestamp,
    string Symbol,
    string EventType,
    byte ErrorType,
    long ExpectedSequence,
    long ActualSequence,
    long GapSize,
    string? StreamId,
    string? Provider);

/// <summary>
/// Anomaly row returned by anomaly routes and dashboard payloads.
/// </summary>
public sealed record QualityAnomalyResponse(
    string Id,
    DateTimeOffset Timestamp,
    string Symbol,
    byte Type,
    byte Severity,
    string Description,
    double ExpectedValue,
    double ActualValue,
    double DeviationPercent,
    double ZScore,
    string? Provider,
    bool IsAcknowledged,
    DateTimeOffset DetectedAt);

/// <summary>
/// Symbol/count pair used in anomaly statistics.
/// </summary>
public sealed record QualityCountBySymbolResponse(
    string Symbol,
    int Count);

/// <summary>
/// Cross-provider comparison payload returned by <c>/api/quality/comparison/{symbol}</c>.
/// </summary>
public sealed record QualityComparisonResponse(
    string Symbol,
    DateOnly Date,
    string EventType,
    IReadOnlyList<QualityProviderDataSummaryResponse> Providers,
    IReadOnlyList<QualityProviderDiscrepancyResponse> Discrepancies,
    string RecommendedProvider,
    DateTimeOffset ComparedAt);

/// <summary>
/// Provider summary entry inside the comparison payload.
/// </summary>
public sealed record QualityProviderDataSummaryResponse(
    string Provider,
    long EventCount,
    DateTimeOffset FirstEvent,
    DateTimeOffset LastEvent,
    TimeSpan Coverage,
    int GapCount,
    double CompletenessScore,
    double Latency,
    bool IsRecommended);

/// <summary>
/// Discrepancy row inside the comparison payload.
/// </summary>
public sealed record QualityProviderDiscrepancyResponse(
    DateTimeOffset Timestamp,
    string DiscrepancyType,
    string Provider1,
    string Provider2,
    string Field,
    string Value1,
    string Value2,
    double Difference,
    byte Severity);

/// <summary>
/// Acknowledgement response returned by anomaly acknowledgement endpoints.
/// </summary>
public sealed record QualityAnomalyAcknowledgementResponse(
    bool Acknowledged);

/// <summary>
/// Gap-analysis payload returned by <c>GET /api/analytics/gaps</c> (optional <c>symbol</c> query
/// filter). Shared by the browser and desktop workstations so neither forks the gap read model.
/// </summary>
public sealed record AnalyticsGapsResponse(
    DateTimeOffset AnalysisTime,
    string? Symbol,
    bool MonitoringAvailable,
    int TotalGaps,
    TimeSpan TotalGapDuration,
    IReadOnlyList<AnalyticsGapRow> Gaps,
    IReadOnlyList<AnalyticsGapSymbolSummary> SymbolSummaries,
    string? Message = null);

/// <summary>
/// One detected gap. <see cref="IsBarBackfillRepairable"/> is true only for bar event types, the
/// only gaps the daily-bar backfill behind <c>/api/analytics/gaps/repair</c> can refill; trade and
/// quote gaps are never repairable there.
/// </summary>
public sealed record AnalyticsGapRow(
    string Symbol,
    string EventType,
    DateTimeOffset GapStart,
    DateTimeOffset GapEnd,
    TimeSpan Duration,
    long EstimatedMissedEvents,
    byte Severity,
    string? PossibleCause,
    string? Provider,
    bool IsBarBackfillRepairable);

/// <summary>
/// Per-symbol gap count and total missing duration within an <see cref="AnalyticsGapsResponse"/>.
/// </summary>
public sealed record AnalyticsGapSymbolSummary(
    string Symbol,
    int GapCount,
    TimeSpan TotalGapDuration);

/// <summary>
/// Decides which gaps the analytics gap repair can refill. The repair backfills daily price bars
/// only, so a gap is repairable only when its event type is a bar type.
/// </summary>
public static class AnalyticsGapRepairScope
{
    /// <summary>Returns true when <paramref name="eventType"/> names a bar event type.</summary>
    public static bool IsBarEventType(string? eventType) =>
        !string.IsNullOrWhiteSpace(eventType)
        && eventType.Contains("bar", StringComparison.OrdinalIgnoreCase);
}
