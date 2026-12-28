using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.ContractualIncome;

internal static class IncomeEvidence
{
    internal static void Validate(IncomeStudy study, IReadOnlyList<IncomeCandidate> universe)
    {
        if (study.AsOf == default || study.Horizon <= study.AsOf || UtcDate(study.KnowledgeCutoff) != study.AsOf
            || study.MaxPositions < 1 || study.Budget <= 0 || study.MaxWeight is <= 0 or > 1
            || study.FundingRate < 0 || !Enum.IsDefined(study.Objective) || !Enum.IsDefined(study.AllocationMethod) || universe.Count == 0)
            throw new ArgumentException("Require a dated, funded study with a positive horizon, valid limits and a nonempty universe.");

        ValidateCurve(study, study.DiscountCurve);
        if (study.DiscountCurve.Definition.Kind != SecurityCurveKind.Discount || study.DiscountCurve.Version.AsOf != study.AsOf)
            throw new ArgumentException("Roll-down requires a same-day discount curve.");

        if (study.AdditionalPaths.Count > 0)
        {
            if (study.AllocationMethod != IncomeAllocationMethod.GreedyV1 || study.Withdrawals is { Count: > 0 })
                throw new ArgumentException("Optimization and withdrawal coverage support only base and stress.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Base", "Stress" };
            var ids = universe.Select(c => c.BaseRun.RunId).ToHashSet();
            if (ids.Count != universe.Count || study.AdditionalPaths.Any(path =>
                string.IsNullOrWhiteSpace(path.Name) || !names.Add(path.Name) ||
                path.Overrides.Any(pair => !ids.Contains(pair.Key) || pair.Value is null)))
                throw new ArgumentException("Additional paths require distinct names and unambiguous base run IDs.");
        }

        var seen = new HashSet<(string, Guid)>();
        foreach (var candidate in universe)
        {
            var run = candidate.BaseRun;
            if (!seen.Add((run.SubjectKind, run.SubjectId)))
                throw new ArgumentException($"Duplicate exposure for {run.SubjectId}.");
        }
    }

    internal static ContractualCashFlowRunComparison? ValidateCandidate(IncomeStudy study, IncomeCandidate candidate)
    {
        var run = candidate.BaseRun;
        if (candidate.DirtyCost <= 0 || candidate.UnitCost <= 0 || candidate.AvailableUnits < 0
            || candidate.ExitCostBps is < 0 or >= 10000 || candidate.EntryCostBps < 0 || string.IsNullOrWhiteSpace(candidate.QuoteSource)
            || candidate.QuotedAt > study.KnowledgeCutoff || UtcDate(candidate.QuotedAt) != study.AsOf)
            throw new ArgumentException($"Invalid cost, liquidity or quote evidence for {run.SubjectId}.");
        ValidateRun(study, run);
        if (candidate.StressRun is not { } stress)
        {
            if (!ContractualCashFlowEngine.Verify(run))
                throw new ArgumentException($"Projection replay mismatch for {run.RunId}.");
            return null;
        }

        ValidateRun(study, stress);
        if (run.Result.Evidence.SourceVersion != stress.Result.Evidence.SourceVersion
            || run.Result.Evidence.SourceTermsHash != stress.Result.Evidence.SourceTermsHash
            || ContractualCashFlowEngine.Hash(run.Contract) != ContractualCashFlowEngine.Hash(stress.Contract))
            throw new ArgumentException($"Stress must use the same retained terms as {run.SubjectId}.");

        // The shared comparer checks subject, distinct run IDs and both retained replay hashes.
        var comparison = ContractualCashFlowRunComparer.Compare(run, stress);
        if (!comparison.LeftReplayVerified || !comparison.RightReplayVerified)
            throw new ArgumentException($"Projection replay mismatch for {run.SubjectId}.");
        return comparison;
    }

    private static void ValidateRun(IncomeStudy study, ContractualCashFlowRun run)
    {
        void Require(bool valid, string reason)
        {
            if (!valid)
                throw new ArgumentException($"Run {run.RunId} for {run.SubjectId}: {reason}");
        }

        Require(ContractualCashFlowSubjectKinds.IsSupported(run.SubjectKind)
            && run.SubjectId != Guid.Empty && run.RunId != Guid.Empty, "Unsupported subject or empty identity.");
        var prefix = run.SubjectKind == ContractualCashFlowSubjectKinds.Security
            ? $"security:{run.SubjectId}:version:" : $"loan:{run.SubjectId}:terms:";
        Require(run.Result.Evidence.SourceVersion.StartsWith(prefix, StringComparison.Ordinal)
            && run.Result.Evidence.SourceVersion.Length > prefix.Length, "Source version does not identify this subject.");
        Require(run.Request.ValuationDate == study.AsOf && run.Request.KnowledgeCutoff == study.KnowledgeCutoff
            && run.Contract.IssueDate <= study.AsOf && run.Request.Horizon is null,
            "Require an issued, full-life projection at the study cutoffs.");
        Require(run.Contract.Currency.Equals(study.DiscountCurve.Definition.Currency, StringComparison.OrdinalIgnoreCase),
            "Cross-currency conversion is unsupported.");
        Require(run.Request.ContractOverride is null && !run.Result.Evidence.HasContractOverride,
            "Hypothetical replacement terms are unsupported.");
        Require(run.Contract.Streams is [
            {
                Direction: CashFlowLegDirection.Receive, ExchangesPrincipal: true,
                NotionalSchedule: null or { Count: 0 }
            }], "Only one funded receive stream without notional resets is supported.");
        var stream = run.Contract.Streams[0];
        Require(stream.Advances?.All(a => a.Date <= study.AsOf) != false,
            "Future principal advances require a separate funding commitment.");
        Require(stream.IndexName is null
            ? stream.SpreadBps == 0 && stream.Resets is not { Count: > 0 }
            : !string.IsNullOrWhiteSpace(stream.IndexName) && stream.FixedRate is null && stream.RateSteps is not { Count: > 0 },
            "Ambiguous fixed and floating rate terms.");
        Require(run.Request.Exercises?.All(e => e.ExerciseDate > study.AsOf && e.NoticeDate >= study.AsOf) != false
            && run.Request.Prepayments?.All(p => p.StartDate > study.AsOf || p.StartDate == study.AsOf
                && p.Method != CashFlowPrepaymentMethod.Amount) != false, "Scenario cannot rewrite opening balances.");
        Require(run.Result.IsCalculated, string.Join(", ", run.Result.Blockers.Select(b => b.Code)));
        Require(run.Result.Evidence.Warnings.Count == 0, string.Join(", ", run.Result.Evidence.Warnings));
        var curves = run.Result.Evidence.Curves;
        var pins = run.Request.CurvePins ?? [];
        foreach (var curve in curves)
        {
            ValidateCurve(study, curve);
            Require(pins.Any(p => p.CurveId == curve.Definition.CurveId && p.CurveVersionId == curve.Version.CurveVersionId),
                "Projection curve has no immutable pin.");
        }
        foreach (var pin in pins)
        {
            var matches = curves.Where(c => c.Definition.CurveId == pin.CurveId
                && c.Version.CurveVersionId == pin.CurveVersionId).ToArray();
            Require(matches.Length == 1, "Missing or ambiguous pinned projection curve.");
            if (pin.BenchmarkKey == stream.IndexName)
                Require(matches[0].Definition.Kind == SecurityCurveKind.Forward
                    && matches[0].Definition.IndexName == stream.IndexName, "Forward index mismatch.");
        }
        if (stream.IndexName is not null && curves.Any(c => c.Definition.CurveKey == stream.IndexName))
            Require(pins.Any(p => p.BenchmarkKey == stream.IndexName), "Forward index must be explicitly pinned.");
        var future = run.Result.Events.Where(e => e.Date > study.AsOf).ToArray();
        Require(future.Length > 0 && future[0].OpeningBalance > 0 && future[^1].ClosingBalance == 0
            && future.All(e => e.NetCash >= 0 && e.ScheduledPrincipal >= 0 && e.AdvancedPrincipal == 0
                && e.Direction == CashFlowLegDirection.Receive
                && (e.Currency is null || string.Equals(e.Currency, run.Contract.Currency, StringComparison.OrdinalIgnoreCase))),
            "Require a positive opening balance, nonnegative receipts and full projected payoff.");
    }

    private static void ValidateCurve(IncomeStudy study, CashFlowCurveSnapshot curve)
    {
        var (definition, version) = curve;
        if (definition.CurveId == Guid.Empty || version.CurveVersionId == Guid.Empty
            || definition.CurveKey != version.CurveKey || definition.Interpolation != SecurityCurveInterpolation.Linear
            || !definition.Currency.Equals(study.DiscountCurve.Definition.Currency, StringComparison.OrdinalIgnoreCase)
            || version.AsOf == default || version.AsOf > study.AsOf || version.RecordedAt == default
            || definition.CreatedAt == default || version.RecordedAt > study.KnowledgeCutoff
            || version.SourcedAt > study.KnowledgeCutoff || definition.CreatedAt > study.KnowledgeCutoff)
            throw new ArgumentException($"Invalid or forward-looking curve evidence for {definition.CurveKey}.");
        SecurityCurveRules.Normalize(new DefineSecurityCurveRequest(definition.CurveKey, definition.Kind, definition.Currency,
            definition.IndexName, definition.Tenor, definition.DayCount, definition.Interpolation,
            definition.Source, definition.Description, definition.CreatedBy)
        { RatePolicy = definition.RatePolicy });
        SecurityCurveRules.Normalize(new PublishSecurityCurveVersionRequest(version.CurveId, version.AsOf,
            version.Points, version.Source, version.SourcedAt, version.PublishedBy), definition);
        foreach (var point in version.Points)
        {
            if (point.RateEvidence is not { } evidence)
                continue;
            var observation = evidence.Observation;
            if (observation is null || observation.RetrievedAt > version.RecordedAt
                || observation.VintageDate > UtcDate(version.RecordedAt))
                throw new ArgumentException($"Observation outside recorded cutoff for {definition.CurveKey}.");

            // Reuse ingestion's unit, index, economic date and publication checks for typed pillars.
            var publication = SecurityRateIngestionRules.BuildPublication(new(definition.CurveId, version.AsOf,
                evidence.ConstructionMethod, evidence.MethodDescription,
                [new(point.Date, observation, point.Value, point.Tenor)]), definition, evidence.ReviewedBy);
            if (publication.Points.Single().Value != point.Value)
                throw new ArgumentException($"Observation value mismatch for {definition.CurveKey}.");
        }
        if (SecurityCurveRules.ContentSha256(version.AsOf, version.Points) != version.ContentSha256)
            throw new ArgumentException($"Curve content mismatch for {definition.CurveKey}.");
    }

    private static DateOnly UtcDate(DateTimeOffset time) => DateOnly.FromDateTime(time.UtcDateTime);
}
