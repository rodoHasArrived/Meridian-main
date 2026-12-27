using Meridian.Contracts.Reconciliation;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Assessment of the aggregate accepted inside the individual matching tolerances.
/// This is a pure review decision. It cannot change a match, approve a profile or propose a journal.
/// </summary>
public static class StatementVariancePolicy
{
    public const string Id = StatementToleranceAbsorption.AggregateRuleId;
    public const int Version = 1;

    internal static StatementVarianceScope ScopeOf(CanonicalStatementImport import)
        => new(import.ImportId, import.FundAccountId, import.ExternalAccountId,
            import.StatementPeriodEnd == default ? import.StatementDate : import.StatementPeriodEnd,
            import.AccountingScope?.FundProfileId, import.AccountingScope?.LedgerBookId,
            import.AccountingScope?.AccountingPeriodId, import.AccountingScope?.AsOfDate);

    public static StatementVarianceDecision Evaluate(StatementVarianceScope? scope, StatementToleranceProfile? profile,
        StatementToleranceAbsorptionSummary? summary, string? currency)
    {
        if (profile is null || summary?.ByCurrency is null || summary.ByCurrency.Any(row => row is null))
            return Blocked(scope, "MissingVarianceInput");
        if (summary.ByCurrency.Any(row => row.Count < 0 || row.Total < 0m || row.Largest < 0m
                || row.Largest > row.Total || (row.Count == 0 && row.Total > 0m))
            || summary.ByCurrency.Sum(row => (long)row.Count) > int.MaxValue)
            return Blocked(scope, "InvalidVarianceInput");
        var code = string.IsNullOrWhiteSpace(currency) ? null : currency.Trim().ToUpperInvariant();
        var amount = code is null ? null : summary.In(code);
        return EvaluateV1(scope, new(profile.ProfileId, profile.Version, profile.AbsorbedVarianceCap, code,
            summary.Count, amount?.Total ?? 0m, summary.Count - (amount?.Count ?? 0)));
    }

    /// <summary>Re-evaluate retained facts and limits, without consulting the live profile catalog.</summary>
    public static StatementVarianceDecision Replay(ExecutedStatementTolerancePolicy? receipt, StatementVarianceScope expected)
    {
        if (receipt?.Aggregate is not { Scope: { } scope, Inputs: { } inputs } decision)
            return Blocked(expected, "MissingVarianceEvidence");
        if (decision.PolicyId != Id || decision.Version != 1)
            return Blocked(expected, "UnsupportedVariancePolicy");
        if (expected != scope || scope.PeriodEnd != receipt.EffectiveDate
            || inputs.ProfileId != receipt.ProfileId || inputs.ProfileVersion != receipt.Version)
            return Blocked(expected, "VarianceScopeMismatch");
        var replay = EvaluateV1(scope, inputs);
        return replay == decision ? replay : Blocked(expected, "VarianceDecisionMismatch");
    }

    private static StatementVarianceDecision EvaluateV1(StatementVarianceScope? scope, StatementVarianceInputs inputs)
    {
        if (scope is null || string.IsNullOrWhiteSpace(scope.ImportId) || scope.PeriodEnd == default
            || string.IsNullOrWhiteSpace(inputs.ProfileId) || inputs.ProfileVersion < 1)
            return Blocked(scope, "MissingVarianceInput");
        // Standalone imports predate accounting links. Once a link is supplied, all four
        // dimensions are mandatory so that a partial scope cannot appear within tolerance.
        if ((scope.FundProfileId is not null || scope.LedgerBookId.HasValue
             || scope.AccountingPeriodId.HasValue || scope.AccountingAsOf.HasValue)
            && (string.IsNullOrWhiteSpace(scope.FundProfileId)
                || scope.LedgerBookId is not { } bookId || bookId == Guid.Empty
                || scope.AccountingPeriodId is not { } periodId || periodId == Guid.Empty
                || scope.AccountingAsOf is not { } asOf || asOf == default))
            return Blocked(scope, "IncompleteAccountingScope");
        if (scope.AccountingAsOf is { } accountingDate && accountingDate != scope.PeriodEnd)
            return Blocked(scope, "VarianceScopeMismatch");
        if (inputs.Limit < 0m || inputs.Count < 0 || inputs.ComparableAmount < 0m
            || inputs.NonComparableCount < 0 || inputs.NonComparableCount > inputs.Count
            || (inputs.NonComparableCount == inputs.Count && inputs.ComparableAmount != 0m)
            || (inputs.Currency is null && inputs.NonComparableCount != inputs.Count))
            return Blocked(scope, "InvalidVarianceInput");

        var code = StatementToleranceAbsorption.BreakCodeFor(inputs.Limit, inputs.ComparableAmount, inputs.NonComparableCount > 0);
        var outcome = code is not null ? StatementVarianceOutcome.RequiresReview
            : inputs.Limit.HasValue ? StatementVarianceOutcome.WithinLimit : StatementVarianceOutcome.NoLimit;
        return new(Id, 1, scope, inputs, outcome,
            code ?? (inputs.Limit.HasValue ? "WithinAggregateLimit" : "NoAggregateLimitConfigured"), code);
    }

    private static StatementVarianceDecision Blocked(StatementVarianceScope? scope, string reason)
        => new(Id, Version, scope, null, StatementVarianceOutcome.Blocked, reason, null);
}
