using System.Globalization;
using Meridian.Domain.Reconciliation;
using Meridian.FSharp.Ledger;
using BreakRecord = Meridian.Domain.Reconciliation.BreakRecord;
using ReconciliationRun = Meridian.Domain.Reconciliation.ReconciliationRun;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// The canonical reconciliation matching floor. Matches positions and cash entries captured from
/// multiple sources (prime / custodian / administrator / internal ledger) for one business date
/// with the semantics the W9-INGEST-009 statement/ledger sided matcher inherits via
/// <see cref="ReconciliationMatchKernel"/>:
/// <list type="bullet">
/// <item>populations are <b>sided</b> — a candidate pair must span two different source snapshots,
/// so a row never matches its own source and duplicated rows inside one feed surface as breaks;</item>
/// <item>tolerance candidates are <b>scored</b> and assigned best-first with stable tie-breakers
/// instead of first-encountered-wins;</item>
/// <item>unmatched residuals are probed for bounded <b>one-to-many / many-to-one split groups</b>
/// whose shape (anchor, legs, residual) is recorded in <see cref="MatchEvidence"/> attributes;</item>
/// <item>cash timing consults the <see cref="IAccountingCalendar"/>: the exact stage requires the
/// same accounting period, settlement windows of a day or longer also admit counterparts within
/// the window measured in business days (a Friday wire and its Monday posting are one business
/// day apart, not three calendar days), and evidence carries business-day distance alongside
/// wall-clock deltas;</item>
/// <item>currencies must agree before amounts are compared, so fail-closed FX normalization (a line
/// kept in its source currency because no rate was available) surfaces as a break instead of a
/// cross-currency mismatch;</item>
/// <item>match-group, break, and evidence identifiers are content-derived from the run's
/// idempotency key, snapshot version, rule, and member ids — re-evaluating the same run yields
/// identical artifacts, making re-runs idempotent.</item>
/// </list>
/// The F# <see cref="SnapshotMatching"/> kernel decides which rows match; this class supplies the
/// rows and calendar and records matches, breaks and evidence.
/// </summary>
public sealed partial class ReconciliationMatchingEngine
{
    private const string ExactPositionRuleId = "exact-position-v1";
    private const string PositionSplitRuleId = "position-split-v1";
    private const string PositionBreakRuleId = "true-break-position-v1";
    private const string ExactCashRuleId = "exact-cash-v1";
    private const string CashSplitRuleId = "cash-split-v1";
    private const string FuzzyReferenceRuleId = "fuzzy-reference-v1";
    private const string CashBreakRuleId = "true-break-v1";

    private const int MaxSplitLegs = 4;

    // Beyond this many unmatched entries in one account bucket, the comment-containment probe of
    // the fuzzy stage is skipped (reference-equality probes still run): comment containment is the
    // only quadratic-with-large-constants stage left and it exists for operator hints, not
    // correctness.
    private const int MaxFuzzyCommentPopulation = 256;

    private readonly IAccountingCalendar _calendar;

    public ReconciliationMatchingEngine(IAccountingCalendar? calendar = null) =>
        _calendar = calendar ?? BusinessDayAccountingCalendar.Default;

    public (IReadOnlyList<MatchGroup> matches, IReadOnlyList<BreakRecord> breaks, IReadOnlyList<MatchEvidence> evidence) Run(
        ReconciliationRun run,
        MatchingTolerances tolerances) => Run(run, tolerances.ToStatementToleranceProfile());

    public (IReadOnlyList<MatchGroup> matches, IReadOnlyList<BreakRecord> breaks, IReadOnlyList<MatchEvidence> evidence) Run(
        ReconciliationRun run,
        StatementToleranceProfile toleranceProfile)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(toleranceProfile);

        var effectiveRun = run with
        {
            ToleranceProfileId = toleranceProfile.ProfileId,
            ToleranceProfileVersion = toleranceProfile.Version
        };
        var seed = string.Join(
            ':',
            effectiveRun.IdempotencyKey,
            effectiveRun.SnapshotVersion.ToString(CultureInfo.InvariantCulture),
            toleranceProfile.ProfileId,
            toleranceProfile.Version.ToString(CultureInfo.InvariantCulture));
        var accumulator = new MatchAccumulator(seed, toleranceProfile);

        MatchPositions(effectiveRun, toleranceProfile, accumulator);
        MatchCash(effectiveRun, toleranceProfile, accumulator);

        return (accumulator.Matches, accumulator.Breaks, accumulator.Evidence);
    }

    // ── Positions ──────────────────────────────────────────────────────────────

    private void MatchPositions(ReconciliationRun run, StatementToleranceProfile profile, MatchAccumulator accumulator)
    {
        var sided = new List<SidedPosition>();
        for (var order = 0; order < run.SourceSnapshots.Count; order++)
        {
            var snapshot = run.SourceSnapshots[order];
            foreach (var position in snapshot.Positions)
            {
                sided.Add(new SidedPosition(position, snapshot.SnapshotId, snapshot.SourceType, order));
            }
        }

        foreach (var instrumentGroup in sided
            .GroupBy(static p => p.Position.InstrumentCanonicalId, StringComparer.Ordinal)
            .OrderBy(static g => g.Key, StringComparer.Ordinal))
        {
            var positions = instrumentGroup.ToArray();
            var consumed = new HashSet<string>(StringComparer.Ordinal);

            MatchExactPositionGroups(positions, consumed, accumulator);
            MatchScoredPositionPairs(positions, consumed, profile, accumulator);
            MatchPositionSplits(positions, consumed, profile, accumulator);
            EmitPositionBreaks(positions, consumed, accumulator);
        }
    }

    private static void MatchExactPositionGroups(
        SidedPosition[] positions,
        HashSet<string> consumed,
        MatchAccumulator accumulator)
    {
        foreach (var rows in SnapshotMatching.ExactPositions(Lines(positions)))
        {
            var members = Array.ConvertAll(rows, row => positions[row]);
            var memberIds = members.Select(static m => m.Position.PositionId).ToArray();
            var memberKeys = members.Select(static m => m.Key).ToArray();
            var evidence = accumulator.AddEvidence(
                "Exact",
                ExactPositionRuleId,
                "Exact position tuple match.",
                0m,
                memberKeys,
                new Dictionary<string, string>
                {
                    ["matchShape"] = memberIds.Length == 2 ? "one-to-one" : "cross-source-group",
                    ["positionIds"] = string.Join(",", memberIds),
                    ["sources"] = string.Join(",", members.Select(static m => m.Source.ToString()).Distinct())
                });
            accumulator.AddMatch(BreakClassification.Matched, "Exact", ExactPositionRuleId, null, memberIds, [], memberKeys, evidence);
            consumed.UnionWith(memberKeys);
        }
    }

    private static void MatchScoredPositionPairs(
        SidedPosition[] positions,
        HashSet<string> consumed,
        StatementToleranceProfile profile,
        MatchAccumulator accumulator)
    {
        var open = Array.FindAll(positions, p => !consumed.Contains(p.Key));
        var limits = profile.PositionRules.Select(static rule => rule.Limits).ToArray();
        foreach (var pair in SnapshotMatching.PositionPairs(Lines(open), limits))
        {
            var left = open[pair.Left];
            var right = open[pair.Right];
            var rule = profile.PositionRules[pair.Rule];
            var memberIds = new[] { left.Position.PositionId, right.Position.PositionId };
            var memberKeys = new[] { left.Key, right.Key };
            var evidence = accumulator.AddEvidence(
                "Tolerance",
                rule.RuleId,
                $"Position tolerance rule {rule.RuleId} allowed quantity/price/market value deltas.",
                pair.MaxDelta,
                memberKeys,
                new Dictionary<string, string>
                {
                    ["toleranceProfileId"] = accumulator.ProfileId,
                    ["toleranceProfileVersion"] = accumulator.ProfileVersionText,
                    ["toleranceRuleId"] = rule.RuleId,
                    ["matchShape"] = "one-to-one",
                    ["quantityDelta"] = Invariant(pair.QuantityDelta),
                    ["priceDelta"] = Invariant(pair.PriceDelta),
                    ["marketValueDelta"] = Invariant(pair.MarketValueDelta),
                    ["score"] = Invariant(pair.Score),
                    ["leftPositionId"] = left.Position.PositionId,
                    ["rightPositionId"] = right.Position.PositionId,
                    ["leftSource"] = left.Source.ToString(),
                    ["rightSource"] = right.Source.ToString()
                });
            accumulator.AddMatch(
                BreakClassification.MatchedWithinTolerance,
                "Tolerance",
                rule.RuleId,
                rule.RuleId,
                memberIds,
                [],
                memberKeys,
                evidence);
            consumed.UnionWith(memberKeys);
        }
    }

    private static void MatchPositionSplits(
        SidedPosition[] positions,
        HashSet<string> consumed,
        StatementToleranceProfile profile,
        MatchAccumulator accumulator)
    {
        var open = Array.FindAll(positions, p => !consumed.Contains(p.Key));
        var limits = profile.PositionRules.Select(static rule => rule.Limits).ToArray();
        foreach (var split in SnapshotMatching.PositionSplits(Lines(open), limits, MaxSplitLegs, ReconciliationMatchKernel.MaxSplitSearchCandidates))
        {
            var rule = profile.PositionRules[split.Rule];
            var anchor = open[split.Anchor];
            var legPositions = Array.ConvertAll(split.Legs, row => open[row]);
            var legSource = legPositions[0];
            var legMarketValue = legPositions.Sum(static p => p.Position.MarketValue);
            var marketValueDelta = Math.Abs(anchor.Position.MarketValue - legMarketValue);
            var legIds = legPositions.Select(static p => p.Position.PositionId).OrderBy(static id => id, StringComparer.Ordinal).ToArray();
            var memberIds = new[] { anchor.Position.PositionId }.Concat(legIds).ToArray();
            var memberKeys = new[] { anchor.Key }.Concat(legPositions.Select(static p => p.Key)).ToArray();
            var shape = anchor.SourceOrder <= legSource.SourceOrder ? "one-to-many" : "many-to-one";
            var evidence = accumulator.AddEvidence(
                "Split",
                PositionSplitRuleId,
                $"Position split: {legIds.Length} {legSource.Source} lots aggregate to one {anchor.Source} position within tolerance rule {rule.RuleId}.",
                Math.Abs(split.Residual),
                memberKeys,
                new Dictionary<string, string>
                {
                    ["matchShape"] = shape,
                    ["anchorPositionId"] = anchor.Position.PositionId,
                    ["anchorSource"] = anchor.Source.ToString(),
                    ["legPositionIds"] = string.Join(",", legIds),
                    ["legSource"] = legSource.Source.ToString(),
                    ["quantityResidual"] = Invariant(split.Residual),
                    ["marketValueDelta"] = Invariant(marketValueDelta),
                    ["toleranceProfileId"] = accumulator.ProfileId,
                    ["toleranceProfileVersion"] = accumulator.ProfileVersionText,
                    ["toleranceRuleId"] = rule.RuleId
                });
            accumulator.AddMatch(
                BreakClassification.MatchedWithinTolerance,
                "Split",
                PositionSplitRuleId,
                rule.RuleId,
                memberIds,
                [],
                memberKeys,
                evidence);
            consumed.UnionWith(memberKeys);
        }
    }

    private static void EmitPositionBreaks(
        SidedPosition[] positions,
        HashSet<string> consumed,
        MatchAccumulator accumulator)
    {
        var unresolved = positions
            .Where(p => !consumed.Contains(p.Key))
            .OrderBy(static p => p.Position.PositionId, StringComparer.Ordinal)
            .ToArray();
        if (unresolved.Length == 0)
        {
            return;
        }

        var memberIds = unresolved.Select(static p => p.Position.PositionId).ToArray();
        var memberKeys = unresolved.Select(static p => p.Key).ToArray();
        var snapshotIds = unresolved.Select(static p => p.SnapshotId).Distinct(StringComparer.Ordinal).ToArray();
        var evidence = accumulator.AddEvidence(
            "Break",
            PositionBreakRuleId,
            "Position has no cross-source match within the tolerance profile.",
            null,
            memberKeys,
            new Dictionary<string, string>
            {
                ["unresolvedPositionIds"] = string.Join(",", memberIds),
                ["instrumentCanonicalId"] = unresolved[0].Position.InstrumentCanonicalId
            });
        accumulator.AddBreak(
            "Break",
            PositionBreakRuleId,
            "No matching position candidate found.",
            snapshotIds,
            memberKeys,
            evidence);
    }

    // ── Cash ───────────────────────────────────────────────────────────────────

    private void MatchCash(ReconciliationRun run, StatementToleranceProfile profile, MatchAccumulator accumulator)
    {
        foreach (var entries in CashBuckets(run))
        {
            var consumed = new HashSet<string>(StringComparer.Ordinal);

            MatchExactCash(entries, consumed, accumulator);
            MatchScoredCashPairs(entries, consumed, profile, accumulator);
            MatchCashSplits(entries, consumed, profile, accumulator);
            MatchFuzzyCashReferences(entries, consumed, accumulator);
            EmitCashBreaks(entries, consumed, accumulator);
        }
    }

    private IEnumerable<SidedCash[]> CashBuckets(ReconciliationRun run)
    {
        var sided = new List<SidedCash>();
        for (var order = 0; order < run.SourceSnapshots.Count; order++)
        {
            var snapshot = run.SourceSnapshots[order];
            foreach (var entry in snapshot.CashEntries)
            {
                sided.Add(new SidedCash(entry, snapshot.SnapshotId, snapshot.SourceType, order, _calendar.ResolvePeriod(entry.PostedAtUtc)));
            }
        }

        // Cash reconciles inside an account and a settlement currency: fail-closed FX keeps an
        // unconvertible line in its source currency, which lands it in a separate bucket and
        // surfaces it as a break rather than a cross-currency pseudo-match.
        foreach (var bucket in sided
            .GroupBy(static c => (
                Account: (c.Entry.AccountId ?? string.Empty).Trim().ToUpperInvariant(),
                Currency: NormalizeCurrency(c.Entry.BaseCurrency)))
            .OrderBy(static g => g.Key.Account, StringComparer.Ordinal)
            .ThenBy(static g => g.Key.Currency, StringComparer.Ordinal))
        {
            yield return bucket
                .OrderBy(static c => c.Entry.AmountBase)
                .ThenBy(static c => c.Entry.CashEntryId, StringComparer.Ordinal)
                .ToArray();
        }
    }

    private static void MatchExactCash(SidedCash[] entries, HashSet<string> consumed, MatchAccumulator accumulator)
    {
        var matches = SnapshotMatching.ExactCash(Lines(entries));
        foreach (var rows in matches.Groups)
        {
            var round = Array.ConvertAll(rows, row => entries[row]);
            var roundIds = round.Select(static c => c.Entry.CashEntryId).ToArray();
            var roundKeys = round.Select(static c => c.Key).ToArray();
            var postedSpanMinutes =
                (round.Max(static c => c.Entry.PostedAtUtc) - round.Min(static c => c.Entry.PostedAtUtc)).TotalMinutes;
            var roundEvidence = accumulator.AddEvidence(
                "Exact",
                ExactCashRuleId,
                "Cash amounts are equal within the same accounting period.",
                0m,
                roundKeys,
                new Dictionary<string, string>
                {
                    ["matchShape"] = roundIds.Length == 2 ? "one-to-one" : "cross-source-group",
                    ["accountingPeriod"] = round[0].Period.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["businessDayDelta"] = "0",
                    ["postedSpanMinutes"] = postedSpanMinutes.ToString(CultureInfo.InvariantCulture),
                    ["sources"] = string.Join(",", round.Select(static c => c.Source.ToString()).Distinct())
                });
            accumulator.AddMatch(BreakClassification.Matched, "Exact", ExactCashRuleId, null, [], roundIds, roundKeys, roundEvidence);
            consumed.UnionWith(roundKeys);
        }

        foreach (var (leftRow, rightRow) in matches.Pairs)
        {
            var left = entries[leftRow];
            var right = entries[rightRow];
            var memberIds = new[] { left.Entry.CashEntryId, right.Entry.CashEntryId };
            var memberKeys = new[] { left.Key, right.Key };
            var postedDeltaMinutes = Math.Abs((right.Entry.PostedAtUtc - left.Entry.PostedAtUtc).TotalMinutes);
            var evidence = accumulator.AddEvidence(
                "Exact",
                ExactCashRuleId,
                "Cash amounts are equal within the same accounting period.",
                0m,
                memberKeys,
                new Dictionary<string, string>
                {
                    ["matchShape"] = "one-to-one",
                    ["accountingPeriod"] = left.Period.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["businessDayDelta"] = "0",
                    ["postedDeltaMinutes"] = postedDeltaMinutes.ToString(CultureInfo.InvariantCulture),
                    ["leftSource"] = left.Source.ToString(),
                    ["rightSource"] = right.Source.ToString()
                });
            accumulator.AddMatch(BreakClassification.Matched, "Exact", ExactCashRuleId, null, [], memberIds, memberKeys, evidence);
            consumed.UnionWith(memberKeys);
        }
    }

    private void MatchScoredCashPairs(
        SidedCash[] entries,
        HashSet<string> consumed,
        StatementToleranceProfile profile,
        MatchAccumulator accumulator)
    {
        var open = Array.FindAll(entries, c => !consumed.Contains(c.Key));
        var limits = profile.CashRules.Select(static rule => rule.Limits).ToArray();
        foreach (var pair in SnapshotMatching.CashPairs(Lines(open), limits, _calendar.CountBusinessDaysBetween))
        {
            var left = open[pair.Left];
            var right = open[pair.Right];
            var rule = profile.CashRules[pair.Rule];
            var memberIds = new[] { left.Entry.CashEntryId, right.Entry.CashEntryId };
            var memberKeys = new[] { left.Key, right.Key };
            var deltaMinutes = Math.Abs((right.Entry.PostedAtUtc - left.Entry.PostedAtUtc).TotalMinutes);
            var businessDayDelta = _calendar.CountBusinessDaysBetween(left.Period, right.Period);
            var evidence = accumulator.AddEvidence(
                "Tolerance",
                rule.RuleId,
                $"Cash tolerance rule {rule.RuleId} allowed amount/settlement-date delta.",
                pair.AmountDelta,
                memberKeys,
                new Dictionary<string, string>
                {
                    ["allowedTolerance"] = Invariant(pair.Allowed),
                    ["settlementDateDeltaMinutes"] = deltaMinutes.ToString(CultureInfo.InvariantCulture),
                    ["settlementWindowBasis"] = pair.ByBusinessDay ? "business-day" : "wall-clock",
                    ["businessDayDelta"] = businessDayDelta.ToString(CultureInfo.InvariantCulture),
                    ["amountDeltaBase"] = Invariant(pair.AmountDelta),
                    ["score"] = Invariant(pair.Score),
                    ["matchShape"] = "one-to-one",
                    ["leftCashEntryId"] = left.Entry.CashEntryId,
                    ["rightCashEntryId"] = right.Entry.CashEntryId,
                    ["leftSource"] = left.Source.ToString(),
                    ["rightSource"] = right.Source.ToString(),
                    ["toleranceProfileId"] = accumulator.ProfileId,
                    ["toleranceProfileVersion"] = accumulator.ProfileVersionText,
                    ["toleranceRuleId"] = rule.RuleId
                });
            accumulator.AddMatch(
                BreakClassification.MatchedWithinTolerance,
                "Tolerance",
                rule.RuleId,
                rule.RuleId,
                [],
                memberIds,
                memberKeys,
                evidence);
            consumed.UnionWith(memberKeys);
        }
    }

    private void MatchCashSplits(
        SidedCash[] entries,
        HashSet<string> consumed,
        StatementToleranceProfile profile,
        MatchAccumulator accumulator)
    {
        var open = Array.FindAll(entries, c => !consumed.Contains(c.Key));
        var limits = profile.CashRules.Select(static rule => rule.Limits).ToArray();
        foreach (var split in SnapshotMatching.CashSplits(
            Lines(open), limits, _calendar.CountBusinessDaysBetween, MaxSplitLegs, ReconciliationMatchKernel.MaxSplitSearchCandidates))
        {
            var rule = profile.CashRules[split.Rule];
            var anchor = open[split.Anchor];
            var legEntries = Array.ConvertAll(split.Legs, row => open[row]);
            var legSource = legEntries[0];
            var legIds = legEntries.Select(static c => c.Entry.CashEntryId).OrderBy(static id => id, StringComparer.Ordinal).ToArray();
            var memberIds = new[] { anchor.Entry.CashEntryId }.Concat(legIds).ToArray();
            var memberKeys = new[] { anchor.Key }.Concat(legEntries.Select(static c => c.Key)).ToArray();
            var shape = anchor.SourceOrder <= legSource.SourceOrder ? "one-to-many" : "many-to-one";
            var businessDaySpread = legEntries
                .Select(leg => Math.Abs(_calendar.CountBusinessDaysBetween(anchor.Period, leg.Period)))
                .DefaultIfEmpty(0)
                .Max();
            var evidence = accumulator.AddEvidence(
                "Split",
                CashSplitRuleId,
                $"Cash split: {legIds.Length} {legSource.Source} entries sum to one {anchor.Source} entry within tolerance rule {rule.RuleId}.",
                Math.Abs(split.Residual),
                memberKeys,
                new Dictionary<string, string>
                {
                    ["matchShape"] = shape,
                    ["anchorCashEntryId"] = anchor.Entry.CashEntryId,
                    ["anchorSource"] = anchor.Source.ToString(),
                    ["legCashEntryIds"] = string.Join(",", legIds),
                    ["legSource"] = legSource.Source.ToString(),
                    ["amountResidualBase"] = Invariant(split.Residual),
                    ["allowedTolerance"] = Invariant(split.Allowed),
                    ["businessDaySpread"] = businessDaySpread.ToString(CultureInfo.InvariantCulture),
                    ["toleranceProfileId"] = accumulator.ProfileId,
                    ["toleranceProfileVersion"] = accumulator.ProfileVersionText,
                    ["toleranceRuleId"] = rule.RuleId
                });
            accumulator.AddMatch(
                BreakClassification.MatchedWithinTolerance,
                "Split",
                CashSplitRuleId,
                rule.RuleId,
                [],
                memberIds,
                memberKeys,
                evidence);
            consumed.UnionWith(memberKeys);
        }
    }

    private static void MatchFuzzyCashReferences(SidedCash[] entries, HashSet<string> consumed, MatchAccumulator accumulator)
    {
        var open = Array.FindAll(entries, c => !consumed.Contains(c.Key));
        foreach (var pair in SnapshotMatching.ReferencePairs(Lines(open), MaxFuzzyCommentPopulation))
        {
            var left = open[pair.Left];
            var right = open[pair.Right];
            var memberIds = new[] { left.Entry.CashEntryId, right.Entry.CashEntryId };
            var memberKeys = new[] { left.Key, right.Key };
            var evidence = accumulator.AddEvidence(
                "Fuzzy",
                FuzzyReferenceRuleId,
                "Reference-level fuzzy hit.",
                null,
                memberKeys,
                new Dictionary<string, string>
                {
                    ["matchShape"] = "one-to-one",
                    ["matchedOn"] = Describe(pair.MatchedOn),
                    ["leftCashEntryId"] = left.Entry.CashEntryId,
                    ["rightCashEntryId"] = right.Entry.CashEntryId
                });
            accumulator.AddMatch(BreakClassification.PotentialBreak, "Fuzzy", FuzzyReferenceRuleId, null, [], memberIds, memberKeys, evidence);
            consumed.UnionWith(memberKeys);
        }
    }

    private static void EmitCashBreaks(SidedCash[] entries, HashSet<string> consumed, MatchAccumulator accumulator)
    {
        foreach (var entry in entries
            .Where(c => !consumed.Contains(c.Key))
            .OrderBy(static c => c.Entry.CashEntryId, StringComparer.Ordinal))
        {
            var memberKeys = new[] { entry.Key };
            var evidence = accumulator.AddEvidence(
                "Break",
                CashBreakRuleId,
                "No exact/tolerance/fuzzy evidence available.",
                null,
                memberKeys,
                new Dictionary<string, string>
                {
                    ["cashEntryId"] = entry.Entry.CashEntryId,
                    ["accountId"] = entry.Entry.AccountId ?? string.Empty,
                    ["baseCurrency"] = entry.Entry.BaseCurrency ?? string.Empty,
                    ["amountBase"] = Invariant(entry.Entry.AmountBase),
                    ["accountingPeriod"] = entry.Period.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["source"] = entry.Source.ToString()
                });
            accumulator.AddBreak(
                "Break",
                CashBreakRuleId,
                "No matching candidate found.",
                [entry.SnapshotId],
                memberKeys,
                evidence);
        }
    }

    // ── Shared helpers ─────────────────────────────────────────────────────────

    private static PositionLine[] Lines(SidedPosition[] positions) => Array.ConvertAll(positions, static p => new PositionLine(
        p.Key,
        p.Position.PositionId,
        p.SnapshotId,
        p.SourceOrder,
        NormalizeCurrency(p.Position.Currency),
        p.Position.Quantity,
        p.Position.Price,
        p.Position.MarketValue));

    private static CashLine[] Lines(SidedCash[] entries) => Array.ConvertAll(entries, static c => new CashLine(
        c.Key,
        c.Entry.CashEntryId,
        c.SnapshotId,
        c.SourceOrder,
        c.Entry.AmountBase,
        c.Entry.PostedAtUtc,
        c.Period,
        c.Entry.CounterpartyReference,
        c.Entry.SettlementId,
        c.Entry.Comment));

    private static string Describe(SharedReference reference) => reference switch
    {
        SharedReference.Counterparty => "counterpartyReference",
        SharedReference.Settlement => "settlementId",
        SharedReference.Comment => "comment",
        _ => throw new ArgumentOutOfRangeException(nameof(reference), reference, null)
    };

    private static string NormalizeCurrency(string? currency) =>
        string.IsNullOrWhiteSpace(currency) ? string.Empty : currency.Trim().ToUpperInvariant();

    private static string Invariant(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private readonly record struct SidedPosition(
        NormalizedPosition Position,
        string SnapshotId,
        ReconciliationSourceType Source,
        int SourceOrder)
    {
        /// <summary>
        /// Snapshot-qualified consumption key: independent sources may legally reuse source-local
        /// row ids, so bookkeeping must never treat two same-id rows from different snapshots as
        /// one row.
        /// </summary>
        public string Key => SnapshotId + "\u001f" + Position.PositionId;
    }

    private readonly record struct SidedCash(
        NormalizedCashEntry Entry,
        string SnapshotId,
        ReconciliationSourceType Source,
        int SourceOrder,
        DateOnly Period)
    {
        /// <summary>Snapshot-qualified consumption key; see <see cref="SidedPosition.Key"/>.</summary>
        public string Key => SnapshotId + "\u001f" + Entry.CashEntryId;
    }

    /// <summary>
    /// Collects matches, breaks, and evidence with content-derived identifiers: every artifact id is
    /// a hash of the run's idempotency seed, stage, rule, and sorted member ids, so re-evaluating
    /// the same run produces byte-identical artifacts.
    /// </summary>
    private sealed class MatchAccumulator(string seed, StatementToleranceProfile profile)
    {
        public List<MatchGroup> Matches { get; } = [];

        public List<BreakRecord> Breaks { get; } = [];

        public List<MatchEvidence> Evidence { get; } = [];

        public string ProfileId { get; } = profile.ProfileId;

        public string ProfileVersionText { get; } = profile.Version.ToString(CultureInfo.InvariantCulture);

        private readonly StatementToleranceProfile _profile = profile;

        /// <summary>
        /// <paramref name="memberKeys"/> are the snapshot-qualified member keys used ONLY for id
        /// derivation: sources may legally reuse raw row ids, so two artifacts over same-id rows
        /// from different snapshots must still hash to distinct identifiers.
        /// </summary>
        public MatchEvidence AddEvidence(
            string stage,
            string ruleId,
            string narrative,
            decimal? numericDelta,
            IReadOnlyList<string> memberKeys,
            Dictionary<string, string> attributes)
        {
            var idParts = new List<string>(memberKeys.Count + 3) { seed, stage, ruleId };
            idParts.AddRange(memberKeys.OrderBy(static key => key, StringComparer.Ordinal));
            var evidence = new MatchEvidence(
                ReconciliationMatchKernel.CreateDeterministicId("ev", idParts),
                ruleId,
                stage,
                narrative,
                numericDelta,
                attributes);
            Evidence.Add(evidence);
            return evidence;
        }

        public void AddMatch(
            BreakClassification classification,
            string stage,
            string ruleId,
            string? toleranceRuleId,
            IReadOnlyList<string> positionIds,
            IReadOnlyList<string> cashEntryIds,
            IReadOnlyList<string> memberKeys,
            MatchEvidence evidence)
        {
            var idParts = new List<string>(memberKeys.Count + 3) { seed, stage, ruleId };
            idParts.AddRange(memberKeys.OrderBy(static key => key, StringComparer.Ordinal));
            Matches.Add(new MatchGroup(
                ReconciliationMatchKernel.CreateDeterministicId("mg", idParts),
                classification,
                ruleId,
                positionIds,
                cashEntryIds,
                [evidence.EvidenceId])
            {
                ToleranceProfileId = _profile.ProfileId,
                ToleranceProfileVersion = _profile.Version,
                ToleranceRuleId = toleranceRuleId
            });
        }

        public void AddBreak(
            string stage,
            string ruleId,
            string reason,
            IReadOnlyList<string> snapshotIds,
            IReadOnlyList<string> memberKeys,
            MatchEvidence evidence)
        {
            var idParts = new List<string>(memberKeys.Count + 3) { seed, stage, ruleId };
            idParts.AddRange(memberKeys.OrderBy(static key => key, StringComparer.Ordinal));
            Breaks.Add(new BreakRecord(
                ReconciliationMatchKernel.CreateDeterministicId("br", idParts),
                BreakClassification.TrueBreak,
                ruleId,
                reason,
                snapshotIds,
                [evidence.EvidenceId]));
        }
    }
}
