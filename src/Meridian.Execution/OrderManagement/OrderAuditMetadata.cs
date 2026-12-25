using System.Globalization;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Execution.OrderManagement;

/// <summary>
/// Audit-metadata projections for the OMS order lifecycle: the shared per-order fields
/// every lifecycle entry carries, and the amendment-specific additions.
/// </summary>
internal static class OrderAuditMetadata
{
    /// <summary>
    /// Adds the authority a lifecycle command (such as a kill-switch cancellation) ran under to
    /// its audit metadata.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> WithCommandAuthority(
        IReadOnlyDictionary<string, string>? metadata,
        OrderSubmissionAuthority authority)
    {
        var merged = metadata is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);
        merged["commandOrigin"] = authority.Origin.ToString();
        merged["commandActor"] = authority.Actor;
        merged["commandCorrelationId"] = authority.CorrelationId;
        return merged;
    }

    /// <summary>Audit key prefix for the display-only provider disagreement annotation.</summary>
    internal const string ProviderDisputePrefix = "providerDispute.";

    /// <summary>
    /// Adds the live provider disagreement in force at dispatch to submission audit metadata. The
    /// annotation records evidence only; it never changes the order's outcome. Returns the input
    /// unchanged when there is no disagreement.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? WithProviderDispute(
        IReadOnlyDictionary<string, string>? metadata,
        Meridian.Contracts.DataQuality.ProviderDisagreementEvidence? dispute)
    {
        if (dispute is null)
            return metadata;
        var merged = metadata is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);
        merged[ProviderDisputePrefix + "providers"] = $"{dispute.Provider1}/{dispute.Provider2}";
        merged[ProviderDisputePrefix + "field"] = dispute.Field;
        merged[ProviderDisputePrefix + "magnitudeBps"] = dispute.MagnitudeBasisPoints.ToString(CultureInfo.InvariantCulture);
        merged[ProviderDisputePrefix + "tolerancePercent"] = dispute.TolerancePercent.ToString(CultureInfo.InvariantCulture);
        merged[ProviderDisputePrefix + "observedAtUtc"] = dispute.ObservedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        if (dispute.RecordedAt is { } recordedAt)
            merged[ProviderDisputePrefix + "recordedAtUtc"] = recordedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        if (dispute.AssetClass is { Length: > 0 } assetClass)
            merged[ProviderDisputePrefix + "assetClass"] = assetClass;
        return merged;
    }

    internal static IReadOnlyDictionary<string, string>? BuildOrderLifecycleAuditMetadata(
        OrderState? state,
        ExecutionReport? report)
    {
        if (state is null && report is null)
        {
            return null;
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (state is not null)
        {
            metadata["orderQuantity"] = state.Quantity.ToString("G29");
            metadata["filledQuantity"] = state.FilledQuantity.ToString("G29");
            metadata["orderType"] = state.Type.ToString();
            metadata["side"] = state.Side.ToString();
        }

        if (report is not null)
        {
            metadata["reportType"] = report.ReportType.ToString();
            metadata["reportStatus"] = report.OrderStatus.ToString();
            metadata["gatewayOrderId"] = report.GatewayOrderId ?? string.Empty;
        }

        return metadata;
    }

    internal static IReadOnlyDictionary<string, string> BuildOrderModificationAuditMetadata(
        OrderModification modification,
        OrderState state,
        ExecutionReport? report,
        IReadOnlyList<string>? riskWarnings = null,
        RiskValidationResult? riskDecision = null)
    {
        var metadata = new Dictionary<string, string>(
            BuildOrderLifecycleAuditMetadata(state, report) ?? new Dictionary<string, string>(),
            StringComparer.OrdinalIgnoreCase);

        // Structured violations, when the caller has a decision to attribute. A composite rejection
        // headlines the highest-severity rule and keeps the others in Violations, so without these
        // an amendment refused partly on a fat-finger breach records no trace of it and the rule
        // reports Healthy while actively rejecting amendments. Placement already does this; the
        // amendment path is the same claim about the same rules.
        if (riskDecision is { } decision && BuildRiskDecisionAuditMetadata(decision) is { } riskMetadata)
        {
            foreach (var (key, value) in riskMetadata)
            {
                metadata[key] = value;
            }
        }

        metadata["newQuantity"] = modification.NewQuantity?.ToString("G29") ?? string.Empty;
        metadata["newLimitPrice"] = modification.NewLimitPrice?.ToString("G29") ?? string.Empty;
        metadata["newStopPrice"] = modification.NewStopPrice?.ToString("G29") ?? string.Empty;
        metadata["newTrail"] = modification.NewTrail?.ToString("G29") ?? string.Empty;

        if (riskWarnings is { Count: > 0 })
        {
            metadata["riskWarnings"] = string.Join("; ", riskWarnings);
        }

        return metadata;
    }

    internal static IReadOnlyDictionary<string, string>? BuildOrderSubmittedAuditMetadata(
        ExecutionControlDecision? operatorControlDecision,
        LiveOrderReadinessDecision? liveOrderReadinessDecision,
        OrderSubmissionAuthorityRecord? authority = null,
        RiskValidationResult? riskDecision = null)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AppendRiskEvaluationMetadata(metadata, riskDecision);
        if (authority is not null)
        {
            metadata["orderOrigin"] = authority.Origin.ToString();
            if (authority.GrantFundAccountId is { } grantedAccount)
                metadata["accountGrant"] = grantedAccount.ToString();
            if (authority.GrantSource is { } grantSource)
                metadata["accountGrantSource"] = grantSource;
            if (authority.ReleasedFrom is { } parked)
                metadata["releasedFromOrigin"] = parked.Origin.ToString();
        }

        if (!string.IsNullOrWhiteSpace(operatorControlDecision?.AppliedManualOverrideId))
        {
            metadata["manualOverrideId"] = operatorControlDecision.AppliedManualOverrideId;
            metadata["controlDecision"] = "approved-by-manual-override";
        }

        if (!string.IsNullOrWhiteSpace(liveOrderReadinessDecision?.EvidenceReference))
        {
            metadata["liveReadinessDecision"] = "approved";
            metadata["liveReadinessEvidenceReference"] = liveOrderReadinessDecision.EvidenceReference;
        }

        return metadata.Count == 0 ? null : metadata;
    }

    /// <summary>
    /// Retains what pre-trade risk concluded about an order that was allowed to route: the
    /// verdict, and for every rule evaluated its outcome and the figures it reported. Without it
    /// an admitted order keeps no record of which limits it was checked against.
    /// <para>
    /// Keys start <c>risk.</c>, apart from the <c>violation.</c> keys that rule status reads from
    /// refusals. A rule that reported no figure writes no <c>observed</c> key: absent means not
    /// reported, never zero. A validator that reports no rules is recorded as such instead of as a
    /// count of zero.
    /// </para>
    /// </summary>
    internal static void AppendRiskEvaluationMetadata(
        Dictionary<string, string> metadata, RiskValidationResult? riskDecision)
    {
        if (riskDecision is null)
        {
            // No validator is configured on this order manager. Said outright, so the absence of
            // rule evidence is not mistaken for a clean evaluation.
            metadata[RiskDecisionKey] = RiskNotEvaluated;
            return;
        }

        metadata[RiskDecisionKey] = riskDecision.Decision.ToString();
        var evaluations = riskDecision.Evaluations;
        if (evaluations.Count == 0)
        {
            metadata[RiskRulesEvaluatedKey] = RiskRulesNotReported;
            return;
        }

        metadata[RiskRulesEvaluatedKey] = evaluations.Count.ToString(CultureInfo.InvariantCulture);
        for (var i = 0; i < evaluations.Count; i++)
        {
            var evaluation = evaluations[i];
            var prefix = string.Create(CultureInfo.InvariantCulture, $"risk.rule.{i}");
            metadata[$"{prefix}.name"] = evaluation.RuleName;
            metadata[$"{prefix}.outcome"] = evaluation.Outcome.ToString();
            if (!string.IsNullOrWhiteSpace(evaluation.Code))
                metadata[$"{prefix}.code"] = evaluation.Code;
            if (evaluation.ObservedValue is { } observed)
                metadata[$"{prefix}.observed"] = observed.ToString("G29", CultureInfo.InvariantCulture);
            if (evaluation.LimitValue is { } limit)
                metadata[$"{prefix}.limit"] = limit.ToString("G29", CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(evaluation.Measure))
                metadata[$"{prefix}.measure"] = evaluation.Measure;
        }
    }

    internal const string RiskDecisionKey = "risk.decision";
    internal const string RiskRulesEvaluatedKey = "risk.rules.evaluated";
    internal const string RiskNotEvaluated = "NotEvaluated";
    internal const string RiskRulesNotReported = "NotReported";

    internal static IReadOnlyDictionary<string, string> BuildOrderRejectedByControlAuditMetadata(
        ExecutionControlDecision operatorControlDecision)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["controlDecision"] = "rejected-by-operator-controls"
        };

        if (!string.IsNullOrWhiteSpace(operatorControlDecision.RejectCode))
        {
            metadata["rejectCode"] = operatorControlDecision.RejectCode;
        }

        return metadata;
    }

    internal static IReadOnlyDictionary<string, string> BuildLiveOrderReadinessRejectedAuditMetadata(
        LiveOrderReadinessDecision liveOrderReadinessDecision)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["liveReadinessDecision"] = "rejected",
            ["rejectCode"] = "LIVE_ORDER_READINESS_REJECTED"
        };

        if (!string.IsNullOrWhiteSpace(liveOrderReadinessDecision.EvidenceReference))
        {
            metadata["liveReadinessEvidenceReference"] = liveOrderReadinessDecision.EvidenceReference;
        }

        return metadata;
    }
    internal static string BuildOrderAuditScope(OrderRequest request, string? runId) =>
        BuildOrderAuditScope(request.Symbol, request.StrategyId, runId, includeRunSegment: true);

    internal static string BuildOrderAuditScope(OrderState state) =>
        BuildOrderAuditScope(state.Symbol, state.StrategyId, runId: null, includeRunSegment: false);

    internal static string BuildOrderAuditScope(
        string? symbolValue,
        string? strategyId,
        string? runId,
        bool includeRunSegment)
    {
        var symbol = string.IsNullOrWhiteSpace(symbolValue) ? "symbol:unknown" : $"symbol:{symbolValue.Trim().ToUpperInvariant()}";
        var strategy = string.IsNullOrWhiteSpace(strategyId) ? "strategy:unknown" : $"strategy:{strategyId.Trim()}";
        if (!includeRunSegment)
        {
            return $"{strategy}/{symbol}";
        }

        var run = string.IsNullOrWhiteSpace(runId) ? "run:unknown" : $"run:{runId.Trim()}";
        return $"{run}/{strategy}/{symbol}";
    }

    /// <summary>
    /// Serializes the whole decision into the rejection audit: the headline names one breach, but
    /// every rule is evaluated before a decision is taken, so a rejection can carry several.
    /// Without these fields a breach behind the headline exists only on the transient
    /// <see cref="OrderResult"/> and never reaches rule status or history.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? BuildRiskDecisionAuditMetadata(
        RiskValidationResult decision)
    {
        if (decision.Violations.Count == 0 && decision.Warnings.Count == 0)
        {
            return null;
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["decisionSource"] = "risk",
            ["decision"] = decision.Decision.ToString(),
        };

        AppendRiskWarningsMetadata(metadata, decision.Warnings);

        if (decision.Violations.Count == 0)
        {
            return metadata;
        }

        // Invariant culture on the numerics: a WAL written under one locale has to parse under
        // another, and these are read back by the status projection.
        metadata["violation.count"] = decision.Violations.Count.ToString(CultureInfo.InvariantCulture);
        for (var i = 0; i < decision.Violations.Count; i++)
        {
            var violation = decision.Violations[i];
            var prefix = string.Create(CultureInfo.InvariantCulture, $"violation.{i}");
            metadata[$"{prefix}.rule"] = violation.RuleName;
            metadata[$"{prefix}.code"] = violation.Code;
            metadata[$"{prefix}.message"] = violation.Message;
            metadata[$"{prefix}.severity"] = violation.Severity.ToString();

            if (violation.ObservedValue is { } observed)
            {
                metadata[$"{prefix}.observed"] = observed.ToString(CultureInfo.InvariantCulture);
            }

            if (violation.LimitValue is { } limit)
            {
                metadata[$"{prefix}.limit"] = limit.ToString(CultureInfo.InvariantCulture);
            }
        }

        return metadata;
    }

    internal static void AppendRiskWarningsMetadata(
        IDictionary<string, string> metadata,
        IReadOnlyList<string> warnings)
    {
        for (var i = 0; i < warnings.Count; i++)
        {
            metadata[$"warning{i + 1}"] = warnings[i];
        }
    }

}
