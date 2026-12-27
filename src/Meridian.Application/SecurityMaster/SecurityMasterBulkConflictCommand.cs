using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.SecurityMaster;

/// <summary>Loads fund-scoped evidence without changing a conflict or a security.</summary>
public interface ISecurityMasterImpactReader
{
    Task<SecurityMasterDownstreamImpactDto> ReadAsync(SecurityDetailDto detail, string? fundProfileId, CancellationToken ct);
}

public interface ISecurityMasterBulkConflictCommand
{
    Task<BulkResolveSecurityMasterConflictsResult> ExecuteAsync(
        BulkResolveSecurityMasterConflictsRequest request,
        CancellationToken ct = default);
}

/// <summary>Refreshes the evidence behind each decision and conditionally closes that exact conflict.</summary>
public sealed class SecurityMasterBulkConflictCommand(
    Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService queryService,
    ISecurityMasterConflictService conflictService,
    ISecurityMasterImpactReader impactReader,
    TimeProvider? timeProvider = null) : ISecurityMasterBulkConflictCommand
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<BulkResolveSecurityMasterConflictsResult> ExecuteAsync(
        BulkResolveSecurityMasterConflictsRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var requestedConflictIds = request.ConflictIds?
            .Where(static conflictId => conflictId != Guid.Empty)
            .Distinct()
            .ToArray()
            ?? [];

        var resolvedConflictIds = new List<Guid>(requestedConflictIds.Length);
        var skippedReasons = new Dictionary<Guid, string>();
        var eligibleCount = 0;

        foreach (var conflictId in requestedConflictIds)
        {
            ct.ThrowIfCancellationRequested();
            var conflict = await conflictService.GetConflictAsync(conflictId, ct).ConfigureAwait(false);
            if (conflict is null || conflict.ConflictId != conflictId ||
                !string.Equals(conflict.Status, "Open", StringComparison.OrdinalIgnoreCase))
            {
                skippedReasons[conflictId] = "Conflict is not open or no longer exists.";
                continue;
            }

            // Even adjacent items for one security may have changed since the previous decision.
            var assessment = await AssessCurrentAsync(conflict, request.FundProfileId, ct).ConfigureAwait(false);
            if (assessment is null)
            {
                skippedReasons[conflictId] = "Current security and fund evidence could not be verified.";
                continue;
            }

            if (!assessment.IsBulkEligible)
            {
                skippedReasons[conflictId] = assessment.BulkIneligibilityReason ?? "Conflict does not meet the low-risk bulk policy.";
                continue;
            }

            eligibleCount++;
            ct.ThrowIfCancellationRequested();
            var updated = await conflictService
                .ResolveAssessedAsync(
                    conflict,
                    new ResolveConflictRequest(
                        ConflictId: conflictId,
                        Resolution: assessment.RecommendedResolution,
                        ResolvedBy: request.ResolvedBy,
                        Reason: request.Reason),
                    ct)
                .ConfigureAwait(false);

            if (updated is null || updated.ConflictId != conflictId || updated.Status is not ("Resolved" or "Dismissed"))
            {
                skippedReasons[conflictId] = "Conflict could not be resolved by the server.";
                continue;
            }

            resolvedConflictIds.Add(conflictId);
        }

        return new BulkResolveSecurityMasterConflictsResult(
            Requested: requestedConflictIds.Length,
            Eligible: eligibleCount,
            Resolved: resolvedConflictIds.Count,
            Skipped: requestedConflictIds.Length - resolvedConflictIds.Count,
            ResolvedConflictIds: resolvedConflictIds,
            SkippedReasons: skippedReasons);
    }

    private async Task<SecurityMasterConflictAssessmentDto?> AssessCurrentAsync(
        SecurityMasterConflict conflict,
        string? fundProfileId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fundProfileId))
        {
            return null;
        }

        var securityId = conflict.SecurityId;
        var detailTask = queryService.GetByIdAsync(securityId, ct);
        var economicTask = queryService.GetEconomicDefinitionByIdAsync(securityId, ct);
        var tradingTask = queryService.GetTradingParametersAsync(securityId, _timeProvider.GetUtcNow(), ct);
        await Task.WhenAll(detailTask, economicTask, tradingTask).ConfigureAwait(false);

        var detail = await detailTask.ConfigureAwait(false);
        if (detail is null || detail.SecurityId != securityId)
        {
            return null;
        }

        var impact = await impactReader.ReadAsync(detail, fundProfileId, ct).ConfigureAwait(false);
        if (!string.Equals(impact.FundProfileId, fundProfileId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return SecurityMasterConflictAssessmentPolicy.Assess(
            conflict, detail, await economicTask.ConfigureAwait(false), await tradingTask.ConfigureAwait(false), impact);
    }
}
