using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.DataIntegration.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Matching rules to apply. Earlier revisions only verify evidence they retained. Changes to matching
/// or normalization semantics must add a revision here and move <see cref="Current"/> to it before
/// comparisons can establish clearing across runs. The revision that was current keeps its name, so
/// runs it retained are still recognised.
/// </summary>
internal enum StatementMatcherRevision
{
    /// <summary>Accepted a position on quantity alone when its value had no FX rate, and retained no rates.</summary>
    V4 = 4,
    /// <summary>Sent every unconverted position to review, even when the book stated no value to compare.</summary>
    V5 = 5,
    /// <summary>
    /// Sends an unconverted position to review only when the book states a value to compare. Measured settlement
    /// and candidate windows in calendar days and set no limit on the total accepted inside tolerance.
    /// </summary>
    V6 = 6,
    /// <summary>
    /// Measures those windows in business days, and applies the profile's candidate window and its limit on
    /// differences accepted inside tolerance. Upper-cased GBp to GBP, as every earlier revision did.
    /// </summary>
    V7 = 7,
    /// <summary>Keeps the minor unit a source states. A run that states none is read exactly as V7 read it.</summary>
    V8 = 8,
    Current = V8
}

/// <summary>Retains the executed policy and population availability, never the later current policy.</summary>
internal static class StatementRunComparisonEvidence
{
    private const string PreviousMatcherRevision = "statement-run-matcher-v3";

    internal static string PolicyFingerprint(StatementToleranceProfile tolerance, string? mapping,
        bool legacy = false, bool? bankFeed = null,
        StatementMatcherRevision matcher = StatementMatcherRevision.Current, bool minorCurrency = false)
    {
        // V8 differs from V7 only for a run that states a minor unit. Every other run keeps the V7
        // fingerprint, so clearing still carries over from the runs already retained.
        var rules = matcher == StatementMatcherRevision.V8 && !minorCurrency ? StatementMatcherRevision.V7 : matcher;
        var revision = legacy ? PreviousMatcherRevision
            : string.Create(CultureInfo.InvariantCulture, $"statement-run-matcher-v{(int)rules}");
        if (bankFeed.HasValue)
            revision += bankFeed.Value ? "+booked-bank-v1" : "+statement-bank-v1";
        // Earlier revisions fingerprinted the profile before it carried a candidate window or a limit on
        // absorbed differences. Their fingerprints keep that shape so retained runs still verify.
        object policy = !legacy && matcher >= StatementMatcherRevision.V7
            ? tolerance
            : new { tolerance.ProfileId, tolerance.Version, tolerance.CashRules, tolerance.PositionRules, tolerance.TransactionRules };
        return mapping is null
            ? Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { MatcherRevision = revision, Tolerance = policy }))
            : Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
            { MatcherRevision = revision, Tolerance = policy, ExecutedMappingFingerprint = mapping }));
    }

    /// <summary>
    /// The rules an artifact was retained under, found by its fingerprint among every named revision.
    /// Anything unrecognised is verified as the oldest one, v4. A run that states no minor unit has the
    /// same fingerprint and result under v7 and v8, and is named v7.
    /// </summary>
    internal static StatementMatcherRevision EarlierRevisionOf(StatementRunMatchArtifact retained,
        StatementToleranceProfile tolerance, InternalReconciliationPopulations populations)
        => Enum.GetValues<StatementMatcherRevision>().Distinct().OrderDescending().FirstOrDefault(
            revision => retained.SourceComparisonPolicyFingerprint == StatementSecurityIdentity.PolicyFingerprint(
                PolicyFingerprint(tolerance, retained.SourceComparisonMappingFingerprint,
                    bankFeed: populations.BankActivity?.FeedConnected, matcher: revision, minorCurrency: true),
                retained.SecurityResolutions),
            StatementMatcherRevision.V4);

    // This is a fingerprint of the executed population, independent of query ordering and
    // unrelated new deliveries outside the accounting period. Details stay in their own stores.
    internal static string? BankDigest(InternalReconciliationPopulations populations) =>
        populations.BankActivity is not { } bank ? null : Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            bank.Digest,
            Ledger = populations.LedgerTransactions.OrderBy(t => t.TransactionId, StringComparer.Ordinal)
                .Select(t => new { Transaction = t, EntryIds = t.LedgerEntryIds.Order() }),
            Cash = populations.CashBalances.OrderBy(c => c.CashBalanceId, StringComparer.Ordinal),
            Positions = populations.Positions.OrderBy(p => p.PositionId, StringComparer.Ordinal)
        }));

    internal static StatementRunMatchArtifact ForClassificationReplay(StatementRunMatchArtifact expected,
        StatementRunMatchArtifact retained)
    {
        if (retained.BankEvidenceDigest is null || retained.BankEvidenceDigest != expected.BankEvidenceDigest ||
            retained.CaseMatchEvidence is null || retained.MatchGroupAllocations is null ||
            retained.CaseMatchEvidence.Values.Concat(retained.MatchGroupAllocations.Values)
                .Any(m => m.BankActivity?.Classifications is not null))
            return expected;

        // Only project the recomputed value for the byte comparison. Never rewrite an
        // artifact, infer historical categories or accept a partially classified payload.
        return expected with
        {
            CaseMatchEvidence = WithoutCategories(expected.CaseMatchEvidence),
            MatchGroupAllocations = WithoutCategories(expected.MatchGroupAllocations)
        };

        static IReadOnlyDictionary<string, RetainedStatementMatchEvidence>? WithoutCategories(
            IReadOnlyDictionary<string, RetainedStatementMatchEvidence>? rows) =>
            rows?.ToDictionary(p => p.Key, p => p.Value.BankActivity is { } bank
                ? p.Value with { BankActivity = bank with { Classifications = null } }
                : p.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// Projects a recomputed artifact to the shape written before skipped market-value checks were
    /// recorded, so older retained bytes still verify. The retained artifact is never rewritten.
    /// </summary>
    internal static StatementRunMatchArtifact WithoutSkippedValueNotes(StatementRunMatchArtifact artifact)
        => ProjectEvidence(artifact, StatementMatchEvidenceBuilder.WithoutSkippedValueNote);

    /// <summary>Compare with the fields present on an earlier retained policy. Never update the retained result.</summary>
    internal static StatementRunMatchArtifact ForDecisionReplay(StatementRunMatchArtifact current, StatementRunMatchArtifact retained)
    {
        var comparable = retained.ExecutedTolerancePolicy is { Aggregate: null } && current.ExecutedTolerancePolicy is { } policy
            ? current with { ExecutedTolerancePolicy = policy with { Aggregate = null } }
            : current;
        // Earlier artifacts did not carry native cash line identities. Reproduce only their
        // retained shape; never erase some identities from a partially populated new artifact.
        if (!(retained.CaseMatchEvidence?.Values ?? []).Concat(retained.MatchGroupAllocations?.Values ?? [])
            .SelectMany(m => m.LedgerAllocations.Concat(m.SourceAllocations)).Any(row => row.LedgerOperand is not null))
            comparable = ProjectEvidence(comparable, match => match with
            {
                LedgerAllocations = match.LedgerAllocations.Select(row => row with { LedgerOperand = null }).ToArray()
            });
        return comparable;
    }

    /// <summary>
    /// Drops the rate table's content revision for comparison only. Any edit to the table changes it,
    /// including quotes this run never used; the rate, its date and its method still have to agree.
    /// </summary>
    internal static StatementRunMatchArtifact WithoutFxSource(StatementRunMatchArtifact artifact)
    {
        return ProjectEvidence(artifact, static match => match with
        {
            SourceAllocations = match.SourceAllocations.Select(Strip).ToArray(),
            LedgerAllocations = match.LedgerAllocations.Select(Strip).ToArray()
        });

        static StatementMatchAllocation Strip(StatementMatchAllocation row) =>
            row.FxConversion is { } fx ? row with { FxConversion = fx with { Source = null } } : row;
    }

    private static StatementRunMatchArtifact ProjectEvidence(StatementRunMatchArtifact artifact,
        Func<RetainedStatementMatchEvidence, RetainedStatementMatchEvidence> project)
    {
        return artifact with
        {
            CaseMatchEvidence = Project(artifact.CaseMatchEvidence),
            MatchGroupAllocations = Project(artifact.MatchGroupAllocations)
        };

        IReadOnlyDictionary<string, RetainedStatementMatchEvidence>? Project(
            IReadOnlyDictionary<string, RetainedStatementMatchEvidence>? rows) =>
            rows?.ToDictionary(static p => p.Key, p => project(p.Value), StringComparer.Ordinal);
    }

    internal static bool HasSkippedValueNotes(StatementRunMatchArtifact artifact) =>
        (artifact.CaseMatchEvidence?.Values ?? []).Concat(artifact.MatchGroupAllocations?.Values ?? [])
            .Any(static match => match.MarketValueNotCompared is not null);

    internal static async Task<BankReconciliationReview?> ReviewBankActivityAsync(StatementRunMatchArtifact? artifact,
        Func<Task<InternalReconciliationPopulations>> read, string? reportWorkflowId = null)
    {
        if (artifact?.BankEvidenceDigest is null)
            return null;
        var populations = await read().ConfigureAwait(false);
        var current = populations.BankActivity is { Current: true } bank &&
            bank.ReceiptId == artifact.BankStatementReceiptId &&
            (bank.Movements.Count == 0 || populations.LedgerTransactions.Count > 0) &&
            Sha256Digest.FixedEquals(artifact.BankEvidenceDigest, BankDigest(populations));
        if (artifact.BankStatementReceiptId is not { } receipt || artifact.MatchGroupAllocations is null ||
            artifact.CaseMatchEvidence is null)
            throw new InvalidDataException("An incomplete bank comparison cannot be certified.");
        var groups = artifact.MatchGroupAllocations.Values;
        var confirmed = groups.Select(m => m.BankActivity).OfType<BankActivityMatchEvidence>().ToArray();
        var breaks = artifact.CaseMatchEvidence.Values.Select(m => m.BankActivity).OfType<BankActivityMatchEvidence>().ToArray();
        var categories = confirmed.Concat(breaks).SelectMany(m => m.Classifications ?? [])
            .DistinctBy(m => m.LineId).GroupBy(m => m.Category, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new BankMovementCategoryCount(g.Key, g.Count(), g.Count(m => m.ReviewRequired))).ToArray();
        return new(receipt, artifact.BankEvidenceDigest, current,
            confirmed.Sum(m => m.StatementLineIds.Count),
            confirmed.Where(m => m.Status == "Confirmed").Sum(m => m.StatementLineIds.Count),
            groups.Where(m => m.AmountMeasure == "Cash balance").Sum(m => m.SourceAllocations.Count),
            breaks.Where(m => m.StatementLineIds.Count == 0).Sum(m => m.Feed.Count), reportWorkflowId)
        {
            Categories = categories.Length == 0 ? null : categories
        };
    }

    public static StatementRunMatchArtifact Retain(StatementRunMatchArtifact artifact,
        IReadOnlyList<CanonicalStatementRow> rows, InternalReconciliationPopulations populations,
        StatementToleranceProfile tolerance, string? executedMappingFingerprint = null, DateOnly? effectiveDate = null,
        StatementMatcherRevision matcher = StatementMatcherRevision.Current, StatementVarianceDecision? aggregate = null)
    {
        var kinds = rows.Select(row => row.ActivityType.Trim().ToLowerInvariant() switch
        {
            "position" => "position",
            "cash" or "cashbalance" => "cash",
            _ => "transaction"
        }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // Existing providers degrade missing/failed reads to empty populations. Empty cannot prove
        // authoritative absence. Require evidence in every represented lane; an empty statement or
        // unavailable lane remains non-comparable rather than certifying a false clearing.
        var complete = kinds.Length > 0 && kinds.All(kind => kind switch
        {
            "position" => populations.Positions.Count > 0,
            "cash" => populations.CashBalances.Count > 0,
            _ => populations.LedgerTransactions.Count > 0
        });
        var bank = populations.BankActivity;
        if (bank is not null)
            complete = complete && bank.Current && artifact.CaseMatchEvidence?.Values.All(match =>
                match.BankActivity is null or { Status: "Confirmed" or "StatementOnly" or "LedgerOnly" }) == true;
        var policyFingerprint = PolicyFingerprint(tolerance, executedMappingFingerprint, bankFeed: bank?.FeedConnected,
            matcher: matcher, minorCurrency: StatementRunMatcher.StatesMinorUnit(rows, populations));
        return artifact with
        {
            BankEvidenceDigest = BankDigest(populations),
            BankStatementReceiptId = bank?.ReceiptId,
            SourceComparisonComplete = complete,
            SourceComparisonMappingFingerprint = executedMappingFingerprint,
            SourceComparisonPopulationKinds = kinds,
            SourceComparisonPolicyFingerprint = policyFingerprint,
            ExecutedTolerancePolicy = effectiveDate is { } date
                ? new ExecutedStatementTolerancePolicy(tolerance.ProfileId, tolerance.Version, date, policyFingerprint)
                { Aggregate = aggregate }
                : null
        };
    }
}
