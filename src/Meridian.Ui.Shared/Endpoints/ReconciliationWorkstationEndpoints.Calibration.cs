using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Http;
using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>Computes the retained break and statement measures used on the calibration route.</summary>
internal static partial class ReconciliationWorkstationEndpoints
{
    private static ReconciliationCalibrationSummaryDto BuildReconciliationCalibrationSummary(
        IReadOnlyList<ReconciliationBreakQueueItem> items,
        DateTimeOffset asOf,
        ReconciliationAutoMatchMeasureDto? autoMatch = null)
    {
        var totalBreakCount = items.Count;
        var openBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Open);
        var inReviewBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.InReview);
        var resolvedBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Resolved);
        var dismissedBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Dismissed);
        var activeBreakCount = openBreakCount + inReviewBreakCount;
        var criticalOpenBreakCount = items.Count(static item =>
            (item.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview) &&
            item.Severity == ReconciliationBreakSeverity.Critical);
        var pendingSignoffCount = items.Count(static item => RequiresCalibrationSignoff(item));
        var signedOffCount = items.Count(static item => IsSignedOff(item));
        var missingCalibrationMetadataCount = items.Count(static item => HasMissingCalibrationMetadata(item));

        var status = DetermineReconciliationCalibrationStatus(
            totalBreakCount,
            activeBreakCount,
            criticalOpenBreakCount,
            pendingSignoffCount,
            missingCalibrationMetadataCount);
        var profiles = items
            .GroupBy(static item => (
                Profile: NormalizeCalibrationValue(item.ToleranceProfileId, "unassigned-profile"),
                Route: NormalizeCalibrationValue(item.ExceptionRoute, "operations-triage")))
            .Select(BuildCalibrationProfileSummary)
            .OrderByDescending(static profile => profile.HighestSeverity)
            .ThenBy(static profile => profile.ToleranceProfileId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static profile => profile.ExceptionRoute, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new ReconciliationCalibrationSummaryDto(
            AsOf: asOf,
            Status: status,
            Summary: BuildReconciliationCalibrationSummaryText(
                status,
                totalBreakCount,
                activeBreakCount,
                criticalOpenBreakCount,
                pendingSignoffCount,
                missingCalibrationMetadataCount,
                profiles.Length),
            TotalBreakCount: totalBreakCount,
            ActiveBreakCount: activeBreakCount,
            OpenBreakCount: openBreakCount,
            InReviewBreakCount: inReviewBreakCount,
            ResolvedBreakCount: resolvedBreakCount,
            DismissedBreakCount: dismissedBreakCount,
            CriticalOpenBreakCount: criticalOpenBreakCount,
            PendingSignoffCount: pendingSignoffCount,
            SignedOffCount: signedOffCount,
            MissingCalibrationMetadataCount: missingCalibrationMetadataCount,
            Profiles: profiles)
        {
            BreakCountTrend = activeBreakCount - resolvedBreakCount,
            // reconciliation-011: measured from statement-run match outcomes, never from how many breaks
            // operators have since resolved.
            AutoMatchRate = autoMatch?.Rate ?? 0m,
            AutoMatchRateMeasured = autoMatch?.Rate is not null,
            AutoMatch = autoMatch,
            T0ClosureRate = CalculateT0ClosureRate(totalBreakCount, resolvedBreakCount, dismissedBreakCount),
            BreakCountAlertThreshold = 25,
            AutoMatchRateAlertThreshold = 0.85m,
            T0ClosureRateAlertThreshold = 0.90m,
            RootCauses = ReconciliationRootCauseReport.Build(items)
        };
    }

    /// <summary>
    /// Break-queue rows for the calibration summary, narrowed to one fund profile when the caller names one,
    /// with the statement-run auto-match measurement for the same scope (reconciliation-011).
    /// </summary>
    private static async Task<(IReadOnlyList<ReconciliationBreakQueueItem> Items, ReconciliationAutoMatchMeasureDto? AutoMatch)> ReadCalibrationInputsAsync(
        HttpContext context,
        IReconciliationBreakQueueRepository? repository,
        ReconciliationBreakQueueScope queueScope,
        Meridian.Contracts.Reconciliation.IReconciliationApiService? statements)
    {
        var ledgerBookId = ParseOptionalGuid(context.Request.Query["ledgerBookId"].FirstOrDefault());
        var fundProfileId = context.Request.Query["fundProfileId"].FirstOrDefault()?.Trim();
        var items = await GetBreakQueueItemsAsync(repository, queueScope, status: null, fundAccountId: null,
            ledgerBookId: ledgerBookId, ct: context.RequestAborted).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(fundProfileId))
            items = items.Where(item => string.Equals(item.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase)).ToArray();
        var autoMatch = statements is null
            ? null
            : await statements.MeasureAutoMatchAsync(queueScope, fundProfileId, ledgerBookId, context.RequestAborted).ConfigureAwait(false);
        return (items, autoMatch);
    }

    private static decimal CalculateT0ClosureRate(int totalBreakCount, int resolvedBreakCount, int dismissedBreakCount)
        => totalBreakCount <= 0 ? 1m : decimal.Round((decimal)(resolvedBreakCount + dismissedBreakCount) / totalBreakCount, 4);

    private static ReconciliationCalibrationProfileSummaryDto BuildCalibrationProfileSummary(
        IGrouping<(string Profile, string Route), ReconciliationBreakQueueItem> group)
    {
        var items = group.ToArray();
        var toleranceBands = items
            .Where(static item => item.ToleranceBand.HasValue)
            .Select(static item => item.ToleranceBand!.Value)
            .ToArray();

        return new ReconciliationCalibrationProfileSummaryDto(
            ToleranceProfileId: group.Key.Profile,
            ExceptionRoute: group.Key.Route,
            HighestSeverity: items
                .OrderByDescending(static item => item.Severity)
                .First()
                .Severity,
            MaxToleranceBand: toleranceBands.Length == 0 ? null : toleranceBands.Max(),
            TotalBreakCount: items.Length,
            OpenBreakCount: items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Open),
            InReviewBreakCount: items.Count(static item => item.Status == ReconciliationBreakQueueStatus.InReview),
            ResolvedBreakCount: items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Resolved),
            DismissedBreakCount: items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Dismissed),
            PendingSignoffCount: items.Count(static item => RequiresCalibrationSignoff(item)),
            SignedOffCount: items.Count(static item => IsSignedOff(item)),
            LastUpdatedAt: items
                .OrderByDescending(static item => item.LastUpdatedAt)
                .First()
                .LastUpdatedAt);
    }

    private static ReconciliationCalibrationStatusDto DetermineReconciliationCalibrationStatus(
        int totalBreakCount,
        int activeBreakCount,
        int criticalOpenBreakCount,
        int pendingSignoffCount,
        int missingCalibrationMetadataCount)
    {
        if (totalBreakCount == 0)
        {
            return ReconciliationCalibrationStatusDto.Ready;
        }

        if (criticalOpenBreakCount > 0 || missingCalibrationMetadataCount > 0)
        {
            return ReconciliationCalibrationStatusDto.Blocked;
        }

        return activeBreakCount > 0 || pendingSignoffCount > 0
            ? ReconciliationCalibrationStatusDto.ReviewRequired
            : ReconciliationCalibrationStatusDto.Ready;
    }

    private static string BuildReconciliationCalibrationSummaryText(
        ReconciliationCalibrationStatusDto status,
        int totalBreakCount,
        int activeBreakCount,
        int criticalOpenBreakCount,
        int pendingSignoffCount,
        int missingCalibrationMetadataCount,
        int profileCount)
    {
        if (totalBreakCount == 0)
        {
            return "No reconciliation breaks require calibration.";
        }

        if (missingCalibrationMetadataCount > 0)
        {
            return $"{missingCalibrationMetadataCount} reconciliation break(s) are missing tolerance or sign-off metadata.";
        }

        if (criticalOpenBreakCount > 0)
        {
            return $"{criticalOpenBreakCount} critical reconciliation break(s) block calibration sign-off.";
        }

        if (status == ReconciliationCalibrationStatusDto.ReviewRequired)
        {
            return $"{activeBreakCount} reconciliation break(s) need review across {profileCount} tolerance profile(s); {pendingSignoffCount} sign-off item(s) remain open.";
        }

        return "All reconciliation breaks are resolved or dismissed; calibration is ready for accounting sign-off.";
    }

    private static bool HasMissingCalibrationMetadata(ReconciliationBreakQueueItem item)
        => (item.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview) &&
           (string.IsNullOrWhiteSpace(item.ExceptionRoute) ||
            string.IsNullOrWhiteSpace(item.ToleranceProfileId) ||
            !item.ToleranceBand.HasValue ||
            string.IsNullOrWhiteSpace(item.RequiredSignoffRole) ||
            string.IsNullOrWhiteSpace(item.SignoffStatus));

    private static bool RequiresCalibrationSignoff(ReconciliationBreakQueueItem item)
        => (item.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview) &&
           !IsTerminalCalibrationSignoff(item.SignoffStatus);

    private static bool IsTerminalCalibrationSignoff(string? signoffStatus)
        => string.Equals(signoffStatus, "signed-off", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(signoffStatus, "dismissed", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(signoffStatus, "monitor", StringComparison.OrdinalIgnoreCase);

    private static bool IsSignedOff(ReconciliationBreakQueueItem item)
        => string.Equals(item.SignoffStatus, "signed-off", StringComparison.OrdinalIgnoreCase) ||
           item.SignoffHistory?.Count > 0;

    private static string NormalizeCalibrationValue(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value;
}
