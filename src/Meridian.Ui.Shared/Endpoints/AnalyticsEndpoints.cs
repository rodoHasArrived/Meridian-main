using System.Text.Json;
using Meridian.Application.Monitoring;
using Meridian.Contracts.Api;
using Meridian.Contracts.Api.Quality;
using Meridian.Contracts.Monitoring;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using BackfillRequest = Meridian.Application.Backfill.BackfillRequest;
using BackfillResult = Meridian.Contracts.Backfill.BackfillResult;
using UiBackfillCoordinator = Meridian.Ui.Shared.Services.BackfillCoordinator;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Extension methods for registering analytics API endpoints.
/// Provides gap analysis, anomaly detection, latency stats, completeness, and throughput.
/// </summary>
public static class AnalyticsEndpoints
{
    public static void MapAnalyticsEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Analytics");

        // Gap analysis: one GET with an optional symbol filter, returning the shared
        // AnalyticsGapsResponse contract that both the browser and desktop workstations read.
        group.MapGet(UiApiRoutes.AnalyticsGaps, (string? symbol, [FromServices] DataQualityMonitoringService? qualityService) =>
            Results.Json(BuildGapsResponse(symbol, qualityService, DateTimeOffset.UtcNow), jsonOptions))
        .WithName("GetAnalyticsGaps").RequireAnyPermission(UserPermission.ViewAnalytics, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.TriggerBackfill)
        .Produces<AnalyticsGapsResponse>(200);

        // Gap repair: runs a real, bounded daily-bar backfill for the requested symbols through the
        // shared backfill coordinator (the same path as the backfill gap-fill endpoint). It never
        // answers "queued" without doing work. Historical backfill fetches price bars only, so this
        // cannot recover missing trades or quotes; the response says so in Scope.
        group.MapPost(UiApiRoutes.AnalyticsGapsRepair, async (
            HttpContext context,
            [FromServices] UiBackfillCoordinator? backfill,
            [FromServices] ILoggerFactory loggerFactory,
            GapRepairRequest? req,
            CancellationToken ct) =>
        {
            if (backfill is null)
                return ApiProblemDetails.ServiceUnavailable(context, "backfill coordinator");

            var symbols = NormalizeRepairSymbols(req);
            if (symbols.Length == 0)
                return ApiProblemDetails.Validation(context, "symbols", "At least one symbol is required to repair gaps.");

            if (req?.From is { } from && req.To is { } to && from > to)
                return ApiProblemDetails.Validation(context, "from", "The repair window start must not be after its end.");

            var provider = !string.IsNullOrWhiteSpace(req?.Provider)
                ? req!.Provider!.Trim()
                : req?.UseAlternativeProviders == false ? "stooq" : "composite";

            var tenantId = HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId;
            BackfillRequest request;
            try
            {
                request = new BackfillRequest(provider, symbols, req?.From, req?.To, DataGranularity.Daily)
                {
                    GapRepairReference = Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(
                        $"analytics-gap-repair:{provider}:{string.Join(',', symbols)}:{req?.From:O}:{req?.To:O}")
                };
                backfill.ValidateRequest(request, tenantId);
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Validation(context, "request", ex.Message);
            }

            if (req?.DryRun == true)
            {
                return Results.Json(new GapRepairResponseBody(
                    Scope: BarBackfillScope,
                    DryRun: true,
                    Provider: provider,
                    GapsAttempted: 0,
                    GapsRepaired: 0,
                    GapsFailed: 0,
                    RecordsRecovered: 0,
                    Details: symbols.Select(s => new GapRepairDetailBody(s, req.From, req.To, false, 0, provider, "Dry run: no data was requested.")).ToArray(),
                    Timestamp: DateTimeOffset.UtcNow), jsonOptions);
            }

            BackfillResult result;
            try
            {
                result = await backfill.RunAsync(request, tenantId, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                return ApiProblemDetails.Conflict(context, "Another backfill operation is already active.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TimeoutException)
            {
                return ApiProblemDetails.Timeout(context);
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger(nameof(AnalyticsEndpoints))
                    .LogError(ex, "Analytics gap repair failed for {SymbolCount} symbols", symbols.Length);
                return ApiProblemDetails.Internal(context, "The gap repair could not be completed.");
            }

            if (!result.Success)
            {
                return ApiProblemDetails.Internal(
                    context,
                    string.IsNullOrWhiteSpace(result.Error) ? "The gap repair backfill did not succeed." : result.Error);
            }

            var details = symbols
                .Select(s => DescribeRepairOutcome(s, result))
                .ToArray();
            var repaired = details.Count(d => d.Repaired);
            var alreadyCovered = details.Count(d => d.AlreadyCovered);

            return Results.Json(new GapRepairResponseBody(
                Scope: BarBackfillScope,
                DryRun: false,
                Provider: result.Provider,
                GapsAttempted: symbols.Length,
                GapsRepaired: repaired,
                GapsFailed: symbols.Length - repaired - alreadyCovered,
                RecordsRecovered: result.BarsWritten,
                Details: details,
                Timestamp: DateTimeOffset.UtcNow), jsonOptions);
        })
        .WithName("RepairAnalyticsGaps")
        .WithDescription("Backfills daily price bars for the requested symbols and window. Does not recover missing trades or quotes.")
        .RequirePermission(UserPermission.TriggerBackfill)
        .Produces(200)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status500InternalServerError)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .ProducesProblem(StatusCodes.Status504GatewayTimeout)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Provider comparison
        group.MapGet(UiApiRoutes.AnalyticsCompare, (string? symbol, [FromServices] DataQualityMonitoringService? qualityService) =>
        {
            if (qualityService is null)
                return Results.Json(new { comparison = (object?)null, message = "Quality monitoring not available" }, jsonOptions);

            var stats = qualityService.CrossProvider.GetStatistics();
            return Results.Json(new { comparison = stats, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetAnalyticsCompare").RequireAnyPermission(UserPermission.ViewAnalytics, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.TriggerBackfill)
        .Produces(200);

        // Latency analysis
        group.MapGet(UiApiRoutes.AnalyticsLatency, ([FromServices] DataQualityMonitoringService? qualityService) =>
        {
            if (qualityService is null)
                return Results.Json(new { latency = (object?)null, message = "Quality monitoring not available" }, jsonOptions);

            var distributions = qualityService.LatencyHistogram.GetAllDistributions();
            return Results.Json(new { latency = distributions, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetAnalyticsLatency").RequireAnyPermission(UserPermission.ViewAnalytics, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.TriggerBackfill)
        .Produces(200);

        // Latency stats
        group.MapGet(UiApiRoutes.AnalyticsLatencyStats, ([FromServices] DataQualityMonitoringService? qualityService) =>
        {
            if (qualityService is null)
                return Results.Json(new { stats = (object?)null }, jsonOptions);

            var stats = qualityService.LatencyHistogram.GetStatistics();
            return Results.Json(new { stats, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetAnalyticsLatencyStats").RequireAnyPermission(UserPermission.ViewAnalytics, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.TriggerBackfill)
        .Produces(200);

        // Anomaly detection
        group.MapGet(UiApiRoutes.AnalyticsAnomalies, (string? symbol, [FromServices] DataQualityMonitoringService? qualityService) =>
        {
            if (qualityService is null)
                return Results.Json(new { anomalies = Array.Empty<object>() }, jsonOptions);

            var anomalies = symbol is not null
                ? qualityService.AnomalyDetector.GetAnomalies(symbol)
                : qualityService.AnomalyDetector.GetRecentAnomalies();
            return Results.Json(new { anomalies, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetAnalyticsAnomalies").RequireAnyPermission(UserPermission.ViewAnalytics, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.TriggerBackfill)
        .Produces(200);

        // Quality report
        group.MapGet(UiApiRoutes.AnalyticsQualityReport, ([FromServices] DataQualityMonitoringService? qualityService) =>
        {
            if (qualityService is null)
                return Results.Json(new { report = (object?)null, message = "Quality monitoring not available" }, jsonOptions);

            var dashboard = qualityService.GetDashboard();
            return Results.Json(new { report = dashboard, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetAnalyticsQualityReport").RequireAnyPermission(UserPermission.ViewAnalytics, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.TriggerBackfill)
        .Produces(200);

        // Completeness
        group.MapGet(UiApiRoutes.AnalyticsCompleteness, (string? symbol, [FromServices] DataQualityMonitoringService? qualityService) =>
        {
            if (qualityService is null)
                return Results.Json(new { completeness = (object?)null }, jsonOptions);

            if (symbol is not null)
            {
                var scores = qualityService.Completeness.GetScoresForSymbol(symbol);
                return Results.Json(new { completeness = scores, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
            }

            var summary = qualityService.Completeness.GetSummary();
            return Results.Json(new { completeness = summary, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetAnalyticsCompleteness").RequireAnyPermission(UserPermission.ViewAnalytics, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.TriggerBackfill)
        .Produces(200);

        // Throughput
        group.MapGet(UiApiRoutes.AnalyticsThroughput, ([FromServices] IEventMetrics? metrics) =>
        {
            return Results.Json(new
            {
                metricsAvailable = metrics != null,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetAnalyticsThroughput").RequireAnyPermission(UserPermission.ViewAnalytics, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.TriggerBackfill)
        .Produces(200);

        // Rate limits
        group.MapGet(UiApiRoutes.AnalyticsRateLimits, ([FromServices] ProviderRegistry? registry) =>
        {
            var providers = registry?.GetBackfillProviders()
                .Select(p => new
                {
                    name = p.Name,
                    displayName = p.DisplayName,
                    priority = p.Priority
                })
                .ToArray() ?? Array.Empty<object>();

            return Results.Json(new { providers, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetAnalyticsRateLimits").RequireAnyPermission(UserPermission.ViewAnalytics, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.ManageProviders)
        .Produces(200);
    }

    /// <summary>
    /// A run-level success does not prove repair: a provider can return zero or partial bars
    /// without throwing. Only a per-symbol Pass signal with bars written counts as repaired.
    /// </summary>
    internal static GapRepairDetailBody DescribeRepairOutcome(string symbol, BackfillResult result)
    {
        var signal = result.SymbolValidationSignals?
            .FirstOrDefault(v => string.Equals(v.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
        var skipped = result.SkippedSymbols.Contains(symbol, StringComparer.OrdinalIgnoreCase)
            || signal is { Status: "Pass", CheckpointBarsWritten: not null };

        if (skipped)
        {
            return new GapRepairDetailBody(symbol, result.From, result.To, Repaired: false, RecordsRecovered: 0,
                result.Provider, signal?.Reason ?? "Skipped: stored data already covers this range.")
            { AlreadyCovered = true };
        }

        if (signal is null)
        {
            return new GapRepairDetailBody(symbol, result.From, result.To, Repaired: false, RecordsRecovered: 0,
                result.Provider, "The backfill reported no result for this symbol.");
        }

        var repaired = signal.Status == "Pass" && signal.BarsWritten > 0;
        return new GapRepairDetailBody(
            symbol,
            signal.EffectiveFrom ?? result.From,
            signal.EffectiveTo ?? result.To,
            repaired,
            (int)Math.Min(signal.BarsWritten, int.MaxValue),
            result.Provider,
            repaired ? null : signal.Reason ?? $"Backfill returned {signal.Status} with no bars written.");
    }

    private static string[] NormalizeRepairSymbols(GapRepairRequest? req)
    {
        if (req is null)
            return [];

        return (req.Symbols ?? [])
            .Append(req.Symbol)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Upper bound on gap rows returned by one gap-analysis request.</summary>
    internal const int MaxAnalyzedGaps = 500;

    internal static AnalyticsGapsResponse BuildGapsResponse(
        string? symbol,
        DataQualityMonitoringService? qualityService,
        DateTimeOffset now)
    {
        var symbolFilter = string.IsNullOrWhiteSpace(symbol) ? null : symbol.Trim().ToUpperInvariant();

        if (qualityService is null)
        {
            return new AnalyticsGapsResponse(
                AnalysisTime: now,
                Symbol: symbolFilter,
                MonitoringAvailable: false,
                TotalGaps: 0,
                TotalGapDuration: TimeSpan.Zero,
                Gaps: [],
                SymbolSummaries: [],
                Message: "Quality monitoring not available");
        }

        var gaps = qualityService.GapAnalyzer.GetRecentGaps(symbolFilter, MaxAnalyzedGaps)
            .Select(ToGapRow)
            .ToArray();

        var summaries = gaps
            .GroupBy(g => g.Symbol, StringComparer.OrdinalIgnoreCase)
            .Select(group => new AnalyticsGapSymbolSummary(
                Symbol: group.Key,
                GapCount: group.Count(),
                TotalGapDuration: group.Aggregate(TimeSpan.Zero, (sum, g) => sum + g.Duration)))
            .OrderBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new AnalyticsGapsResponse(
            AnalysisTime: now,
            Symbol: symbolFilter,
            MonitoringAvailable: true,
            TotalGaps: gaps.Length,
            TotalGapDuration: gaps.Aggregate(TimeSpan.Zero, (sum, g) => sum + g.Duration),
            Gaps: gaps,
            SymbolSummaries: summaries);
    }

    private static AnalyticsGapRow ToGapRow(Meridian.DataIntegration.Monitoring.DataQuality.DataGap gap) =>
        new(
            Symbol: gap.Symbol,
            EventType: gap.EventType,
            GapStart: gap.GapStart,
            GapEnd: gap.GapEnd,
            Duration: gap.Duration,
            EstimatedMissedEvents: gap.EstimatedMissedEvents,
            Severity: (byte)gap.Severity,
            PossibleCause: gap.PossibleCause,
            Provider: gap.Provider,
            IsBarBackfillRepairable: AnalyticsGapRepairScope.IsBarEventType(gap.EventType));

    internal sealed record GapRepairRequest(
        string? Symbol,
        string[]? Symbols,
        string? Provider,
        DateOnly? From,
        DateOnly? To,
        bool? UseAlternativeProviders = null,
        bool DryRun = false);

    /// <summary>What a gap repair writes: daily price bars, never trades or quotes.</summary>
    internal const string BarBackfillScope = "DailyBars";

    private sealed record GapRepairResponseBody(
        string Scope,
        bool DryRun,
        string Provider,
        int GapsAttempted,
        int GapsRepaired,
        int GapsFailed,
        long RecordsRecovered,
        GapRepairDetailBody[] Details,
        DateTimeOffset Timestamp);

    internal sealed record GapRepairDetailBody(
        string Symbol,
        DateOnly? GapStart,
        DateOnly? GapEnd,
        bool Repaired,
        int RecordsRecovered,
        string? SourceProvider,
        string? Error)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public bool AlreadyCovered { get; init; }
    }
}
