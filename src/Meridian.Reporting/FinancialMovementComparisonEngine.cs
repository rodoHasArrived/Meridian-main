using System.Collections.Immutable;
using Meridian.Contracts.Integrity;

namespace Meridian.Reporting;

/// <summary>
/// Reconciles two retained financial measures from their journal attributions. A balanced residual
/// cannot mask unsupported offsetting changes. Incompatible runs have no monetary delta.
/// </summary>
public static class FinancialMovementComparisonEngine
{
    public const string ExplanationVersion = "statement-movement/v1";

    internal static (decimal? Residual, string Status) Reconcile(
        decimal? movement, decimal explained, bool compatible, bool unsupported)
    {
        var residual = movement - explained;
        return (residual, !compatible ? "Incompatible" : unsupported || residual != 0m ? "Unexplained" : "Reconciled");
    }

    public static FinancialMovementComparisonDto Compare(
        FinancialMovementInput baseline, FinancialMovementInput current, DateTimeOffset retainedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);
        var prior = baseline.Run;
        var next = current.Run;
        if (!Known(prior.Report.RunId) || !Known(next.Report.RunId) || prior.Report.RunId == next.Report.RunId)
            throw new ArgumentException("Choose two different retained report runs.");
        if (baseline.Measure.Statement != current.Measure.Statement || baseline.Measure.RowKey != current.Measure.RowKey
            || baseline.Measure.Measure != current.Measure.Measure)
            throw new ArgumentException("Choose the same financial statement row and measure in both reports.");

        var dimensions = Differences(baseline, current);
        var compatible = dimensions.All(static dimension => dimension.Compatible);
        var warnings = ImmutableArray.CreateBuilder<string>();
        var changes = ImmutableArray.CreateBuilder<FinancialMovementContributionDto>();
        decimal? movement = null;
        if (compatible)
        {
            movement = current.Amount - baseline.Amount;
            var before = Index(baseline, warnings);
            var after = Index(current, warnings);
            foreach (var id in before.Keys.Union(after.Keys).Order())
            {
                var left = before.GetValueOrDefault(id) ?? [];
                var right = after.GetValueOrDefault(id) ?? [];
                var existed = baseline.JournalFingerprints.TryGetValue(id, out var oldHash);
                var exists = current.JournalFingerprints.TryGetValue(id, out var newHash);
                var shared = existed && exists;
                var sameJournal = shared && Sha256Digest.FixedEquals(oldHash!, newHash!);
                if (sameJournal && Identical(left, right))
                    continue;

                // A changed posting under the same immutable id is never a new journal.
                // Removing a prior posting from a cumulative history is also unexplained.
                var changedFxTreatment = sameJournal && prior.Report.PeriodId == next.Report.PeriodId
                    && current.Measure.Statement == "Cash Bridge"
                    && baseline.CashFxRevaluationJournalIds.Contains(id) != current.CashFxRevaluationJournalIds.Contains(id);
                var kind = shared && !sameJournal || !exists && next.Cutoff >= prior.Cutoff ? "Unexplained"
                    : sameJournal && prior.Report.PeriodId != next.Report.PeriodId && (left.Length == 0 || right.Length == 0) ? "Period"
                    : changedFxTreatment ? "FX treatment"
                    : sameJournal ? "Unexplained"
                    : "Journal";
                if (kind == "Unexplained")
                    warnings.Add($"Journal {id:D} changed, disappeared, or has inconsistent attribution. Review the retained lines.");
                Add(left, prior.Report.RunId, -1m, kind);
                Add(right, next.Report.RunId, 1m, kind);
            }
        }
        var explained = changes.Where(static change => change.Kind != "Unexplained").Sum(static change => change.Amount);
        var (residual, status) = Reconcile(movement, explained, compatible, warnings.Count != 0);
        return new("", ExplanationVersion, retainedAtUtc, prior, next, current.Measure, status, baseline.Amount,
            current.Amount, movement, explained, residual, dimensions, changes.ToImmutable(), warnings.ToImmutable());

        void Add(FinancialMovementPart[] parts, string runId, decimal sign, string kind)
        {
            foreach (var part in parts)
                changes.Add(new($"part-{changes.Count + 1}", kind == "Journal" ? part.Kind : kind, part.Category, runId,
                    part.JournalEntryId, part.LedgerEntryIds, sign * part.Amount));
        }
    }

    private static Dictionary<Guid, FinancialMovementPart[]> Index(
        FinancialMovementInput input, ImmutableArray<string>.Builder warnings)
    {
        if (input.Parts.Sum(static part => part.Amount) != input.Amount)
            warnings.Add($"Journal contributions do not reproduce the retained amount for run {input.Run.Report.RunId}.");
        foreach (var part in input.Parts)
        {
            if (part.JournalEntryId == Guid.Empty || !input.JournalFingerprints.TryGetValue(part.JournalEntryId, out var hash)
                || !Sha256Digest.IsCanonical(hash) || !Known(part.Category)
                || part.Kind is not ("Journal" or "Reclassification" or "Adjustment" or "Exchange rate")
                || part.LedgerEntryIds.IsDefaultOrEmpty || part.LedgerEntryIds.Contains(Guid.Empty)
                || part.LedgerEntryIds.Distinct().Count() != part.LedgerEntryIds.Length)
                throw new InvalidDataException("A journal movement lacks unique retained support.");
        }
        return input.Parts.GroupBy(static part => part.JournalEntryId).ToDictionary(group => group.Key,
            group => group.OrderBy(part => part.Category, StringComparer.Ordinal)
                .ThenBy(part => part.LedgerEntryIds[0]).ThenBy(part => part.Amount).ToArray());
    }

    private static bool Identical(FinancialMovementPart[] left, FinancialMovementPart[] right)
        => left.Length == right.Length && left.Zip(right).All(pair =>
            pair.First.Kind == pair.Second.Kind && pair.First.Category == pair.Second.Category && pair.First.Amount == pair.Second.Amount
            && pair.First.LedgerEntryIds.SequenceEqual(pair.Second.LedgerEntryIds));

    private static ImmutableArray<ReportingIncomeComparisonDifferenceDto> Differences(
        FinancialMovementInput baseline, FinancialMovementInput current)
    {
        var prior = baseline.Run;
        var next = current.Run;
        var samePeriod = prior.Report.PeriodId == next.Report.PeriodId;
        var validPeriods = ValidPeriod(prior) && ValidPeriod(next)
            && (samePeriod
                ? prior.PeriodStart == next.PeriodStart && prior.PeriodEnd == next.PeriodEnd && prior.Cutoff == next.Cutoff
                : prior.PeriodEnd < next.PeriodStart);
        return
        [
            new("Period", Interval(prior), Interval(next), validPeriods,
                !validPeriods ? "Use the same cutoff for a revision, or select two ordered, non-overlapping periods."
                : samePeriod ? "Same period and cutoff." : "Two separate periods. Activity measures compare the selected windows."),
            new("Population", prior.Report.Population, next.Report.Population,
                Known(baseline.PopulationIdentity) && baseline.PopulationIdentity == current.PopulationIdentity,
                "The fund, entity, consolidation, and retained dimensions must match."),
            Match("Accounting basis", prior.Report.AccountingBasis, next.Report.AccountingBasis),
            Match("Currency", prior.Report.Currency, next.Report.Currency),
            Match("Ledger book", prior.BookId, next.BookId),
            Match("Methodology", prior.Methodology, next.Methodology)
        ];
    }

    private static bool ValidPeriod(FinancialMovementRunDto run)
        => Known(run.Report.PeriodId) && run.PeriodStart != default && run.PeriodStart <= run.Cutoff
            && run.Cutoff <= run.PeriodEnd && Known(run.CheckpointId)
            && run.Report.AsOfDate == FormattableString.Invariant($"{run.Cutoff.UtcDateTime:yyyy-MM-dd}");

    private static string Interval(FinancialMovementRunDto run) =>
        FormattableString.Invariant($"{run.Report.PeriodId} / {run.PeriodStart:yyyy-MM-dd} through {run.Cutoff:O}");

    private static ReportingIncomeComparisonDifferenceDto Match(string name, string a, string b)
    {
        var same = Known(a) && a == b;
        return new(name, a, b, same, same ? "Same retained scope." : $"The retained {name.ToLowerInvariant()} is missing or differs.");
    }

    private static bool Known(string? text) => !string.IsNullOrWhiteSpace(text)
        && !string.Equals(text, "Unknown", StringComparison.OrdinalIgnoreCase);
}
