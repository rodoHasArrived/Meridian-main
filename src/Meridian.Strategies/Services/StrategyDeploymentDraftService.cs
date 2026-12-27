using System.Globalization;
using System.Text;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Kinds = Meridian.Strategies.Interfaces.StrategyDeploymentDraftEventKinds;
using Tokens = Meridian.Contracts.Workstation.StrategyDeploymentDraftTokens;

namespace Meridian.Strategies.Services;

public enum StrategyDeploymentDraftOutcome
{
    Ok,
    NotFound,
    Invalid,
    Conflict
}

/// <summary>The result of a draft command: the draft as it now reads, or why nothing was recorded.</summary>
public sealed record StrategyDeploymentDraftResult(
    StrategyDeploymentDraftOutcome Outcome,
    StrategyDeploymentDraftDto? Draft,
    IReadOnlyList<string> Errors)
{
    internal static StrategyDeploymentDraftResult Ok(StrategyDeploymentDraftDto draft) => new(StrategyDeploymentDraftOutcome.Ok, draft, []);
    internal static StrategyDeploymentDraftResult NotFound() => new(StrategyDeploymentDraftOutcome.NotFound, null, []);
    internal static StrategyDeploymentDraftResult Invalid(IReadOnlyList<string> errors) => new(StrategyDeploymentDraftOutcome.Invalid, null, errors);
    internal static StrategyDeploymentDraftResult Conflict(string error) => new(StrategyDeploymentDraftOutcome.Conflict, null, [error]);
}

/// <summary>What the promotion gate says of a draft's source run.</summary>
public sealed record DeploymentDraftGateReading(bool Eligible, string? Reason, IReadOnlyList<string> BlockingReasons);

/// <summary>
/// Reads the promotion gate for a draft's source run. Supplied by the host so this service does
/// not depend on the promotion service, which in turn reads drafts through
/// <see cref="IDeploymentDraftPromotionEvidence"/>. Returns null when the gate has nothing for the run.
/// </summary>
public delegate Task<DeploymentDraftGateReading?> DeploymentDraftGateReader(
    StrategyRunEntry sourceRun, StrategyRunReadScope scope, CancellationToken ct);

/// <summary>
/// Retains a proposed deployment of one retained run — capital, loss tolerance, account, feed,
/// schedule and any parameter changes — and reads it against what that run retained.
/// </summary>
/// <remarks>
/// A draft approves, starts and reserves nothing, and no order check reads it. One thing reads it:
/// a promotion approval may cite a draft revision, and a cited revision is verified here before
/// the approval is accepted. A promotion still copies the source run's parameters and account, so
/// a draft that asks for something else is reported as blocked rather than applied. Drafts are
/// read within the tenant and company that recorded them.
/// </remarks>
public sealed class StrategyDeploymentDraftService(
    IStrategyRepository repository,
    IStrategyDeploymentDraftStore store,
    IPromotionRecordStore? promotions = null,
    DeploymentDraftGateReader? gate = null,
    TimeProvider? timeProvider = null) : IDeploymentDraftPromotionEvidence
{
    public const int MaxNameLength = 200;
    public const int MaxFieldLength = 200;
    public const int MaxNotesLength = 4_000;
    public const int MaxReasonLength = 2_000;
    public const int MaxParameterOverrides = 50;
    public const int MaxParameterLength = 500;

    public const string Authority =
        "A deployment draft records a proposed configuration and reads it against its source run. It approves, " +
        "starts and reserves nothing, and order checks do not read it. A promotion approval may cite a draft " +
        "revision; the citation is refused unless that revision is the latest, the draft is open, it names the " +
        "run being promoted, and no blocking finding stands. A promotion copies the source run's parameters and " +
        "fund account. The draft's capital, feed and schedule are retained for the approver and are not enforced. " +
        "Its choice for a passed loss tolerance applies to the run created by an approval that cites it.";

    // The scope a run is retained in travels in its parameter set; it is not a strategy parameter.
    private static readonly HashSet<string> ScopeParameters = new(StringComparer.Ordinal)
    {
        "workstationTenantId", "workstationCompanyId"
    };

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>The drafts retained in the caller's scope, most recently changed first.</summary>
    public async Task<StrategyDeploymentDraftListDto> ListAsync(StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        var summaries = Fold(load.Events, scope)
            .Select(Summarize)
            .OrderByDescending(static summary => summary.LastChangedAt)
            .ThenBy(static summary => summary.DraftId, StringComparer.Ordinal)
            .ToArray();
        return new StrategyDeploymentDraftListDto(summaries, load.UnreadableLines);
    }

    /// <summary>The draft as it reads against its source run now, or null when it is not visible.</summary>
    public async Task<StrategyDeploymentDraftDto?> GetAsync(string draftId, StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draftId);
        ArgumentNullException.ThrowIfNull(scope);
        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        var states = Fold(load.Events, scope);
        var state = states.FirstOrDefault(candidate => candidate.DraftId == draftId);
        return state is null ? null : await BuildAsync(state, states, scope, load.UnreadableLines, readGate: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The drafts that concern a run: the wording its own promotion cited, and the drafts that
    /// name it as their source. Returns null when the run is not visible.
    /// </summary>
    public async Task<StrategyRunDeploymentDraftsDto?> GetForRunAsync(string runId, StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(scope);
        var run = await repository.GetVisibleRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return null;

        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        var states = Fold(load.Events, scope);
        var notes = new List<string>();
        if (load.UnreadableLines > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"{load.UnreadableLines} stored draft record(s) cannot be read. One of them might concern this run."));
        }

        StrategyRunApprovedDeploymentDto? approvedUnder = null;
        var approvalUnreadable = false;
        if (run.RunType == RunType.Backtest)
        {
            notes.Add("A backtest is not created by a promotion, so no draft was cited for it.");
        }
        else if (promotions is null)
        {
            notes.Add("Promotion decisions cannot be read in this host, so the draft this run was approved under is unknown.");
        }
        else
        {
            var records = await promotions.LoadAllAsync(ct).ConfigureAwait(false);
            // A recovery attempt has its own identifier and runs under the approval of the run it recovers.
            var approvedRunId = run.RecoveryParentRunId is null ? run.RunId : run.CorrelationId ?? run.RunId;
            var record = records.LastOrDefault(candidate =>
                IsApproved(candidate) && string.Equals(candidate.TargetRunId, approvedRunId, StringComparison.Ordinal));
            if (record is null)
            {
                // A run a promotion created names its parent and the decision's audit reference.
                approvalUnreadable = run.ParentRunId is not null && run.AuditReference is not null;
                notes.Add(approvalUnreadable
                    ? "The promotion decision that created this run can no longer be read."
                    : "No retained promotion decision created this run.");
            }
            else if (FindCitation(record) is not { } cited)
            {
                notes.Add($"Promotion {record.PromotionId} created this run and cited no deployment draft.");
            }
            else
            {
                var state = states.FirstOrDefault(candidate => candidate.DraftId == cited.DraftId);
                var wording = state?.Revisions.FirstOrDefault(revision => revision.Revision == cited.Revision);
                approvalUnreadable = wording is null;
                if (wording is null)
                    notes.Add($"Promotion {record.PromotionId} cited draft {cited.DraftId} revision {cited.Revision}, which can no longer be read.");
                approvedUnder = new StrategyRunApprovedDeploymentDto(
                    cited.DraftId,
                    record.PromotionId,
                    cited.Revision,
                    state?.Current.Revision,
                    state is not null && state.Current.Revision > cited.Revision,
                    wording);
            }
        }

        var fromRun = states
            .Where(state => string.Equals(state.Source.SourceRunId, run.RunId, StringComparison.Ordinal))
            .Select(Summarize)
            .OrderByDescending(static summary => summary.LastChangedAt)
            .ToArray();
        return new StrategyRunDeploymentDraftsDto(run.RunId, run.RunType.ToString(), approvedUnder, fromRun, notes, approvalUnreadable);
    }

    /// <summary>Retains a new draft for a backtest (towards paper) or a paper run (towards live).</summary>
    public async Task<StrategyDeploymentDraftResult> CreateAsync(
        CreateStrategyDeploymentDraftRequest request, StrategyRunReadScope scope, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var errors = new List<string>();
        var sourceRunId = request.SourceRunId?.Trim() ?? string.Empty;
        if (sourceRunId.Length == 0)
            errors.Add("Name the run this deployment would be promoted from.");

        var run = sourceRunId.Length == 0 ? null : await repository.GetVisibleRunAsync(sourceRunId, scope, ct).ConfigureAwait(false);
        if (sourceRunId.Length > 0 && run is null)
            errors.Add($"Run {sourceRunId} was not found.");
        if (run is { RunType: RunType.Live })
            errors.Add("A live run cannot be promoted further, so no deployment can be drafted from it.");
        if (run is { IsResearchOnly: true })
            errors.Add(StrategyRunEntry.ResearchOnlyReason);

        var now = _time.GetUtcNow();
        var wording = BuildWording(
            1, request.Name, request.PlannedCapital, request.Currency, request.LossTolerance, request.FundAccountId,
            request.FeedReference, request.EvaluationSchedule, request.ParameterOverrides, request.Notes,
            reason: null, run, actor, now, errors, request.LossToleranceAction);
        if (errors.Count > 0 || wording is null || run is null)
            return StrategyDeploymentDraftResult.Invalid(errors);

        var draftId = "dd-" + Guid.NewGuid().ToString("N")[..16];
        var source = new StoredStrategyDeploymentDraftSource(
            run.RunId,
            run.RunType.ToString(),
            run.RunType == RunType.Backtest ? Tokens.TargetPaper : Tokens.TargetLive,
            run.StrategyId,
            run.StrategyName);
        await store.AppendAsync(
            draftId,
            _ => new StoredStrategyDeploymentDraftEvent(
                draftId, 1, Kinds.Created, scope.TenantId, scope.CompanyId, actor, now, source, wording),
            ct).ConfigureAwait(false);
        return await ReadResultAsync(draftId, scope, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Retains a new wording of an open draft and binds it to what the source run retains now.
    /// Earlier wordings are kept, including one a promotion has cited.
    /// </summary>
    public async Task<StrategyDeploymentDraftResult> ReviseAsync(
        string draftId, ReviseStrategyDeploymentDraftRequest request, StrategyRunReadScope scope, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draftId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        var state = Fold(load.Events, scope).FirstOrDefault(candidate => candidate.DraftId == draftId);
        if (state is null)
            return StrategyDeploymentDraftResult.NotFound();
        if (state.WithdrawnAt is not null)
            return StrategyDeploymentDraftResult.Conflict("This draft was withdrawn. Create a new draft instead of revising it.");

        var errors = new List<string>();
        var reason = Clean(request.Reason, MaxReasonLength, "The reason", errors);
        if (reason is null && errors.Count == 0)
            errors.Add("Write the reason for the revision.");

        var run = await repository.GetVisibleRunAsync(state.Source.SourceRunId, scope, ct).ConfigureAwait(false);
        if (run is null)
            errors.Add($"Source run {state.Source.SourceRunId} can no longer be read, so a revision cannot be bound to it.");

        var now = _time.GetUtcNow();
        var wording = BuildWording(
            request.ExpectedRevision + 1, request.Name, request.PlannedCapital, request.Currency, request.LossTolerance,
            request.FundAccountId, request.FeedReference, request.EvaluationSchedule, request.ParameterOverrides,
            request.Notes, reason, run, actor, now, errors, request.LossToleranceAction);
        if (errors.Count > 0 || wording is null)
            return StrategyDeploymentDraftResult.Invalid(errors);

        string? conflict = null;
        await store.AppendAsync(
            draftId,
            existing =>
            {
                var scoped = existing.Where(stored => InScope(stored, scope)).ToArray();
                if (scoped.Any(static stored => stored.Kind == Kinds.Withdrawn))
                {
                    conflict = "This draft was withdrawn. Create a new draft instead of revising it.";
                    return null;
                }

                var latest = scoped.Where(static stored => stored.Revision is not null).Max(static stored => stored.Revision!.Revision);
                if (latest != request.ExpectedRevision)
                {
                    conflict = string.Create(CultureInfo.InvariantCulture,
                        $"The draft is at revision {latest}, not {request.ExpectedRevision}. Read it again before revising.");
                    return null;
                }

                return new StoredStrategyDeploymentDraftEvent(
                    draftId, NextSequence(existing), Kinds.Revised, scope.TenantId, scope.CompanyId, actor, now, Revision: wording, Reason: reason);
            },
            ct).ConfigureAwait(false);
        return conflict is not null
            ? StrategyDeploymentDraftResult.Conflict(conflict)
            : await ReadResultAsync(draftId, scope, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Withdraws an open draft. Its wordings stay on record. A withdrawal cancels no promotion
    /// decision, stops no run and touches no order.
    /// </summary>
    public async Task<StrategyDeploymentDraftResult> WithdrawAsync(
        string draftId, WithdrawStrategyDeploymentDraftRequest request, StrategyRunReadScope scope, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draftId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        if (Fold(load.Events, scope).All(candidate => candidate.DraftId != draftId))
            return StrategyDeploymentDraftResult.NotFound();

        var errors = new List<string>();
        var reason = Clean(request.Reason, MaxReasonLength, "The reason", errors);
        if (reason is null && errors.Count == 0)
            errors.Add("Write the reason for withdrawing the draft.");
        if (errors.Count > 0)
            return StrategyDeploymentDraftResult.Invalid(errors);

        var now = _time.GetUtcNow();
        var already = false;
        await store.AppendAsync(
            draftId,
            existing =>
            {
                if (existing.Any(stored => InScope(stored, scope) && stored.Kind == Kinds.Withdrawn))
                {
                    already = true;
                    return null;
                }

                return new StoredStrategyDeploymentDraftEvent(
                    draftId, NextSequence(existing), Kinds.Withdrawn, scope.TenantId, scope.CompanyId, actor, now, Reason: reason);
            },
            ct).ConfigureAwait(false);
        return already
            ? StrategyDeploymentDraftResult.Conflict("This draft was already withdrawn.")
            : await ReadResultAsync(draftId, scope, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> VerifyCitationAsync(
        StrategyRunEntry sourceRun, RunType targetRunType, StrategyRunReadScope? scope, string citation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceRun);
        if (!TryParseCitation(citation, out var cited))
            return $"must name a draft revision as {Tokens.EvidenceReferencePrefix}{{draftId}}@{{revision}}";

        // An unscoped caller has already been given the run; read drafts within the run's own scope.
        var readScope = scope ?? StrategyRunRepositoryVisibility.RetainedScopeOf(sourceRun);
        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        if (load.UnreadableLines > 0)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"names draft {cited.DraftId}, which cannot be verified: {load.UnreadableLines} stored draft record(s) cannot be read");
        }

        var states = Fold(load.Events, readScope);
        var state = states.FirstOrDefault(candidate => candidate.DraftId == cited.DraftId);
        if (state is null)
            return $"names draft {cited.DraftId}, which is not retained";
        if (!string.Equals(state.Source.SourceRunId, sourceRun.RunId, StringComparison.Ordinal))
            return $"names draft {cited.DraftId}, which was written for run {state.Source.SourceRunId}, not {sourceRun.RunId}";
        if (!string.Equals(state.Source.TargetMode, TargetToken(targetRunType), StringComparison.Ordinal))
            return $"names draft {cited.DraftId}, which was written for a {state.Source.TargetMode} deployment";
        if (state.WithdrawnAt is not null)
            return $"names draft {cited.DraftId}, which was withdrawn";
        if (state.Current.Revision != cited.Revision)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"names revision {cited.Revision} of draft {cited.DraftId}, and the latest revision is {state.Current.Revision}");
        }

        // The approval evaluates the gate itself, so the gate is not read again here.
        var draft = await BuildAsync(state, states, readScope, load.UnreadableLines, readGate: false, ct).ConfigureAwait(false);
        var blocking = draft.Findings.Where(static finding => finding.Severity == Tokens.SeverityBlocking).ToArray();
        return blocking.Length == 0
            ? null
            : $"names draft {cited.DraftId}, which is blocked: {string.Join(" ", blocking.Select(static finding => finding.Summary))}";
    }

    /// <summary>The evidence reference a promotion approval cites for a draft revision.</summary>
    public static string BuildEvidenceReference(string draftId, int revision) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{Tokens.EvidenceRequirementKey}:{Tokens.EvidenceReferencePrefix}{draftId}@{revision}");

    /// <summary>Reads <c>{draftId}@{revision}</c>, with or without the <c>deployment-draft/</c> prefix.</summary>
    public static bool TryParseCitation(string? citation, out (string DraftId, int Revision) cited)
    {
        cited = default;
        var text = citation?.Trim() ?? string.Empty;
        if (text.StartsWith(Tokens.EvidenceReferencePrefix, StringComparison.OrdinalIgnoreCase))
            text = text[Tokens.EvidenceReferencePrefix.Length..];
        var at = text.LastIndexOf('@');
        if (at <= 0 || at == text.Length - 1)
            return false;
        if (!int.TryParse(text[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revision <= 0)
            return false;
        cited = (text[..at], revision);
        return true;
    }

    private async Task<StrategyDeploymentDraftResult> ReadResultAsync(string draftId, StrategyRunReadScope scope, CancellationToken ct)
    {
        var draft = await GetAsync(draftId, scope, ct).ConfigureAwait(false);
        return draft is null ? StrategyDeploymentDraftResult.NotFound() : StrategyDeploymentDraftResult.Ok(draft);
    }

    private async Task<StrategyDeploymentDraftDto> BuildAsync(
        DraftState state,
        IReadOnlyList<DraftState> all,
        StrategyRunReadScope scope,
        int unreadableLines,
        bool readGate,
        CancellationToken ct)
    {
        var current = state.Current;
        var findings = new List<StrategyDeploymentDraftFindingDto>();
        var run = await repository.GetVisibleRunAsync(state.Source.SourceRunId, scope, ct).ConfigureAwait(false);

        if (unreadableLines > 0)
        {
            findings.Add(new(
                Tokens.FindingStoreDamaged,
                Tokens.SeverityBlocking,
                string.Create(CultureInfo.InvariantCulture, $"{unreadableLines} stored draft record(s) cannot be read."),
                "One of them might be a later wording or a withdrawal of this draft, so it cannot be cited until the store is restored."));
        }

        if (run is null)
        {
            findings.Add(new(
                Tokens.FindingSourceUnavailable,
                Tokens.SeverityBlocking,
                $"Source run {state.Source.SourceRunId} can no longer be read.",
                "Nothing in this draft can be checked against it."));
        }
        else
        {
            AddBindingFindings(current, run, findings);
        }

        var parameters = ReadParameters(current, run, findings);
        var capital = ReadCapital(state, all, run, findings);
        AddAccountFindings(current, run, findings);

        var approval = await ReadApprovalAsync(state, ct).ConfigureAwait(false);
        if (approval is { RevisedSinceApproval: true })
        {
            findings.Add(new(
                Tokens.FindingRevisedAfterApproval,
                Tokens.SeverityInformation,
                string.Create(CultureInfo.InvariantCulture,
                    $"Promotion {approval.PromotionId} cited revision {approval.CitedRevision}. This is revision {current.Revision}."),
                "The later wording was not approved and changes nothing about the run that promotion created."));
        }

        var gateDto = new StrategyDeploymentDraftGateDto(false, null, null, []);
        if (readGate && gate is not null && run is not null && state.WithdrawnAt is null && approval is null)
        {
            var reading = await gate(run, scope, ct).ConfigureAwait(false);
            if (reading is not null)
            {
                gateDto = new StrategyDeploymentDraftGateDto(true, reading.Eligible, reading.Reason, reading.BlockingReasons);
                if (!reading.Eligible)
                {
                    findings.Add(new(
                        Tokens.FindingGateRefuses,
                        Tokens.SeverityReview,
                        "The promotion gate does not accept the source run now.",
                        reading.BlockingReasons.Count > 0 ? string.Join(" ", reading.BlockingReasons) : reading.Reason));
                }
            }
        }

        findings.Add(new(
            Tokens.FindingNotEnforced,
            Tokens.SeverityInformation,
            "Planned capital, feed and schedule are retained for the approver and are not enforced.",
            "A promotion copies the source run's parameters and fund account, and order admission reads cash and limits itself."));

        var blocked = findings.Any(static finding => finding.Severity == Tokens.SeverityBlocking);
        string readiness;
        string detail;
        if (state.WithdrawnAt is not null)
        {
            readiness = Tokens.ReadinessWithdrawn;
            detail = "This draft was withdrawn. Its wordings stay on record and it cannot be cited.";
        }
        else if (approval is not null)
        {
            readiness = Tokens.ReadinessApproved;
            detail = $"Promotion {approval.PromotionId} cited this draft. The decision, not the draft, created the target run.";
        }
        else if (blocked)
        {
            readiness = Tokens.ReadinessBlocked;
            detail = "A promotion that cites this draft is refused while a blocking finding stands.";
        }
        else if (gateDto is { Read: true, Eligible: false })
        {
            readiness = Tokens.ReadinessGateBlocked;
            detail = "The draft has no blocking finding. The promotion gate does not accept the source run now.";
        }
        else
        {
            readiness = Tokens.ReadinessCitable;
            detail = gateDto.Read
                ? "A promotion approval may cite this revision. Citing it approves nothing by itself."
                : "The draft has no blocking finding. The promotion gate was not read here; the approval evaluates it.";
        }

        return new StrategyDeploymentDraftDto(
            state.DraftId,
            state.WithdrawnAt is null ? Tokens.StatusOpen : Tokens.StatusWithdrawn,
            readiness,
            detail,
            state.Source.SourceRunId,
            state.Source.SourceRunMode,
            state.Source.TargetMode,
            state.Source.StrategyId,
            state.Source.StrategyName,
            current,
            [.. Enumerable.Reverse(state.Revisions)],
            findings,
            capital,
            parameters,
            gateDto,
            approval,
            readiness is Tokens.ReadinessCitable or Tokens.ReadinessGateBlocked
                ? BuildEvidenceReference(state.DraftId, current.Revision)
                : null,
            state.Revisions[0].RevisedBy,
            state.Revisions[0].RevisedAt,
            state.WithdrawnBy,
            state.WithdrawnAt,
            state.WithdrawalReason,
            unreadableLines,
            Authority);
    }

    private static void AddBindingFindings(
        StrategyDeploymentDraftRevisionDto current, StrategyRunEntry run, List<StrategyDeploymentDraftFindingDto> findings)
    {
        var changes = new List<string>();
        if (!string.Equals(current.SourceStrategyArtifactId, run.StrategyArtifactId, StringComparison.Ordinal))
            changes.Add($"strategy version (was {current.SourceStrategyArtifactId ?? "none"}, now {run.StrategyArtifactId ?? "none"})");
        if (!string.Equals(current.SourceInputHashSha256, run.InputHashSha256, StringComparison.Ordinal))
            changes.Add("input hash");
        if (!string.Equals(current.SourceParameterDigest, DigestParameters(run.ParameterSet), StringComparison.Ordinal))
            changes.Add("parameters");
        if (changes.Count > 0)
        {
            findings.Add(new(
                Tokens.FindingSourceChanged,
                Tokens.SeverityBlocking,
                string.Create(CultureInfo.InvariantCulture,
                    $"The source run no longer retains what revision {current.Revision} was written against: {string.Join(", ", changes)}."),
                "Revise the draft to bind it to the run as it is retained now."));
        }

        if (run.StrategyArtifactId is null)
        {
            findings.Add(new(
                Tokens.FindingNoStrategyVersion,
                Tokens.SeverityReview,
                "The source run retained no strategy version.",
                "The draft is bound to the run's parameters and input hash only, so a change to the strategy's rules would not be detected."));
        }
    }

    private static IReadOnlyList<StrategyDeploymentDraftParameterDto> ReadParameters(
        StrategyDeploymentDraftRevisionDto current, StrategyRunEntry? run, List<StrategyDeploymentDraftFindingDto> findings)
    {
        var rows = new List<StrategyDeploymentDraftParameterDto>();
        foreach (var (key, requested) in current.ParameterOverrides.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            string? sourceValue = null;
            var known = run?.ParameterSet is { } set && set.TryGetValue(key, out sourceValue);
            var covered = known && string.Equals(sourceValue, requested, StringComparison.Ordinal);
            rows.Add(new(key, known ? sourceValue : null, requested, covered));
            if (run is null || covered)
                continue;

            findings.Add(known
                ? new(
                    Tokens.FindingParameterNotResearched,
                    Tokens.SeverityBlocking,
                    $"Parameter {key} is {requested} in the draft and {sourceValue} in the source run.",
                    "A promotion copies the source run's parameters, and no retained result of this run used the requested value. " +
                    "Run the strategy with it and draft from that run.")
                : new(
                    Tokens.FindingParameterUnknown,
                    Tokens.SeverityBlocking,
                    $"Parameter {key} is not a parameter of the source run.",
                    "A promotion copies the source run's parameters, so this value would not reach the deployed strategy."));
        }

        return rows;
    }

    private static StrategyDeploymentDraftCapitalDto ReadCapital(
        DraftState state, IReadOnlyList<DraftState> all, StrategyRunEntry? run, List<StrategyDeploymentDraftFindingDto> findings)
    {
        var current = state.Current;
        var planned = current.PlannedCapital;
        var metrics = run?.Metrics?.Metrics;
        decimal? sourceCapital = metrics is { InitialCapital: > 0m } ? metrics.InitialCapital : null;
        // The same rule the research comparison applies: an imported summary-only backtest carries a
        // placeholder zero, and an account-bound paper session measures the whole account.
        var decided = run is not null && StrategyRunReadService.TryReadAccountOrImportedPerformance(run, out var performance)
            ? performance
            : (StrategyRunReadService.RunPerformance?)null;
        var withheld = metrics is null || run is { RunType: RunType.Backtest, HasSummaryOnlyResult: true } ||
            decided is { MaxDrawdown: null };
        decimal? drawdown = withheld ? null : metrics!.MaxDrawdownPercent;
        decimal? ratio = sourceCapital is { } capital ? Math.Round(planned / capital, 4, MidpointRounding.AwayFromZero) : null;
        decimal? drawdownAtPlanned = drawdown is { } fraction
            ? Math.Round(Math.Abs(fraction) * planned, 2, MidpointRounding.AwayFromZero)
            : null;

        if (run is not null)
        {
            if (sourceCapital is null)
            {
                findings.Add(new(
                    Tokens.FindingCapitalSourceUnavailable,
                    Tokens.SeverityReview,
                    "The source run retained no starting capital.",
                    "Whether the planned capital is larger than what was tested cannot be read."));
            }
            else if (planned > sourceCapital)
            {
                findings.Add(new(
                    Tokens.FindingCapitalAboveSource,
                    Tokens.SeverityReview,
                    string.Create(CultureInfo.InvariantCulture,
                        $"Planned capital {planned:0.##} is {ratio:0.####} times the source run's {sourceCapital:0.##}."),
                    "Order sizes, market impact and capacity at the larger amount were not part of the source run."));
            }

            if (current.LossTolerance is { } tolerance)
            {
                if (current.LossToleranceAction == Tokens.LossToleranceActionPause &&
                    state.Source.TargetMode == Tokens.TargetPaper && run.FundAccountId is not null)
                {
                    findings.Add(new(
                        Tokens.FindingPauseCannotAct,
                        Tokens.SeverityReview,
                        "The run would not be paused at the loss tolerance.",
                        "A paper run bound to a fund account is measured by the whole account's equity, so its own fall is unknown and the pause has nothing to act on."));
                }

                if (drawdownAtPlanned is not { } atPlanned)
                {
                    findings.Add(new(
                        Tokens.FindingDrawdownUnavailable,
                        Tokens.SeverityReview,
                        "The source run retained no measured drawdown.",
                        "The stated loss tolerance cannot be read against it."));
                }
                else if (atPlanned > tolerance)
                {
                    findings.Add(new(
                        Tokens.FindingDrawdownExceedsTolerance,
                        Tokens.SeverityBlocking,
                        string.Create(CultureInfo.InvariantCulture,
                            $"The source run's largest drawdown ({Math.Abs(drawdown!.Value):0.####} of equity) applied to the planned capital is {atPlanned:0.##}, above the stated loss tolerance of {tolerance:0.##}."),
                        "This is arithmetic on the retained result, not a forecast. Lower the capital, restate the tolerance, or draft from a run with a smaller drawdown."));
                }
            }
            else
            {
                findings.Add(new(
                    Tokens.FindingNoLossTolerance,
                    Tokens.SeverityInformation,
                    "No loss tolerance is stated.",
                    "The source run's drawdown is shown at the planned capital and is not read against a limit."));
            }
        }

        var competing = current.FundAccountId is null
            ? []
            : all.Where(other =>
                    other.DraftId != state.DraftId && other.WithdrawnAt is null &&
                    other.Current.FundAccountId == current.FundAccountId &&
                    string.Equals(other.Source.TargetMode, state.Source.TargetMode, StringComparison.Ordinal))
                .ToArray();
        var competingCapital = competing.Sum(static other => other.Current.PlannedCapital);
        if (competing.Length > 0)
        {
            findings.Add(new(
                Tokens.FindingCompetingDrafts,
                Tokens.SeverityReview,
                string.Create(CultureInfo.InvariantCulture,
                    $"{competing.Length} other open {state.Source.TargetMode} draft(s) plan {competingCapital:0.##} on the same fund account."),
                "Drafts reserve nothing and are not compared with the account's cash. Amounts in different currencies are summed as written."));
        }

        return new StrategyDeploymentDraftCapitalDto(
            planned, sourceCapital, ratio, drawdown is { } value ? Math.Abs(value) : null, drawdownAtPlanned,
            current.LossTolerance, competing.Length, competingCapital);
    }

    private static void AddAccountFindings(
        StrategyDeploymentDraftRevisionDto current, StrategyRunEntry? run, List<StrategyDeploymentDraftFindingDto> findings)
    {
        if (run is null)
            return;

        if (current.FundAccountId is { } requested && requested != run.FundAccountId)
        {
            findings.Add(new(
                Tokens.FindingAccountDiffers,
                Tokens.SeverityBlocking,
                run.FundAccountId is { } sourceAccount
                    ? $"The draft names fund account {requested} and the source run is bound to {sourceAccount}."
                    : $"The draft names fund account {requested} and the source run is bound to none.",
                "A promotion keeps the source run's fund account. Draft from a run bound to the account you intend."));
        }
        else if (current.FundAccountId is null && run.FundAccountId is { } carried)
        {
            findings.Add(new(
                Tokens.FindingAccountCarried,
                Tokens.SeverityInformation,
                $"The draft names no fund account. A promotion would keep the source run's account {carried}.",
                null));
        }
    }

    private async Task<StrategyDeploymentDraftApprovalDto?> ReadApprovalAsync(DraftState state, CancellationToken ct)
    {
        if (promotions is null)
            return null;

        var records = await promotions.LoadAllAsync(ct).ConfigureAwait(false);
        foreach (var record in records)
        {
            if (!IsApproved(record) ||
                !string.Equals(record.SourceRunId, state.Source.SourceRunId, StringComparison.Ordinal) ||
                FindCitation(record) is not { } cited ||
                !string.Equals(cited.DraftId, state.DraftId, StringComparison.Ordinal))
            {
                continue;
            }

            return new StrategyDeploymentDraftApprovalDto(
                record.PromotionId, record.TargetRunId, cited.Revision, record.ApprovedBy, record.PromotedAt,
                state.Current.Revision > cited.Revision);
        }

        return null;
    }

    private static bool IsApproved(StrategyPromotionRecord record) =>
        string.Equals(record.Decision, PromotionDecisionKinds.Approved, StringComparison.OrdinalIgnoreCase);

    private static (string DraftId, int Revision)? FindCitation(StrategyPromotionRecord record)
    {
        foreach (var reference in record.EvidenceReferences ?? [])
        {
            if (!string.Equals(
                    PromotionEvidenceReference.GetRequirementKey(reference), Tokens.EvidenceRequirementKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = PromotionEvidenceReference.GetValue(reference);
            if (value.StartsWith(Tokens.EvidenceReferencePrefix, StringComparison.OrdinalIgnoreCase) &&
                TryParseCitation(value, out var cited))
            {
                return cited;
            }
        }

        return null;
    }

    private static StrategyDeploymentDraftRevisionDto? BuildWording(
        int revision,
        string? name,
        decimal? plannedCapital,
        string? currency,
        decimal? lossTolerance,
        Guid? fundAccountId,
        string? feedReference,
        string? evaluationSchedule,
        IReadOnlyDictionary<string, string>? parameterOverrides,
        string? notes,
        string? reason,
        StrategyRunEntry? run,
        string actor,
        DateTimeOffset now,
        List<string> errors,
        string? lossToleranceAction)
    {
        var cleanName = Clean(name, MaxNameLength, "The name", errors);
        if (string.IsNullOrWhiteSpace(name))
            errors.Add("Name the draft.");

        if (plannedCapital is not { } capital)
            errors.Add("State the planned capital.");
        else if (capital <= 0m)
            errors.Add("Planned capital must be greater than zero.");

        if (lossTolerance is < 0m)
            errors.Add("A loss tolerance is an amount of zero or more.");
        if (lossTolerance is { } tolerance && plannedCapital is { } planned && tolerance > planned)
            errors.Add("A loss tolerance cannot exceed the planned capital.");

        var cleanAction = string.IsNullOrWhiteSpace(lossToleranceAction) ? null : lossToleranceAction.Trim().ToLowerInvariant();
        if (cleanAction is not (null or Tokens.LossToleranceActionWarn or Tokens.LossToleranceActionPause))
            errors.Add($"What happens past the loss tolerance is {Tokens.LossToleranceActionWarn} or {Tokens.LossToleranceActionPause}.");
        if (cleanAction == Tokens.LossToleranceActionPause && lossTolerance is null)
            errors.Add("State the loss tolerance at which the run is to be paused.");

        var cleanCurrency = string.IsNullOrWhiteSpace(currency) ? null : currency.Trim().ToUpperInvariant();
        if (cleanCurrency is not null && (cleanCurrency.Length != 3 || !cleanCurrency.All(static letter => letter is >= 'A' and <= 'Z')))
            errors.Add("Currency is a three-letter code such as USD.");
        if (fundAccountId == Guid.Empty)
            errors.Add("The fund account is not a valid identifier.");

        var cleanFeed = Clean(feedReference, MaxFieldLength, "The feed", errors);
        var cleanSchedule = Clean(evaluationSchedule, MaxFieldLength, "The schedule", errors);
        var cleanNotes = Clean(notes, MaxNotesLength, "The notes", errors);

        var overrides = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawKey, rawValue) in parameterOverrides ?? new Dictionary<string, string>())
        {
            var key = rawKey?.Trim() ?? string.Empty;
            var value = rawValue?.Trim() ?? string.Empty;
            if (key.Length == 0 || value.Length == 0)
                errors.Add("A parameter change needs a name and a value.");
            else if (key.Length > MaxParameterLength || value.Length > MaxParameterLength)
                errors.Add($"A parameter name or value can be at most {MaxParameterLength} characters.");
            else if (ScopeParameters.Contains(key))
                errors.Add($"{key} records where a run is retained and is not a strategy parameter.");
            else if (!overrides.TryAdd(key, value))
                errors.Add($"Parameter {key} is listed more than once.");
        }

        if (overrides.Count > MaxParameterOverrides)
            errors.Add($"A draft can list at most {MaxParameterOverrides} parameter changes.");

        if (errors.Count > 0 || run is null || cleanName is null)
            return null;

        return new StrategyDeploymentDraftRevisionDto(
            revision, cleanName, plannedCapital!.Value, cleanCurrency, lossTolerance, fundAccountId, cleanFeed, cleanSchedule,
            overrides, cleanNotes, reason, run.StrategyArtifactId, run.InputHashSha256, DigestParameters(run.ParameterSet),
            actor, now, cleanAction);
    }

    /// <summary>Digest of a run's parameters in key order. A run without parameters has the digest of none.</summary>
    internal static string DigestParameters(IReadOnlyDictionary<string, string>? parameters)
    {
        var text = new StringBuilder("meridian.deployment-draft.parameters.v1");
        foreach (var (key, value) in (parameters ?? new Dictionary<string, string>()).OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            text.Append('\n').Append(key.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(key)
                .Append('=').Append((value ?? string.Empty).Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        }

        return Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(text.ToString());
    }

    private static string? Clean(string? value, int maxLength, string name, List<string> errors)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        if (text.Length > maxLength)
        {
            errors.Add($"{name} can be at most {maxLength} characters.");
            return null;
        }

        return text;
    }

    private static string TargetToken(RunType runType) => runType == RunType.Live ? Tokens.TargetLive : Tokens.TargetPaper;

    private static int NextSequence(IReadOnlyList<StoredStrategyDeploymentDraftEvent> existing) =>
        existing.Count == 0 ? 1 : existing.Max(static stored => stored.Sequence) + 1;

    private static StrategyDeploymentDraftSummaryDto Summarize(DraftState state) => new(
        state.DraftId,
        state.Current.Name,
        state.WithdrawnAt is null ? Tokens.StatusOpen : Tokens.StatusWithdrawn,
        state.Source.SourceRunId,
        state.Source.TargetMode,
        state.Source.StrategyId,
        state.Source.StrategyName,
        state.Current.Revision,
        state.Current.PlannedCapital,
        state.Current.Currency,
        state.Current.FundAccountId,
        state.Revisions[0].RevisedBy,
        state.Revisions[0].RevisedAt,
        state.LastChangedAt);

    private static bool InScope(StoredStrategyDeploymentDraftEvent stored, StrategyRunReadScope scope) =>
        string.Equals(stored.TenantId, scope.TenantId, StringComparison.Ordinal) &&
        string.Equals(stored.CompanyId, scope.CompanyId, StringComparison.Ordinal);

    /// <summary>
    /// Folds events into drafts, reading only those recorded in the caller's tenant and company.
    /// A draft exists once its first wording is retained; events before that are not applied.
    /// </summary>
    private static IReadOnlyList<DraftState> Fold(IReadOnlyList<StoredStrategyDeploymentDraftEvent> events, StrategyRunReadScope scope)
    {
        var states = new Dictionary<string, DraftState>(StringComparer.Ordinal);
        var order = new List<DraftState>();
        foreach (var stored in events)
        {
            if (!InScope(stored, scope))
                continue;

            if (!states.TryGetValue(stored.DraftId, out var state))
            {
                if (stored.Kind != Kinds.Created || stored.Source is null || stored.Revision is null)
                    continue;
                state = new DraftState(stored.DraftId, stored.Source);
                states[stored.DraftId] = state;
                order.Add(state);
            }

            state.LastChangedAt = stored.At;
            switch (stored.Kind)
            {
                case Kinds.Created or Kinds.Revised when stored.Revision is not null:
                    state.Revisions.Add(stored.Revision);
                    break;
                case Kinds.Withdrawn when state.WithdrawnAt is null:
                    state.WithdrawnBy = stored.Actor;
                    state.WithdrawnAt = stored.At;
                    state.WithdrawalReason = stored.Reason;
                    break;
            }
        }

        return order;
    }

    private sealed class DraftState(string draftId, StoredStrategyDeploymentDraftSource source)
    {
        public string DraftId { get; } = draftId;
        public StoredStrategyDeploymentDraftSource Source { get; } = source;
        public List<StrategyDeploymentDraftRevisionDto> Revisions { get; } = [];
        public DateTimeOffset LastChangedAt { get; set; }
        public string? WithdrawnBy { get; set; }
        public DateTimeOffset? WithdrawnAt { get; set; }
        public string? WithdrawalReason { get; set; }
        public StrategyDeploymentDraftRevisionDto Current => Revisions[^1];
    }
}
