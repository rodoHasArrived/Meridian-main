using System.Globalization;
using System.Text;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Comparison = Meridian.Contracts.Workstation.StrategyRunResearchComparisonTokens;
using Tokens = Meridian.Contracts.Workstation.StrategyRunReviewTokens;

namespace Meridian.Strategies.Services;

/// <summary>
/// Retains a person's review of a paper or live run beside the comparison with research that the
/// review read, and says whether the latest review still describes the run.
/// </summary>
/// <remarks>
/// The comparison is computed here from the retained runs; a client cannot supply its figures. A
/// review approves, starts and stops nothing. Two things read it: a live promotion may cite a
/// supporting review of its paper run under <c>PAPER_VALIDATION_REVIEWED</c>, and a latest review
/// that concludes against the run holds a live promotion of that run back until a later review is
/// recorded. Reviews are read within the tenant and company that recorded them.
/// </remarks>
public sealed class StrategyRunReviewService(
    IStrategyRepository repository,
    IStrategyRunReviewStore store,
    TimeProvider? timeProvider = null) : IPaperReviewPromotionEvidence
{
    public const int MaxRationaleLength = 4_000;

    public const string AuthorityStatement =
        "A review records one person's reading of a run beside its research. It approves, starts and stops " +
        "nothing. A live promotion may cite a supporting review of its paper run, and a latest review that " +
        "concludes against the run holds a live promotion of it back until a later review is recorded. Every " +
        "other promotion, authorization and order check is unchanged.";

    private readonly StrategyRunResearchComparisonService _comparisons = new(repository);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// The reviews of <paramref name="runId"/> and the standing of the latest one. Returns null
    /// when the run is not visible to <paramref name="scope"/>.
    /// </summary>
    /// <param name="maxAgeDays">When given, a latest review older than this reads as stale.</param>
    public async Task<StrategyRunReviewHistoryDto?> GetAsync(
        string runId,
        StrategyRunReadScope scope,
        int? maxAgeDays = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(scope);

        var run = await GetVisibleRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return null;

        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        return await ReadHistoryAsync(run, load, scope, maxAgeDays, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The reviews of a run the caller has already been given, read from a store that is already
    /// loaded, so a caller reading many runs loads the store once. A null
    /// <paramref name="scope"/> reads the reviews of every tenant and reads the run's research
    /// within the run's own retained scope.
    /// </summary>
    internal async Task<StrategyRunReviewHistoryDto> ReadHistoryAsync(
        StrategyRunEntry run,
        StrategyRunReviewLoad load,
        StrategyRunReadScope? scope,
        int? maxAgeDays,
        CancellationToken ct)
    {
        var loaded = SelectRun(load, run.RunId, scope);
        var reviews = loaded.Intact;
        var readScope = scope ?? RetainedScopeOf(run);
        var latest = reviews.Count > 0 ? reviews[^1] : null;
        var hold = run.RunType == RunType.Paper ? HoldReason(run, loaded) : null;
        var (comparison, researchLost) = await ReadComparisonAsync(run, latest?.ResearchRunId, readScope, ct).ConfigureAwait(false);
        var fingerprint = ComputeFingerprint(run, comparison);
        var changes = latest is null ? [] : DescribeChanges(latest, run, comparison, researchLost);
        var blockers = SupportBlockers(run, comparison);

        string standing;
        string detail;
        if (latest is null)
        {
            standing = Tokens.StandingNone;
            detail = run.RunType == RunType.Backtest
                ? "This run is a backtest. Reviews are recorded on paper and live runs."
                : "No review is retained for this run.";
        }
        else if (changes.Count > 0 || !string.Equals(latest.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            standing = Tokens.StandingSuperseded;
            detail = "The latest review read figures that have since changed. It stays on record and no longer describes this run.";
            if (changes.Count == 0)
                changes = ["The retained inputs the review read no longer produce the same fingerprint."];
        }
        else if (maxAgeDays is { } limit && (_time.GetUtcNow() - latest.ReviewedAt).TotalDays > limit)
        {
            standing = Tokens.StandingStale;
            detail = string.Create(CultureInfo.InvariantCulture,
                $"The latest review was recorded on {latest.ReviewedAt:yyyy-MM-dd}, more than {limit} day(s) ago.");
        }
        else
        {
            standing = Tokens.StandingCurrent;
            detail = "The latest review was made on the figures this run retains now.";
        }

        var citable = latest is not null && hold is null && standing == Tokens.StandingCurrent && run.RunType == RunType.Paper &&
            latest.Conclusion == Tokens.ConclusionSupportsNextStage;
        return new StrategyRunReviewHistoryDto(
            run.RunId,
            run.RunType.ToString(),
            standing,
            detail,
            fingerprint,
            comparison,
            MeasuresToAcknowledge(comparison).Select(static measure => measure.Code).ToArray(),
            blockers.Count == 0,
            blockers,
            changes,
            citable ? BuildEvidenceReference(latest!.ReviewId) : null,
            hold is not null,
            hold,
            loaded.Damaged + loaded.UnreadableLines,
            [.. reviews.Reverse()],
            AuthorityStatement);
    }

    /// <summary>
    /// Records a review of <paramref name="runId"/> by <paramref name="actor"/>. Returns null when
    /// the run is not visible to <paramref name="scope"/>.
    /// </summary>
    public async Task<StrategyRunReviewResultDto?> RecordAsync(
        string runId,
        RecordStrategyRunReviewRequest request,
        string actor,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentNullException.ThrowIfNull(scope);

        var run = await GetVisibleRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return null;

        if (run.RunType == RunType.Backtest)
            return Refused("This run is a backtest. Reviews are recorded on paper and live runs.");

        var conclusion = request.Conclusion?.Trim();
        if (!Tokens.IsConclusion(conclusion))
        {
            return Refused(
                $"Choose a conclusion: {Tokens.ConclusionSupportsNextStage}, {Tokens.ConclusionContinueObserving}, " +
                $"{Tokens.ConclusionReassessResearch} or {Tokens.ConclusionDoNotProceed}.");
        }

        var rationale = request.Rationale?.Trim() ?? string.Empty;
        if (rationale.Length == 0)
            return Refused("Write the reason for the conclusion.");
        if (rationale.Length > MaxRationaleLength)
            return Refused($"The reason can be at most {MaxRationaleLength} characters.");

        var researchRunId = string.IsNullOrWhiteSpace(request.ResearchRunId) ? null : request.ResearchRunId.Trim();
        var comparison = await _comparisons.GetAsync(run.RunId, researchRunId, scope, ct).ConfigureAwait(false);
        if (comparison is null)
            return Refused("The backtest named for comparison was not found.");

        var fingerprint = ComputeFingerprint(run, comparison);
        if (!string.IsNullOrWhiteSpace(request.ExpectedFingerprint) &&
            !string.Equals(request.ExpectedFingerprint.Trim(), fingerprint, StringComparison.Ordinal))
        {
            return new StrategyRunReviewResultDto(
                Tokens.ResultConflict,
                "The run's figures changed after they were read. Read them again before recording a review.",
                CurrentFingerprint: fingerprint);
        }

        var toAcknowledge = MeasuresToAcknowledge(comparison);
        // An acknowledgement belongs to a supporting conclusion; none is retained with any other.
        var acknowledged = (conclusion == Tokens.ConclusionSupportsNextStage ? request.AcknowledgedMeasures ?? [] : [])
            .Where(static code => !string.IsNullOrWhiteSpace(code))
            .Select(static code => code.Trim())
            .Where(code => toAcknowledge.Any(measure => string.Equals(measure.Code, code, StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (conclusion == Tokens.ConclusionSupportsNextStage)
        {
            var blockers = SupportBlockers(run, comparison);
            if (blockers.Count > 0)
                return Refused($"A supporting review cannot be recorded. {string.Join(" ", blockers)}");

            var unacknowledged = toAcknowledge
                .Where(measure => !acknowledged.Contains(measure.Code, StringComparer.Ordinal))
                .Select(static measure => $"{measure.Label} ({DescribeReading(measure.Reading)})")
                .ToArray();
            if (unacknowledged.Length > 0)
            {
                return Refused(
                    "A supporting review must acknowledge each measure that is outside its range, unread or " +
                    $"unavailable: {string.Join("; ", unacknowledged)}.");
            }
        }

        var reviewedAt = _time.GetUtcNow();
        var stored = await store.AppendAsync(run.RunId, existing =>
        {
            var inScope = existing.Where(candidate => InScope(candidate, scope)).ToArray();
            var sequence = inScope.Length == 0 ? 1 : inScope.Max(static candidate => candidate.Review.Sequence) + 1;
            var review = new StrategyRunReviewDto(
                ReviewId: string.Empty,
                sequence,
                run.RunId,
                run.RunType.ToString(),
                run.StrategyId,
                run.StrategyArtifactId,
                comparison.ResearchRunId,
                comparison.ResearchStrategyArtifactId,
                comparison.SameStrategyVersion,
                conclusion!,
                rationale,
                actor.Trim(),
                reviewedAt,
                run.EndedAt,
                comparison.Status,
                comparison.Summary,
                comparison.Measures.Select(static measure => new StrategyRunReviewMeasureDto(
                    measure.Code, measure.Label, measure.Unit, measure.Research, measure.Observed, measure.Reading)).ToArray(),
                acknowledged,
                fingerprint);
            var tenantId = Meridian.Contracts.Text.TextPrimitives.NormalizeOptional(scope.TenantId);
            var companyId = Meridian.Contracts.Text.TextPrimitives.NormalizeOptional(scope.CompanyId);
            return new StoredStrategyRunReview(tenantId, companyId,
                review with { ReviewId = ComputeReviewId(review, tenantId, companyId) });
        }, ct).ConfigureAwait(false);

        if (stored is null)
        {
            return Refused("The review could not be recorded.");
        }

        return new StrategyRunReviewResultDto(Tokens.ResultRecorded, "The review was recorded.", stored.Review, fingerprint);
    }

    /// <summary>The latest review in <paramref name="scope"/> of each named run that has one.</summary>
    public async Task<IReadOnlyList<StrategyRunReviewDto>> GetLatestReviewsAsync(
        IReadOnlyCollection<string> runIds,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runIds);
        ArgumentNullException.ThrowIfNull(scope);
        var wanted = runIds.ToHashSet(StringComparer.Ordinal);
        // The store returns reviews in the order recorded, so the last of a group is the latest.
        return (await store.LoadAsync(ct).ConfigureAwait(false)).Reviews
            .Where(stored => wanted.Contains(stored.Review.RunId) && InScope(stored, scope) && IsIntact(stored))
            .GroupBy(static stored => stored.Review.RunId, StringComparer.Ordinal)
            .Select(static group => group.Last().Review)
            .ToArray();
    }

    /// <inheritdoc />
    public async Task<string?> GetLivePromotionHoldAsync(
        StrategyRunEntry paperRun, StrategyRunReadScope? scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paperRun);
        if (paperRun.RunType != RunType.Paper)
            return null;

        return HoldReason(paperRun, await LoadRunAsync(paperRun.RunId, scope, ct).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async Task<string?> VerifyCitationAsync(
        StrategyRunEntry paperRun, StrategyRunReadScope? scope, string reviewId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paperRun);
        var id = reviewId?.Trim() ?? string.Empty;
        if (id.Length == 0)
            return "names no review";
        if (paperRun.RunType != RunType.Paper)
            return "can only cite a review of a paper run";

        var loaded = await LoadRunAsync(paperRun.RunId, scope, ct).ConfigureAwait(false);
        if (UnreadableReason(paperRun, loaded) is { } unreadable)
            return $"names review {id}, which cannot be verified. {unreadable}";

        var cited = loaded.Intact.FirstOrDefault(review => string.Equals(review.ReviewId, id, StringComparison.Ordinal));
        if (cited is null)
            return $"names review {id}, which is not retained for source run {paperRun.RunId}";

        var latest = loaded.Intact[^1];
        if (!string.Equals(latest.ReviewId, cited.ReviewId, StringComparison.Ordinal))
            return $"names review {id}, which a later review ({latest.ReviewId}) has replaced";
        if (cited.Conclusion != Tokens.ConclusionSupportsNextStage)
            return $"names review {id}, which concludes {cited.Conclusion}";

        // An unscoped caller has already been given the run; read its research within the run's own scope.
        var readScope = scope ?? RetainedScopeOf(paperRun);
        var (comparison, researchLost) = await ReadComparisonAsync(paperRun, cited.ResearchRunId, readScope, ct).ConfigureAwait(false);
        if (researchLost || DescribeChanges(cited, paperRun, comparison, researchLost).Count > 0 ||
            !string.Equals(cited.Fingerprint, ComputeFingerprint(paperRun, comparison), StringComparison.Ordinal))
        {
            return $"names review {id}, which read figures that have since changed; record a new review";
        }

        return null;
    }

    /// <summary>The evidence reference a live promotion cites for a review.</summary>
    public static string BuildEvidenceReference(string reviewId) =>
        $"PAPER_VALIDATION_REVIEWED:{Tokens.EvidenceReferencePrefix}{reviewId}";

    /// <summary>
    /// Whether a stored review's identifier still matches everything retained with it: its content,
    /// the run it names, and the tenant and company it was recorded in.
    /// </summary>
    public static bool IsIntact(StoredStrategyRunReview stored) =>
        stored?.Review is { Measures: not null, AcknowledgedMeasures: not null, Fingerprint: not null, Conclusion: not null } review &&
        review.Measures.All(static measure => measure is not null) &&
        string.Equals(
            review.ReviewId,
            ComputeReviewId(review, Meridian.Contracts.Text.TextPrimitives.NormalizeOptional(stored.TenantId), Meridian.Contracts.Text.TextPrimitives.NormalizeOptional(stored.CompanyId)),
            StringComparison.Ordinal);

    /// <param name="Intact">Reviews of the run whose record matches its identifier, in the order recorded.</param>
    /// <param name="Damaged">
    /// Stored records, of any run, that no longer match their identifier. The run, tenant and
    /// company such a record names are part of what cannot be trusted, so it is not assigned to a
    /// run: it might be a review of this one.
    /// </param>
    /// <param name="UnreadableLines">Lines of the store that could not be read at all, for any run.</param>
    private sealed record RunReviews(IReadOnlyList<StrategyRunReviewDto> Intact, int Damaged, int UnreadableLines);

    private async Task<RunReviews> LoadRunAsync(string runId, StrategyRunReadScope? scope, CancellationToken ct) =>
        SelectRun(await store.LoadAsync(ct).ConfigureAwait(false), runId, scope);

    private static StrategyRunReadScope RetainedScopeOf(StrategyRunEntry run) =>
        StrategyRunRepositoryVisibility.TryGetRetainedScope(run, out var retained)
            ? new StrategyRunReadScope(retained.TenantId, retained.CompanyId)
            : new StrategyRunReadScope(null, null);

    private static RunReviews SelectRun(StrategyRunReviewLoad load, string runId, StrategyRunReadScope? scope)
    {
        // Integrity is checked before a record's run or scope is read, never after filtering on them.
        var intact = load.Reviews.Where(IsIntact).ToArray();
        var ofRun = intact
            .Where(stored => string.Equals(stored.Review.RunId, runId, StringComparison.Ordinal) &&
                (scope is null || InScope(stored, scope)))
            .Select(static stored => stored.Review)
            .ToArray();
        return new RunReviews(ofRun, load.Reviews.Count - intact.Length, load.UnreadableLines);
    }

    /// <summary>
    /// Why the retained reviews cannot be relied on, or null. A record that cannot be read might be
    /// the one that holds the run, so it is never treated as absent.
    /// </summary>
    private static string? UnreadableReason(StrategyRunEntry run, RunReviews loaded)
    {
        if (loaded.Damaged > 0)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"{loaded.Damaged} retained review record(s) no longer match their identifier, so the run and tenant they name cannot be trusted and a review of run {run.RunId} cannot be ruled out. Restore the review store before promoting the run.");
        }

        return loaded.UnreadableLines > 0
            ? string.Create(CultureInfo.InvariantCulture,
                $"The review store holds {loaded.UnreadableLines} record(s) that cannot be read, so a review of run {run.RunId} cannot be ruled out. Restore the review store before promoting the run.")
            : null;
    }

    /// <summary>
    /// Why a live promotion of the paper run is held. A review that concludes against the run holds
    /// it until a later review supports it; a later wish to keep observing does not lift the hold.
    /// </summary>
    private static string? HoldReason(StrategyRunEntry paperRun, RunReviews loaded)
    {
        if (UnreadableReason(paperRun, loaded) is { } unreadable)
            return unreadable;

        var deciding = loaded.Intact.LastOrDefault(static review => review.Conclusion != Tokens.ConclusionContinueObserving);
        return deciding is not null && Tokens.IsAdverse(deciding.Conclusion)
            ? string.Create(CultureInfo.InvariantCulture,
                $"A retained review of paper run {paperRun.RunId} ({deciding.ReviewId}, {deciding.ReviewedAt:yyyy-MM-dd}, by {deciding.ReviewedBy}) concludes {deciding.Conclusion}, and no later review supports the run. Record a supporting review before promoting it to live.")
            : null;
    }

    private async Task<(StrategyRunResearchComparisonDto Comparison, bool ResearchLost)> ReadComparisonAsync(
        StrategyRunEntry run, string? researchRunId, StrategyRunReadScope scope, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(researchRunId))
        {
            var named = await _comparisons.GetAsync(run.RunId, researchRunId, scope, ct).ConfigureAwait(false);
            if (named is not null)
                return (named, false);
        }

        // The run itself is known to be readable here; a null only means the named backtest is not.
        var followed = await _comparisons.GetAsync(run.RunId, null, scope, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Run {run.RunId} could not be read for comparison.");
        return (followed, !string.IsNullOrWhiteSpace(researchRunId));
    }

    private async Task<StrategyRunEntry?> GetVisibleRunAsync(string runId, StrategyRunReadScope scope, CancellationToken ct)
    {
        var run = await repository.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
        return run is not null &&
            StrategyRunRepositoryVisibility.IsVisible(run, new StrategyRunRepositoryScope(scope.TenantId, scope.CompanyId))
            ? run
            : null;
    }

    private static IReadOnlyList<StrategyRunBehaviourMeasureDto> MeasuresToAcknowledge(
        StrategyRunResearchComparisonDto comparison) =>
        [.. comparison.Measures.Where(static measure => measure.Reading is
            Comparison.ReadingAbove or Comparison.ReadingBelow or Comparison.ReadingSmallSample or Comparison.ReadingUnavailable)];

    private static IReadOnlyList<string> SupportBlockers(StrategyRunEntry run, StrategyRunResearchComparisonDto comparison)
    {
        var blockers = new List<string>();
        if (run.RunType == RunType.Backtest)
        {
            blockers.Add("This run is a backtest.");
            return blockers;
        }

        if (comparison.Status != Comparison.StatusCompared)
            blockers.Add($"The run could not be compared with its research: {comparison.Summary}");
        else if (comparison.SameStrategyVersion != true)
            blockers.Add("The run and the backtest did not both retain the same strategy version, so the research does not describe what this run traded.");
        return blockers;
    }

    private static List<string> DescribeChanges(
        StrategyRunReviewDto review, StrategyRunEntry run, StrategyRunResearchComparisonDto now, bool researchLost)
    {
        var changes = new List<string>();
        if (researchLost)
            changes.Add($"The backtest the review read ({review.ResearchRunId}) can no longer be read.");
        else if (!string.Equals(review.ResearchRunId, now.ResearchRunId, StringComparison.Ordinal))
            changes.Add("The run is now compared with a different backtest.");
        if (!string.Equals(review.StrategyArtifactId, run.StrategyArtifactId, StringComparison.Ordinal))
            changes.Add("The run now retains a different strategy version.");
        if (!string.Equals(review.ResearchStrategyArtifactId, now.ResearchStrategyArtifactId, StringComparison.Ordinal))
            changes.Add("The backtest now retains a different strategy version.");
        if (review.ResultRecordedAt != run.EndedAt)
            changes.Add("The run's end was recorded or changed after the review.");
        if (!string.Equals(review.ComparisonStatus, now.Status, StringComparison.Ordinal))
            changes.Add($"The comparison read '{review.ComparisonStatus}' at the review and reads '{now.Status}' now.");

        foreach (var before in review.Measures)
        {
            var after = now.Measures.FirstOrDefault(measure => string.Equals(measure.Code, before.Code, StringComparison.Ordinal));
            if (after is null)
                changes.Add($"{before.Label} is no longer measured.");
            else if (before.Reading != after.Reading)
                changes.Add($"{before.Label} read {DescribeReading(before.Reading)} at the review and reads {DescribeReading(after.Reading)} now.");
            else if (before.Research != after.Research || before.Observed != after.Observed)
                changes.Add($"{before.Label} has different figures now.");
        }

        changes.AddRange(now.Measures
            .Where(measure => review.Measures.All(before => !string.Equals(before.Code, measure.Code, StringComparison.Ordinal)))
            .Select(static measure => $"{measure.Label} was not measured at the review."));
        return changes;
    }

    private static string DescribeReading(string reading) => reading switch
    {
        Comparison.ReadingAbove => "above range",
        Comparison.ReadingBelow => "below range",
        Comparison.ReadingWithin => "within range",
        Comparison.ReadingSmallSample => "too little observed to read",
        Comparison.ReadingNotJudged => "not judged",
        _ => "unavailable"
    };

    /// <summary>Hash of the run, its research run, both versions and every measured figure.</summary>
    internal static string ComputeFingerprint(StrategyRunEntry run, StrategyRunResearchComparisonDto comparison)
    {
        var text = new StringBuilder("run-review-fingerprint/1\n");
        Append(text, run.RunId);
        Append(text, run.RunType.ToString());
        Append(text, run.StrategyArtifactId);
        Append(text, run.InputHashSha256);
        Append(text, run.EndedAt?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        Append(text, comparison.Status);
        Append(text, comparison.ResearchRunId);
        Append(text, comparison.ResearchStrategyArtifactId);
        foreach (var measure in comparison.Measures.OrderBy(static measure => measure.Code, StringComparer.Ordinal))
        {
            Append(text, measure.Code);
            Append(text, Number(measure.Research));
            Append(text, Number(measure.Observed));
            Append(text, measure.Reading);
        }

        return Hash(text);
    }

    private static string ComputeReviewId(StrategyRunReviewDto review, string? tenantId, string? companyId)
    {
        var text = new StringBuilder("run-review/1\n");
        Append(text, tenantId);
        Append(text, companyId);
        Append(text, review.Fingerprint);
        Append(text, review.RunId);
        Append(text, review.Sequence.ToString(CultureInfo.InvariantCulture));
        Append(text, review.RunMode);
        Append(text, review.StrategyId);
        Append(text, review.StrategyArtifactId);
        Append(text, review.ResearchRunId);
        Append(text, review.ResearchStrategyArtifactId);
        Append(text, review.SameStrategyVersion?.ToString());
        Append(text, review.Conclusion);
        Append(text, review.Rationale);
        Append(text, review.ReviewedBy);
        Append(text, review.ReviewedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        Append(text, review.ResultRecordedAt?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        Append(text, review.ComparisonStatus);
        // The summary, labels and units are shown as what the reviewer read, so they are covered too.
        Append(text, review.ComparisonSummary);
        foreach (var measure in review.Measures)
        {
            Append(text, measure.Code);
            Append(text, measure.Label);
            Append(text, measure.Unit);
            Append(text, Number(measure.Research));
            Append(text, Number(measure.Observed));
            Append(text, measure.Reading);
        }

        foreach (var code in review.AcknowledgedMeasures)
            Append(text, code);
        return $"rr-{Hash(text)[..24]}";
    }

    private static void Append(StringBuilder text, string? value) =>
        text.Append(value is null ? "~" : value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value).Append('\n');

    private static string? Number(decimal? value) => value?.ToString("G29", CultureInfo.InvariantCulture);

    private static string Hash(StringBuilder text) =>
        Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(text.ToString());

    internal static bool InScope(StoredStrategyRunReview stored, StrategyRunReadScope scope) =>
        string.Equals(Meridian.Contracts.Text.TextPrimitives.NormalizeOptional(stored.TenantId), Meridian.Contracts.Text.TextPrimitives.NormalizeOptional(scope.TenantId), StringComparison.Ordinal) &&
        string.Equals(Meridian.Contracts.Text.TextPrimitives.NormalizeOptional(stored.CompanyId), Meridian.Contracts.Text.TextPrimitives.NormalizeOptional(scope.CompanyId), StringComparison.Ordinal);

    private static StrategyRunReviewResultDto Refused(string message) => new(Tokens.ResultRefused, message);
}
