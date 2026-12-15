using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Tokens = Meridian.Contracts.Workstation.StrategyRevisionAssessmentTokens;

namespace Meridian.Strategies.Services;

/// <summary>
/// States which retained evidence and approvals belong to the strategy version a run used, and
/// which of them another version of the strategy does not have.
/// </summary>
/// <remarks>
/// Read-only. A record belongs to a version when the run it is retained on, or the approval
/// itself, carries that version's artifact identifier. Nothing is inferred from a strategy name
/// or a version label. Only runs visible to the caller's scope are read, and an approval is read
/// only through a source run that retained the caller's own tenant and company. The result describes retained records; whether a version may be
/// promoted, started or traded stays with the promotion and authorization services.
/// </remarks>
public sealed class StrategyRevisionAssessmentService(
    IStrategyRepository repository,
    StrategyVersionDiffService versions,
    IPromotionRecordStore? promotions = null,
    StrategyLiveAuthorizationService? liveAuthorization = null,
    StrategyRunReviewService? runReviews = null)
{
    /// <summary>Most records listed per version for one kind. Counts are always complete.</summary>
    public const int MaxItemsPerSide = 10;

    /// <summary>What the assessment is and is not, returned with every reading.</summary>
    public const string AuthorityStatement =
        "This lists retained records by the strategy version they were made for. It approves, " +
        "extends and withdraws nothing. Whether a version may be promoted or traded is decided " +
        "by the promotion review and the live authorization check.";

    /// <summary>
    /// Assesses <paramref name="runId"/>'s version against <paramref name="againstRunId"/>'s, or
    /// against the current saved design when no second run is named. Returns null when a named
    /// run is not visible to <paramref name="scope"/>.
    /// </summary>
    public async Task<StrategyRevisionAssessmentDto?> GetAsync(
        string runId,
        string? againstRunId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(scope);

        var diff = await versions.GetAsync(runId, againstRunId, scope, ct).ConfigureAwait(false);
        if (diff is null)
            return null;

        if (diff.Status != StrategyVersionDiffTokens.StatusCompared ||
            diff.BaseArtifactId is not { } baseId || diff.TargetArtifactId is not { } targetId)
        {
            return new StrategyRevisionAssessmentDto(
                diff.RunId, diff.Status, diff.BaseArtifactId, diff.BaseLabel, diff.TargetArtifactId,
                diff.TargetLabel, IsIdentical: false, ApprovalReusable: false, diff.Summary,
                ChangedInputs: [], Evidence: [], UnattributedRunCount: null, OtherVersionRunCount: null,
                UnassignedApprovalCount: null,
                Notes: ["Without two retained versions, records cannot be assigned to one of them."],
                AuthorityStatement);
        }

        var repositoryScope = new StrategyRunRepositoryScope(scope.TenantId, scope.CompanyId);
        var runs = await ReadStrategyRunsAsync(runId, againstRunId, repositoryScope, ct).ConfigureAwait(false);
        var runsById = runs.ToDictionary(static run => run.RunId, StringComparer.Ordinal);

        var baseRuns = runs.Where(run => HasVersion(run, baseId)).ToArray();
        var targetRuns = diff.IsIdentical ? baseRuns : runs.Where(run => HasVersion(run, targetId)).ToArray();
        var unattributed = runs.Count(static run => string.IsNullOrWhiteSpace(run.StrategyArtifactId));
        var otherVersion = runs.Count - unattributed - runs.Count(run => HasVersion(run, baseId) || HasVersion(run, targetId));

        // An approval is read only through a source run that retained the caller's own tenant and
        // company, as the promotion history is. A run that names no scope is readable as a run,
        // but the approvals decided on it are not handed to every tenant.
        IReadOnlyList<StrategyPromotionRecord>? approvals = null;
        int? unassignedApprovals = null;
        if (promotions is not null)
        {
            var strategyIds = runs.Select(static run => run.StrategyId).ToHashSet(StringComparer.Ordinal);
            var assigned = new List<StrategyPromotionRecord>();
            var unassigned = 0;
            foreach (var record in await promotions.LoadAllAsync(ct).ConfigureAwait(false))
            {
                if (record.Decision != PromotionDecisionKinds.Approved || record.StrategyId is null ||
                    !strategyIds.Contains(record.StrategyId))
                {
                    continue;
                }

                if (record.SourceRunId is { } sourceRunId && runsById.TryGetValue(sourceRunId, out var source) &&
                    HasExactScope(source, repositoryScope) &&
                    !string.IsNullOrWhiteSpace(record.StrategyArtifactId ?? source.StrategyArtifactId))
                {
                    assigned.Add(record);
                }
                else if (record.SourceRunId is not { } missingRunId || !runsById.ContainsKey(missingRunId))
                {
                    // A source run in another tenant or company is that scope's business and is not
                    // counted. Only an approval whose source run is no longer retained is unassigned.
                    var elsewhere = record.SourceRunId is null
                        ? null
                        : await repository.GetRunByIdAsync(record.SourceRunId, ct).ConfigureAwait(false);
                    if (elsewhere is null)
                        unassigned++;
                }
                else
                {
                    unassigned++;
                }
            }

            approvals = assigned;
            unassignedApprovals = unassigned;
        }

        string? VersionOf(StrategyPromotionRecord record) =>
            !string.IsNullOrWhiteSpace(record.StrategyArtifactId)
                ? record.StrategyArtifactId
                : runsById[record.SourceRunId].StrategyArtifactId;

        var lines = new List<StrategyRevisionEvidenceLineDto>
        {
            RunLine(Tokens.KindBacktest, "Backtest", diff, baseRuns, targetRuns,
                static run => run.RunType == RunType.Backtest && run.Metrics is not null,
                static run => Item(run, run.EndedAt ?? run.StartedAt,
                    $"Backtest result, {Describe(StrategyRunRepositoryOrdering.MapStatus(run))}")),
            RunLine(Tokens.KindWalkForward, "Out-of-sample evidence", diff, baseRuns, targetRuns,
                static run => run.WalkForwardEvidence is not null,
                static run => Item(run, run.WalkForwardEvidence!.RecordedAt, string.Create(CultureInfo.InvariantCulture,
                    $"Walk-forward evidence over {run.WalkForwardEvidence.WindowCount} window(s), recorded on the {run.RunType.ToString().ToLowerInvariant()} run"))),
            ApprovalLine(Tokens.KindPaperApproval, "Paper approval", diff, approvals, baseId, targetId, VersionOf,
                static record => record.TargetRunType == RunType.Paper,
                static record => new StrategyRevisionEvidenceItemDto(
                    record.SourceRunId, record.PromotionId, record.PromotedAt,
                    $"Approved for paper by {record.ApprovedBy ?? "an unrecorded reviewer"}")),
            RunLine(Tokens.KindPaperRun, "Paper run", diff, baseRuns, targetRuns,
                static run => run.RunType == RunType.Paper,
                static run => Item(run, run.EndedAt ?? run.StartedAt, string.Create(CultureInfo.InvariantCulture,
                    $"Paper run, {Describe(StrategyRunRepositoryOrdering.MapStatus(run))}, {run.PaperValidationReferences.Count} validation reference(s)"))),
            ApprovalLine(Tokens.KindLiveApproval, "Live approval", diff, approvals, baseId, targetId, VersionOf,
                static record => record.TargetRunType == RunType.Live,
                static record => new StrategyRevisionEvidenceItemDto(
                    record.SourceRunId, record.PromotionId, record.PromotedAt,
                    $"Approved for live by {record.ApprovedBy ?? "an unrecorded reviewer"}"))
        };

        // A host without the review service has no reviews to assign; the kind is then not listed.
        if (runReviews is not null)
            lines.Insert(4, await RunReviewLineAsync(runReviews, diff, runs, baseId, targetId, scope, ct).ConfigureAwait(false));

        lines.Add(await AuthorizationLineAsync(diff, approvals, baseId, targetId, VersionOf, ct).ConfigureAwait(false));

        // While some approvals could not be assigned, "none" is not established for an approval kind.
        var evidence = lines.Select(line =>
            unassignedApprovals is > 0 && line.Standing == Tokens.NotHeld && IsApprovalKind(line.Kind)
                ? line with
                {
                    Standing = Tokens.Unavailable,
                    BaseCount = null,
                    TargetCount = null,
                    Detail = "None could be assigned to either version, but some approvals of this strategy could not be assigned at all. Unknown is not none."
                }
                : line).ToArray();
        var otherStrategy = runs.Select(static run => run.StrategyId).Distinct(StringComparer.Ordinal).Count() > 1;
        return new StrategyRevisionAssessmentDto(
            diff.RunId, diff.Status, baseId, diff.BaseLabel, targetId, diff.TargetLabel, diff.IsIdentical,
            diff.ApprovalReusable, Summarize(diff, evidence),
            diff.Sections.Where(static section => section.State == StrategyVersionDiffTokens.Changed)
                .Select(static section => section.Category.ToString()).ToArray(),
            evidence, unattributed, otherVersion, unassignedApprovals,
            BuildNotes(diff, unattributed, otherVersion, approvals is null, unassignedApprovals ?? 0, otherStrategy),
            AuthorityStatement);
    }

    private async Task<IReadOnlyList<StrategyRunEntry>> ReadStrategyRunsAsync(
        string runId, string? againstRunId, StrategyRunRepositoryScope scope, CancellationToken ct)
    {
        // The diff has already established that both named runs are visible.
        var strategyIds = new List<string>(2);
        foreach (var id in new[] { runId, againstRunId })
        {
            if (string.IsNullOrWhiteSpace(id))
                continue;
            var run = await repository.GetRunByIdAsync(id, ct).ConfigureAwait(false);
            if (run is not null && StrategyRunRepositoryVisibility.IsVisible(run, scope) &&
                !strategyIds.Contains(run.StrategyId, StringComparer.Ordinal))
            {
                strategyIds.Add(run.StrategyId);
            }
        }

        var runs = new Dictionary<string, StrategyRunEntry>(StringComparer.Ordinal);
        foreach (var strategyId in strategyIds)
        {
            await foreach (var run in repository.GetRunsAsync(strategyId, ct).ConfigureAwait(false))
            {
                if (StrategyRunRepositoryVisibility.IsVisible(run, scope))
                    runs[run.RunId] = run;
            }
        }

        return [.. runs.Values];
    }

    private static StrategyRevisionEvidenceLineDto RunLine(
        string kind,
        string label,
        StrategyVersionDiffDto diff,
        IReadOnlyList<StrategyRunEntry> baseRuns,
        IReadOnlyList<StrategyRunEntry> targetRuns,
        Func<StrategyRunEntry, bool> holds,
        Func<StrategyRunEntry, StrategyRevisionEvidenceItemDto> describe)
    {
        var baseItems = baseRuns.Where(holds).Select(describe).ToArray();
        var targetItems = diff.IsIdentical ? baseItems : targetRuns.Where(holds).Select(describe).ToArray();
        return Line(kind, label, diff, baseItems, targetItems);
    }

    private static StrategyRevisionEvidenceLineDto ApprovalLine(
        string kind,
        string label,
        StrategyVersionDiffDto diff,
        IReadOnlyList<StrategyPromotionRecord>? approvals,
        string baseId,
        string targetId,
        Func<StrategyPromotionRecord, string?> versionOf,
        Func<StrategyPromotionRecord, bool> holds,
        Func<StrategyPromotionRecord, StrategyRevisionEvidenceItemDto> describe)
    {
        if (approvals is null)
            return UnavailableLine(kind, label);

        StrategyRevisionEvidenceItemDto[] For(string version) => approvals
            .Where(record => holds(record) && string.Equals(versionOf(record), version, StringComparison.Ordinal))
            .Select(describe)
            .ToArray();

        var baseItems = For(baseId);
        return Line(kind, label, diff, baseItems, diff.IsIdentical ? baseItems : For(targetId));
    }

    /// <summary>
    /// The latest review of each paper or live run, counted for the version the review itself
    /// retained. A review of one version says nothing about how another version traded.
    /// </summary>
    private static async Task<StrategyRevisionEvidenceLineDto> RunReviewLineAsync(
        StrategyRunReviewService runReviews,
        StrategyVersionDiffDto diff,
        IReadOnlyList<StrategyRunEntry> runs,
        string baseId,
        string targetId,
        StrategyRunReadScope scope,
        CancellationToken ct)
    {
        const string Label = "Run review";
        var reviews = await runReviews
            .GetLatestReviewsAsync(runs.Where(static run => run.RunType != RunType.Backtest).Select(static run => run.RunId).ToArray(), scope, ct)
            .ConfigureAwait(false);
        StrategyRevisionEvidenceItemDto[] For(string version) => reviews
            .Where(review => string.Equals(review.StrategyArtifactId, version, StringComparison.Ordinal))
            .Select(static review => new StrategyRevisionEvidenceItemDto(
                review.RunId, null, review.ReviewedAt,
                $"Latest review of this {review.RunMode.ToLowerInvariant()} run, by {review.ReviewedBy}: {review.Conclusion}"))
            .ToArray();

        var baseItems = For(baseId);
        return Line(Tokens.KindRunReview, Label, diff, baseItems, diff.IsIdentical ? baseItems : For(targetId));
    }

    private async Task<StrategyRevisionEvidenceLineDto> AuthorizationLineAsync(
        StrategyVersionDiffDto diff,
        IReadOnlyList<StrategyPromotionRecord>? approvals,
        string baseId,
        string targetId,
        Func<StrategyPromotionRecord, string?> versionOf,
        CancellationToken ct)
    {
        const string Label = "Live authorization";
        if (approvals is null)
            return UnavailableLine(Tokens.KindLiveAuthorization, Label);

        async Task<StrategyRevisionEvidenceItemDto[]> ForAsync(string version)
        {
            var items = new List<StrategyRevisionEvidenceItemDto>();
            foreach (var record in approvals)
            {
                if (record.LiveAuthorization is not { } grant ||
                    !string.Equals(versionOf(record), version, StringComparison.Ordinal))
                {
                    continue;
                }

                // Without the authorization service the grant is on record but its present state is unknown.
                StrategyLiveAuthorizationStatus? status = null;
                var unverified = false;
                if (liveAuthorization is not null)
                {
                    try
                    {
                        status = await liveAuthorization.DescribeAsync(record, ct).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // An unreadable revocation or artifact record is never read as "no revocation":
                        // the grant stays listed with its state unknown.
                        unverified = true;
                    }
                }

                var state = status?.State ?? Tokens.Unavailable;
                var reason = status?.Reason is { Length: > 0 } text ? $" {text}" : string.Empty;
                items.Add(new StrategyRevisionEvidenceItemDto(
                    record.TargetRunId ?? record.SourceRunId, record.PromotionId, record.PromotedAt,
                    string.Create(CultureInfo.InvariantCulture,
                        $"Live authorization for {grant.AllowedSymbols.Count} symbol(s), expiring {grant.ExpiresAt:yyyy-MM-dd}: {(unverified ? "current state could not be verified" : status is null ? "current state not read" : state)}.{reason}"),
                    state));
            }

            return [.. items];
        }

        var baseItems = await ForAsync(baseId).ConfigureAwait(false);
        var targetItems = diff.IsIdentical ? baseItems : await ForAsync(targetId).ConfigureAwait(false);
        return Line(Tokens.KindLiveAuthorization, Label, diff, baseItems, targetItems);
    }

    private static StrategyRevisionEvidenceLineDto Line(
        string kind,
        string label,
        StrategyVersionDiffDto diff,
        IReadOnlyList<StrategyRevisionEvidenceItemDto> baseItems,
        IReadOnlyList<StrategyRevisionEvidenceItemDto> targetItems)
    {
        var standing = (diff.IsIdentical, baseItems.Count, targetItems.Count) switch
        {
            (_, 0, 0) => Tokens.NotHeld,
            (true, _, _) when !diff.ApprovalReusable => Tokens.SameInputsResaved,
            (true, _, _) => Tokens.SameVersion,
            (false, > 0, 0) => Tokens.ToProduceAgain,
            (false, 0, > 0) => Tokens.HeldByTargetOnly,
            _ => Tokens.HeldByBoth
        };
        var lower = char.ToLowerInvariant(label[0]) + label[1..];
        var detail = standing switch
        {
            Tokens.NotHeld => $"No {lower} is retained for either version.",
            Tokens.SameVersion => $"Both sides are one version, so its {lower} records belong to both.",
            Tokens.SameInputsResaved =>
                $"The governed inputs are the same, but the design was saved again after this run. These {lower} records name the earlier saved revision, and the promotion review asks for a backtest of the latest one.",
            Tokens.ToProduceAgain =>
                $"Retained for {diff.BaseLabel} only. The records name that version and do not cover {diff.TargetLabel}.",
            Tokens.HeldByTargetOnly => $"Retained for {diff.TargetLabel} only.",
            _ => "Each version retains its own records. Neither set stands in for the other."
        };
        return new StrategyRevisionEvidenceLineDto(
            kind, label, standing, baseItems.Count, targetItems.Count, Newest(baseItems), Newest(targetItems), detail);
    }

    private static StrategyRevisionEvidenceLineDto UnavailableLine(string kind, string label) =>
        new(kind, label, Tokens.Unavailable, null, null, [], [],
            "The approval history could not be read here, so this is unknown. Unknown is not none.");

    private static IReadOnlyList<StrategyRevisionEvidenceItemDto> Newest(
        IReadOnlyList<StrategyRevisionEvidenceItemDto> items) =>
        [.. items.OrderByDescending(static item => item.RecordedAt)
            .ThenBy(static item => item.RunId, StringComparer.Ordinal)
            .Take(MaxItemsPerSide)];

    private static string Summarize(StrategyVersionDiffDto diff, IReadOnlyList<StrategyRevisionEvidenceLineDto> lines)
    {
        if (diff.IsIdentical)
        {
            return diff.ApprovalReusable
                ? "Both sides are the same version. Its retained evidence and approvals belong to both."
                : $"The governed inputs are the same, but the retained records name an earlier saved revision. {diff.Summary}";
        }

        var toProduce = lines.Where(static line => line.Standing == Tokens.ToProduceAgain)
            .Select(static line => line.Label.ToLowerInvariant()).ToArray();
        var unknown = lines.Count(static line => line.Standing == Tokens.Unavailable);
        var text = toProduce.Length == 0
            ? $"Nothing retained for {diff.BaseLabel} is missing for {diff.TargetLabel}."
            : $"Retained for {diff.BaseLabel} and not for {diff.TargetLabel}: {string.Join(", ", toProduce)}.";
        return unknown == 0 ? text : $"{text} {unknown} kind(s) could not be read.";
    }

    private static string[] BuildNotes(
        StrategyVersionDiffDto diff, int unattributed, int otherVersion, bool approvalsUnread, int unassignedApprovals, bool otherStrategy)
    {
        var notes = new List<string>
        {
            "Holding a record is not passing a check. The promotion review reads the figures and decides."
        };
        if (!diff.IsIdentical)
            notes.Add("A record is counted for a version only when it carries that version's identifier. A matching name or label is not used.");
        if (unattributed > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"{unattributed} run(s) of this strategy retained no version and are counted for neither side."));
        }

        if (otherVersion > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"{otherVersion} run(s) of this strategy belong to other versions and are not shown."));
        }

        if (unassignedApprovals > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"{unassignedApprovals} approval(s) of this strategy could not be assigned to a version here: the run each was decided on is no longer retained, names no tenant and company, or retained no version."));
        }

        if (otherStrategy)
            notes.Add("The two runs belong to different strategies. Records of both are read, each under its own version.");
        if (diff.TargetLabel == StrategyVersionDiffService.CurrentDraftLabel && !diff.IsIdentical)
            notes.Add("The saved design is read under this run's cost and fill assumptions. A backtest of it under other assumptions is a different version and is not counted for it.");
        if (approvalsUnread)
            notes.Add("The approval history is not available in this host, so approval and authorization lines are unknown.");
        return [.. notes];
    }

    private static StrategyRevisionEvidenceItemDto Item(StrategyRunEntry run, DateTimeOffset recordedAt, string detail) =>
        new(run.RunId, null, recordedAt, detail);

    private static bool IsApprovalKind(string kind) =>
        kind is Tokens.KindPaperApproval or Tokens.KindLiveApproval or Tokens.KindLiveAuthorization;

    private static bool HasExactScope(StrategyRunEntry run, StrategyRunRepositoryScope scope) =>
        StrategyRunRepositoryVisibility.TryGetRetainedScope(run, out var retained) &&
        StrategyRunRepositoryVisibility.TryCreateScopeKey(scope, out var requested) &&
        retained == requested;

    private static bool HasVersion(StrategyRunEntry run, string artifactId) =>
        string.Equals(run.StrategyArtifactId, artifactId, StringComparison.Ordinal);

    private static string Describe(StrategyRunStatus status) => status.ToString().ToLowerInvariant();
}
