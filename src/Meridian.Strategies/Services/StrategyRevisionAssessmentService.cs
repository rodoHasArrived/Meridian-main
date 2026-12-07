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
/// through its source run. The result describes retained records; whether a version may be
/// promoted, started or traded stays with the promotion and authorization services.
/// </remarks>
public sealed class StrategyRevisionAssessmentService(
    IStrategyRepository repository,
    StrategyVersionDiffService versions,
    IPromotionRecordStore? promotions = null,
    StrategyLiveAuthorizationService? liveAuthorization = null)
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
                ChangedInputs: [], Evidence: [], UnattributedRunCount: 0, OtherVersionRunCount: 0,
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

        IReadOnlyList<StrategyPromotionRecord>? approvals = null;
        if (promotions is not null)
        {
            // Approvals are scoped through their source run, as the promotion history is.
            approvals = (await promotions.LoadAllAsync(ct).ConfigureAwait(false))
                .Where(record => record.Decision == PromotionDecisionKinds.Approved && runsById.ContainsKey(record.SourceRunId))
                .ToArray();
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

        lines.Add(await AuthorizationLineAsync(diff, approvals, baseId, targetId, VersionOf, ct).ConfigureAwait(false));
        var evidence = lines.ToArray();
        return new StrategyRevisionAssessmentDto(
            diff.RunId, diff.Status, baseId, diff.BaseLabel, targetId, diff.TargetLabel, diff.IsIdentical,
            diff.ApprovalReusable, Summarize(diff, evidence),
            diff.Sections.Where(static section => section.State == StrategyVersionDiffTokens.Changed)
                .Select(static section => section.Category.ToString()).ToArray(),
            evidence, unattributed, otherVersion, BuildNotes(diff, unattributed, otherVersion, approvals is null),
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
                var status = liveAuthorization is null
                    ? null
                    : await liveAuthorization.DescribeAsync(record, ct).ConfigureAwait(false);
                var state = status?.State ?? Tokens.Unavailable;
                var reason = status?.Reason is { Length: > 0 } text ? $" {text}" : string.Empty;
                items.Add(new StrategyRevisionEvidenceItemDto(
                    record.TargetRunId ?? record.SourceRunId, record.PromotionId, record.PromotedAt,
                    string.Create(CultureInfo.InvariantCulture,
                        $"Live authorization for {grant.AllowedSymbols.Count} symbol(s), expiring {grant.ExpiresAt:yyyy-MM-dd}: {(status is null ? "current state not read" : state)}.{reason}"),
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
                : $"The governed inputs are the same, and the retained records name this version. {diff.Summary}";
        }

        var toProduce = lines.Where(static line => line.Standing == Tokens.ToProduceAgain)
            .Select(static line => line.Label.ToLowerInvariant()).ToArray();
        var unknown = lines.Count(static line => line.Standing == Tokens.Unavailable);
        var text = toProduce.Length == 0
            ? $"Nothing retained for {diff.BaseLabel} is missing for {diff.TargetLabel}."
            : $"Retained for {diff.BaseLabel} and not for {diff.TargetLabel}: {string.Join(", ", toProduce)}.";
        return unknown == 0 ? text : $"{text} {unknown} kind(s) could not be read.";
    }

    private static string[] BuildNotes(StrategyVersionDiffDto diff, int unattributed, int otherVersion, bool approvalsUnread)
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

        if (approvalsUnread)
            notes.Add("The approval history is not available in this host, so approval and authorization lines are unknown.");
        return [.. notes];
    }

    private static StrategyRevisionEvidenceItemDto Item(StrategyRunEntry run, DateTimeOffset recordedAt, string detail) =>
        new(run.RunId, null, recordedAt, detail);

    private static bool HasVersion(StrategyRunEntry run, string artifactId) =>
        string.Equals(run.StrategyArtifactId, artifactId, StringComparison.Ordinal);

    private static string Describe(StrategyRunStatus status) => status.ToString().ToLowerInvariant();
}
