using System.Globalization;
using System.Text;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Kinds = Meridian.Strategies.Interfaces.InvestmentThesisEventKinds;
using Tokens = Meridian.Contracts.Workstation.InvestmentThesisTokens;

namespace Meridian.Strategies.Services;

public enum InvestmentThesisOutcome
{
    Ok,
    NotFound,
    Invalid,
    Conflict
}

/// <summary>The result of a thesis command: the thesis as it now reads, or why nothing was recorded.</summary>
public sealed record InvestmentThesisResult(
    InvestmentThesisOutcome Outcome,
    InvestmentThesisDto? Thesis,
    IReadOnlyList<string> Errors)
{
    internal static InvestmentThesisResult Ok(InvestmentThesisDto thesis) => new(InvestmentThesisOutcome.Ok, thesis, []);
    internal static InvestmentThesisResult NotFound() => new(InvestmentThesisOutcome.NotFound, null, []);
    internal static InvestmentThesisResult Invalid(params string[] errors) => new(InvestmentThesisOutcome.Invalid, null, errors);
    internal static InvestmentThesisResult Invalid(IReadOnlyList<string> errors) => new(InvestmentThesisOutcome.Invalid, null, errors);
    internal static InvestmentThesisResult Conflict(string error) => new(InvestmentThesisOutcome.Conflict, null, [error]);
}

/// <summary>
/// Retains why a strategy is being researched and what would count against it, links the
/// strategy versions put forward to test it, and reads the stated criteria on their retained runs.
/// </summary>
/// <remarks>
/// A thesis is a research record. Recording or concluding one approves nothing: the promotion
/// review shows the theses a run was researched under, but no promotion gate, live authorization
/// or order admission decides on them. Every figure comes from a run retained
/// in the caller's tenant and company; a figure that is not retained is unavailable, never zero.
/// </remarks>
public sealed partial class InvestmentThesisService(
    IStrategyRepository repository,
    IInvestmentThesisStore store,
    TimeProvider? timeProvider = null,
    StrategyRetirementChecks? retirementChecks = null)
{
    public const int MaxCriteria = 12;
    public const int MaxTitleLength = 200;
    public const int MaxRationaleLength = 4000;
    public const int MaxFieldLength = 1000;
    public const int MaxReasonLength = 2000;

    public const string Method =
        "Each criterion is read on one retained result. Research criteria are read on the backtest named as the " +
        "candidate's research; deployed criteria on the most recently started paper or live run of the same strategy " +
        "version. Returns and drawdown are fractions (0.10 is 10%). A drawdown criterion is an upper limit and every " +
        "other criterion a floor; a figure equal to its threshold meets it. A figure the result does not retain is " +
        "unavailable, not zero and not met. The counts of versions and backtests tried are stated without any " +
        "adjustment for multiple testing. Meeting the criteria describes retained results; it does not establish " +
        "that the thesis is true or that the strategy will be profitable, and it gives no permission to trade.";

    private static readonly HashSet<string> ResearchOnlyMeasures = new(StringComparer.Ordinal)
    {
        Tokens.MeasureAnnualizedReturn, Tokens.MeasureSharpeRatio,
        Tokens.MeasureOutOfSampleSharpe, Tokens.MeasureWalkForwardDegradation
    };

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>The theses retained in the caller's scope, most recently changed first.</summary>
    public async Task<InvestmentThesisListDto> ListAsync(StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        var summaries = Fold(load.Events, scope)
            .Select(static state => new InvestmentThesisSummaryDto(
                state.ThesisId,
                state.Current.Title,
                state.Current.Revision,
                state.ActiveCandidates.Count,
                state.Conclusions.LastOrDefault()?.Conclusion,
                state.Revisions[0].StatedBy,
                state.Revisions[0].StatedAt,
                state.LastChangedAt))
            .OrderByDescending(static summary => summary.LastChangedAt)
            .ThenBy(static summary => summary.ThesisId, StringComparer.Ordinal)
            .ToArray();
        return new InvestmentThesisListDto(summaries, load.UnreadableLines);
    }

    /// <summary>The thesis with the evidence retained for its candidates now, or null when it is not visible.</summary>
    public async Task<InvestmentThesisDto?> GetAsync(string thesisId, StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thesisId);
        ArgumentNullException.ThrowIfNull(scope);
        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        var state = Fold(load.Events, scope).FirstOrDefault(candidate => candidate.ThesisId == thesisId);
        return state is null ? null : await BuildAsync(state, scope, load.UnreadableLines, ct).ConfigureAwait(false);
    }

    /// <summary>The theses a run was researched under, or null when the run is not visible.</summary>
    public async Task<StrategyRunThesesDto?> GetForRunAsync(string runId, StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(scope);
        var run = await repository.GetVisibleRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return null;

        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        var links = new List<StrategyRunThesisLinkDto>();
        foreach (var state in Fold(load.Events, scope))
        {
            var best = state.ActiveCandidates
                .Select(candidate => (Candidate: candidate, Relation: Relate(run, candidate)))
                .Where(static pair => pair.Relation is not null)
                .OrderBy(static pair => RelationRank(pair.Relation!))
                .ThenBy(static pair => pair.Candidate.LinkedAt)
                .FirstOrDefault();
            if (best.Relation is null)
                continue;

            links.Add(new StrategyRunThesisLinkDto(
                state.ThesisId,
                state.Current.Title,
                state.Current.Revision,
                best.Relation,
                best.Candidate.CandidateId,
                best.Candidate.RunId,
                best.Candidate.Label,
                state.Current.Rationale,
                state.Current.InvalidatedBy,
                state.Conclusions.LastOrDefault()?.Conclusion,
                RelationDetail(best.Relation),
                state.Current.ExpectedSign));
        }

        var notes = new List<string>();
        if (run.StrategyArtifactId is null)
            notes.Add("This run retained no strategy version, so it is matched only as a named research run or a run started from one.");
        AddUnreadableNote(notes, load.UnreadableLines);
        return new StrategyRunThesesDto(
            run.RunId,
            run.RunType.ToString(),
            run.StrategyArtifactId,
            links.OrderBy(static link => RelationRank(link.Relation)).ThenBy(static link => link.Title, StringComparer.Ordinal).ToArray(),
            notes);
    }

    /// <summary>Records a new thesis, optionally with its first candidate.</summary>
    public async Task<InvestmentThesisResult> StateAsync(
        StateInvestmentThesisRequest request,
        StrategyRunReadScope scope,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var errors = new List<string>();
        var now = _time.GetUtcNow();
        var revision = BuildRevision(
            1, request.Title, request.Rationale, request.ExpectedReturnSource, request.Universe, request.Horizon,
            request.Benchmark, request.InvalidatedBy, request.Criteria, actor, now, revisionReason: null, errors,
            request.ExpectedSign);

        // The candidate is checked before anything is written, so a thesis is not left half recorded.
        StrategyRunEntry? candidateRun = null;
        if (!string.IsNullOrWhiteSpace(request.CandidateRunId))
        {
            candidateRun = await repository.GetVisibleRunAsync(request.CandidateRunId.Trim(), scope, ct).ConfigureAwait(false);
            if (candidateRun is null)
                errors.Add("The run named as the first candidate was not found.");
            else if (candidateRun.RunType != RunType.Backtest)
                errors.Add(NotABacktest);
        }

        var label = Clean(request.CandidateLabel, MaxTitleLength, "The candidate label", errors);
        if (errors.Count > 0 || revision is null)
            return InvestmentThesisResult.Invalid(errors);

        var thesisId = $"thesis-{Guid.NewGuid():N}";
        // The first wording and the first candidate are written in one append, so a failure
        // cannot leave the thesis recorded without the candidate the caller named.
        await store.AppendManyAsync(thesisId, existing =>
        {
            if (existing.Count > 0)
                throw new InvalidOperationException("A new thesis identifier was already in use.");
            var events = new List<StoredInvestmentThesisEvent>
            {
                new(thesisId, 1, Kinds.Stated, scope.TenantId, scope.CompanyId, actor, now, Revision: revision)
            };
            if (candidateRun is not null)
            {
                events.Add(new StoredInvestmentThesisEvent(
                    thesisId, 2, Kinds.CandidateLinked, scope.TenantId, scope.CompanyId, actor, now,
                    Candidate: NewCandidate(candidateRun, label, actor, now, 2, 1)));
            }

            return events;
        }, ct).ConfigureAwait(false);

        return InvestmentThesisResult.Ok((await GetAsync(thesisId, scope, CancellationToken.None).ConfigureAwait(false))!);
    }

    /// <summary>Adds a new wording of the thesis. Earlier wordings stay retained.</summary>
    public async Task<InvestmentThesisResult> ReviseAsync(
        string thesisId,
        ReviseInvestmentThesisRequest request,
        StrategyRunReadScope scope,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thesisId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var errors = new List<string>();
        var reason = Clean(request.Reason, MaxReasonLength, "The reason for the revision", errors);
        if (reason is null && errors.Count == 0)
            errors.Add("State why the thesis is being revised.");

        var now = _time.GetUtcNow();
        var revision = BuildRevision(
            request.ExpectedRevision + 1, request.Title, request.Rationale, request.ExpectedReturnSource, request.Universe,
            request.Horizon, request.Benchmark, request.InvalidatedBy, request.Criteria, actor, now, reason, errors,
            request.ExpectedSign);
        if (errors.Count > 0 || revision is null)
            return InvestmentThesisResult.Invalid(errors);

        InvestmentThesisResult? refusal = null;
        await store.AppendAsync(thesisId, existing =>
        {
            var state = Fold(existing, scope).FirstOrDefault();
            if (state is null)
            {
                refusal = InvestmentThesisResult.NotFound();
                return null;
            }

            if (state.Current.Revision != request.ExpectedRevision)
            {
                refusal = InvestmentThesisResult.Conflict(
                    $"The thesis is at revision {state.Current.Revision}, not {request.ExpectedRevision}. Read it again before revising.");
                return null;
            }

            return new StoredInvestmentThesisEvent(
                thesisId, NextSequence(existing), Kinds.Revised, scope.TenantId, scope.CompanyId, actor, now, Revision: revision);
        }, ct).ConfigureAwait(false);

        return refusal ?? InvestmentThesisResult.Ok((await GetAsync(thesisId, scope, CancellationToken.None).ConfigureAwait(false))!);
    }

    /// <summary>Links a strategy version to the thesis by naming the backtest that is its research.</summary>
    public async Task<InvestmentThesisResult> LinkCandidateAsync(
        string thesisId,
        LinkInvestmentThesisCandidateRequest request,
        StrategyRunReadScope scope,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thesisId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var errors = new List<string>();
        var label = Clean(request.Label, MaxTitleLength, "The candidate label", errors);
        if (string.IsNullOrWhiteSpace(request.RunId))
            errors.Add("Name the backtest that is the candidate's research.");
        if (errors.Count > 0)
            return InvestmentThesisResult.Invalid(errors);

        var run = await repository.GetVisibleRunAsync(request.RunId!.Trim(), scope, ct).ConfigureAwait(false);
        if (run is null)
            return InvestmentThesisResult.Invalid("The run named as the candidate was not found.");
        if (run.RunType != RunType.Backtest)
            return InvestmentThesisResult.Invalid(NotABacktest);

        var now = _time.GetUtcNow();
        InvestmentThesisResult? refusal = null;
        await store.AppendAsync(thesisId, existing =>
        {
            var state = Fold(existing, scope).FirstOrDefault();
            if (state is null)
            {
                refusal = InvestmentThesisResult.NotFound();
                return null;
            }

            var duplicate = state.ActiveCandidates.FirstOrDefault(candidate =>
                candidate.RunId == run.RunId ||
                (candidate.StrategyArtifactId is not null && candidate.StrategyArtifactId == run.StrategyArtifactId));
            if (duplicate is not null)
            {
                refusal = InvestmentThesisResult.Conflict(duplicate.RunId == run.RunId
                    ? "This backtest is already a candidate of the thesis."
                    : $"This strategy version is already a candidate, with backtest {duplicate.RunId} as its research. Withdraw that candidate to name a different backtest.");
                return null;
            }

            return new StoredInvestmentThesisEvent(
                thesisId, NextSequence(existing), Kinds.CandidateLinked, scope.TenantId, scope.CompanyId, actor, now,
                Candidate: NewCandidate(run, label, actor, now, NextSequence(existing), state.Current.Revision));
        }, ct).ConfigureAwait(false);

        return refusal ?? InvestmentThesisResult.Ok((await GetAsync(thesisId, scope, CancellationToken.None).ConfigureAwait(false))!);
    }

    /// <summary>Withdraws a candidate. The link and the withdrawal both stay in the history.</summary>
    public async Task<InvestmentThesisResult> WithdrawCandidateAsync(
        string thesisId,
        WithdrawInvestmentThesisCandidateRequest request,
        StrategyRunReadScope scope,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thesisId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var errors = new List<string>();
        var reason = Clean(request.Reason, MaxReasonLength, "The reason for the withdrawal", errors);
        if (reason is null && errors.Count == 0)
            errors.Add("State why the candidate is being withdrawn.");
        if (string.IsNullOrWhiteSpace(request.CandidateId))
            errors.Add("Name the candidate to withdraw.");
        if (errors.Count > 0)
            return InvestmentThesisResult.Invalid(errors);

        var candidateId = request.CandidateId!.Trim();
        var now = _time.GetUtcNow();
        InvestmentThesisResult? refusal = null;
        await store.AppendAsync(thesisId, existing =>
        {
            var state = Fold(existing, scope).FirstOrDefault();
            if (state is null || state.ActiveCandidates.All(candidate => candidate.CandidateId != candidateId))
            {
                refusal = InvestmentThesisResult.NotFound();
                return null;
            }

            return new StoredInvestmentThesisEvent(
                thesisId, NextSequence(existing), Kinds.CandidateWithdrawn, scope.TenantId, scope.CompanyId, actor, now,
                WithdrawnCandidateId: candidateId, Reason: reason);
        }, ct).ConfigureAwait(false);

        return refusal ?? InvestmentThesisResult.Ok((await GetAsync(thesisId, scope, CancellationToken.None).ConfigureAwait(false))!);
    }

    /// <summary>
    /// Records a person's conclusion on the figures they read. <c>supported-so-far</c> is refused
    /// unless a candidate meets every research criterion and no deployed criterion is unmet.
    /// </summary>
    public async Task<InvestmentThesisResult> ConcludeAsync(
        string thesisId,
        ConcludeInvestmentThesisRequest request,
        StrategyRunReadScope scope,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thesisId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var errors = new List<string>();
        var conclusion = request.Conclusion?.Trim();
        if (conclusion is null || !Tokens.Conclusions.Contains(conclusion, StringComparer.Ordinal))
            errors.Add($"The conclusion must be one of: {string.Join(", ", Tokens.Conclusions)}.");
        var reason = Clean(request.Reason, MaxReasonLength, "The reason for the conclusion", errors);
        if (reason is null && errors.Count == 0)
            errors.Add("State the reason for the conclusion.");
        if (string.IsNullOrWhiteSpace(request.ExpectedFingerprint))
            errors.Add("Name the fingerprint of the reading the conclusion is based on.");
        if (errors.Count > 0)
            return InvestmentThesisResult.Invalid(errors);

        // The reading is built before the lock is taken: it reads the run store, which the thesis
        // lock does not cover. The fingerprint below ties the conclusion to exactly that reading,
        // and the event count ties it to the thesis history the reading was built from.
        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        var state = Fold(load.Events, scope).FirstOrDefault(candidate => candidate.ThesisId == thesisId);
        if (state is null)
            return InvestmentThesisResult.NotFound();

        var thesis = await BuildAsync(state, scope, load.UnreadableLines, ct).ConfigureAwait(false);
        if (!string.Equals(thesis.EvidenceFingerprint, request.ExpectedFingerprint!.Trim(), StringComparison.Ordinal))
        {
            return InvestmentThesisResult.Conflict(
                "The thesis, its candidates or their figures changed since they were read. Read the thesis again before concluding.");
        }

        if (conclusion == Tokens.ConclusionSupportedSoFar)
        {
            var refusals = WhySupportIsRefused(thesis, load.UnreadableLines);
            if (refusals.Count > 0)
                return InvestmentThesisResult.Invalid(refusals);
        }

        var now = _time.GetUtcNow();
        InvestmentThesisResult? refusal = null;
        await store.AppendAsync(thesisId, existing =>
        {
            if (Fold(existing, scope).FirstOrDefault()?.EventCount != state.EventCount)
            {
                refusal = InvestmentThesisResult.Conflict("The thesis changed while the conclusion was being recorded. Read it again.");
                return null;
            }

            var sequence = NextSequence(existing);
            return new StoredInvestmentThesisEvent(
                thesisId, sequence, Kinds.Concluded, scope.TenantId, scope.CompanyId, actor, now,
                Conclusion: new InvestmentThesisConclusionDto(
                    "tc-" + Hash($"{thesisId}|{sequence}|{thesis.EvidenceFingerprint}|{conclusion}")[..16],
                    conclusion!,
                    reason!,
                    thesis.Current.Revision,
                    thesis.EvidenceFingerprint,
                    thesis.Trials.CandidateCount,
                    thesis.Trials.BacktestsOfCandidateVersions,
                    actor,
                    now));
        }, ct).ConfigureAwait(false);

        return refusal ?? InvestmentThesisResult.Ok((await GetAsync(thesisId, scope, CancellationToken.None).ConfigureAwait(false))!);
    }

    private const string NotABacktest =
        "A candidate is named by the backtest that is its research. Paper and live runs of the same strategy version are read from there.";

    private static List<string> WhySupportIsRefused(InvestmentThesisDto thesis, int unreadableLines)
    {
        var refusals = new List<string>();
        if (unreadableLines > 0)
        {
            refusals.Add($"{unreadableLines} stored thesis record(s) could not be read, so the history of this thesis cannot be confirmed complete.");
        }

        if (thesis.Current.Criteria.All(static criterion => criterion.Stage != Tokens.StageResearch))
        {
            refusals.Add("The thesis states no research criterion, so there is nothing a result could be said to support.");
            return refusals;
        }

        if (thesis.Candidates.Count == 0)
        {
            refusals.Add("The thesis has no candidate.");
            return refusals;
        }

        var supporting = false;
        var candidateRefusals = new List<string>();
        foreach (var evidence in thesis.Candidates)
        {
            var name = evidence.Candidate.Label ?? evidence.Candidate.RunId;
            if (evidence.Research is null)
            {
                candidateRefusals.Add($"Candidate {name}: its research backtest could not be read.");
                continue;
            }

            if (evidence.Research.NotMet > 0 || evidence.Research.Unavailable > 0)
            {
                candidateRefusals.Add(
                    $"Candidate {name}: {evidence.Research.NotMet} research criterion(s) not met and {evidence.Research.Unavailable} unavailable.");
                continue;
            }

            if (evidence.Deployed is { NotMet: > 0 } deployed)
            {
                candidateRefusals.Add(
                    $"Candidate {name}: {deployed.NotMet} criterion(s) not met on {deployed.RunMode.ToLowerInvariant()} run {deployed.RunId}.");
                continue;
            }

            supporting = true;
        }

        if (!supporting)
        {
            refusals.Add("No candidate meets every research criterion with no deployed criterion unmet.");
            refusals.AddRange(candidateRefusals);
        }

        return refusals;
    }

    private async Task<InvestmentThesisDto> BuildAsync(
        ThesisState state,
        StrategyRunReadScope scope,
        int unreadableLines,
        CancellationToken ct)
    {
        var current = state.Current;
        var researchCriteria = current.Criteria.Where(static criterion => criterion.Stage == Tokens.StageResearch).ToArray();
        var deployedCriteria = current.Criteria.Where(static criterion => criterion.Stage == Tokens.StageDeployed).ToArray();
        var runsByStrategy = new Dictionary<string, IReadOnlyList<StrategyRunEntry>>(StringComparer.Ordinal);
        var versionBacktests = new HashSet<string>(StringComparer.Ordinal);
        var evidence = new List<InvestmentThesisCandidateEvidenceDto>();
        DateTimeOffset? earliestResearchEnd = null;

        foreach (var candidate in state.ActiveCandidates)
        {
            if (!runsByStrategy.TryGetValue(candidate.StrategyId, out var strategyRuns))
            {
                strategyRuns = await GetVisibleRunsAsync(candidate.StrategyId, scope, ct).ConfigureAwait(false);
                runsByStrategy[candidate.StrategyId] = strategyRuns;
            }

            var versionRuns = strategyRuns.Where(run => IsOfVersion(run, candidate)).ToArray();
            var backtests = versionRuns.Where(static run => run.RunType == RunType.Backtest).ToArray();
            var deployedRuns = versionRuns.Where(static run => run.RunType != RunType.Backtest)
                .OrderByDescending(static run => run.StartedAt)
                .ThenByDescending(static run => run.RunId, StringComparer.Ordinal)
                .ToArray();
            foreach (var backtest in backtests)
                versionBacktests.Add(backtest.RunId);

            var notes = new List<string>();
            var researchRun = backtests.FirstOrDefault(run => run.RunId == candidate.RunId);
            InvestmentThesisStageEvidenceDto? research = null;
            if (researchRun is null)
            {
                notes.Add("The backtest named as this candidate's research is no longer retained or visible. Nothing is read in its place.");
            }
            else
            {
                research = ReadStage(researchRun, researchCriteria);
                if (researchRun.EndedAt is { } ended && (earliestResearchEnd is null || ended < earliestResearchEnd))
                    earliestResearchEnd = ended;
            }

            var deployed = deployedRuns.Length > 0 ? ReadStage(deployedRuns[0], deployedCriteria) : null;
            if (deployedRuns.Length > 1)
                notes.Add($"{deployedRuns.Length - 1} earlier paper or live run(s) of this version are not read here.");
            if (candidate.StrategyArtifactId is null)
                notes.Add("The research run retained no strategy version, so only that run and runs started from it are counted for this candidate.");

            int? meeting = researchCriteria.Length == 0
                ? null
                : backtests.Count(run => ReadStage(run, researchCriteria) is { NotMet: 0, Unavailable: 0 });
            evidence.Add(new InvestmentThesisCandidateEvidenceDto(
                candidate,
                research,
                deployed,
                backtests.Length,
                meeting,
                deployedRuns.Count(static run => run.RunType == RunType.Paper),
                deployedRuns.Count(static run => run.RunType == RunType.Live),
                notes));
        }

        var otherBacktests = runsByStrategy.Values
            .SelectMany(static runs => runs)
            .Where(static run => run.RunType == RunType.Backtest)
            .Select(static run => run.RunId)
            .Distinct(StringComparer.Ordinal)
            .Count(runId => !versionBacktests.Contains(runId));
        var withdrawn = state.Candidates.Where(static candidate => candidate.WithdrawnAt is not null).ToArray();
        // A result read through a candidate that was later withdrawn was still available when the
        // criteria were written.
        foreach (var candidate in withdrawn)
        {
            var seen = await repository.GetVisibleRunAsync(candidate.RunId, scope, ct).ConfigureAwait(false);
            if (seen?.EndedAt is { } ended && (earliestResearchEnd is null || ended < earliestResearchEnd))
                earliestResearchEnd = ended;
        }

        var criteriaStatedAt = CriteriaLastChangedAt(state.Revisions);
        var statedAfterResults = current.Criteria.Count > 0 && earliestResearchEnd is { } end && end < criteriaStatedAt;
        var trials = new InvestmentThesisTrialDisclosureDto(
            evidence.Count,
            withdrawn.Length,
            versionBacktests.Count,
            otherBacktests,
            statedAfterResults,
            TrialStatement(evidence.Count, withdrawn.Length, versionBacktests.Count, otherBacktests, statedAfterResults));

        var fingerprint = Fingerprint(current, evidence, withdrawn);
        var conclusion = state.Conclusions.LastOrDefault();
        string? currency = null;
        var changes = new List<string>();
        if (conclusion is not null)
        {
            if (conclusion.EvidenceFingerprint == fingerprint)
            {
                currency = Tokens.CurrencyCurrent;
            }
            else
            {
                currency = Tokens.CurrencySuperseded;
                if (conclusion.Revision != current.Revision)
                    changes.Add($"The thesis was revised after the conclusion (revision {conclusion.Revision} to {current.Revision}).");
                if (conclusion.CandidateCount != evidence.Count)
                    changes.Add($"The conclusion was reached on {conclusion.CandidateCount} candidate(s); there are now {evidence.Count}.");
                if (changes.Count == 0)
                    changes.Add("The candidates or the figures read for them changed after the conclusion.");
            }
        }

        var notesOnThesis = new List<string>();
        AddUnreadableNote(notesOnThesis, unreadableLines);
        if (current.Criteria.Count == 0)
            notesOnThesis.Add("The thesis states no measurable criterion, so nothing is read against the candidates' results.");

        return new InvestmentThesisDto(
            state.ThesisId,
            conclusion is null ? Tokens.StatusOpen
                : currency == Tokens.CurrencyCurrent ? Tokens.StatusConcluded : Tokens.StatusConclusionSuperseded,
            current,
            state.Revisions.Take(state.Revisions.Count - 1).Reverse().ToArray(),
            evidence,
            withdrawn,
            trials,
            conclusion,
            currency,
            changes,
            state.Conclusions.Take(Math.Max(0, state.Conclusions.Count - 1)).Reverse().ToArray(),
            fingerprint,
            notesOnThesis,
            Method)
        {
            Retirements = [.. state.Retirements.AsEnumerable().Reverse()]
        };
    }

    private static string TrialStatement(int candidates, int withdrawn, int versionBacktests, int otherBacktests, bool statedAfterResults)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"{candidates} candidate version(s) with {versionBacktests} retained backtest(s) between them are read under this thesis.");
        if (withdrawn > 0)
            text.Append(CultureInfo.InvariantCulture, $" {withdrawn} candidate(s) were withdrawn.");
        if (otherBacktests > 0)
            text.Append(CultureInfo.InvariantCulture, $" {otherBacktests} further retained backtest(s) of the same strategies belong to versions that are not candidates.");
        if (statedAfterResults)
            text.Append(" The criteria now in force were stated after a candidate's research backtest had ended, so they were written with a result available.");
        text.Append(" The more that is tried, the more likely one result meets the criteria by chance. No adjustment is applied.");
        return text.ToString();
    }

    private static DateTimeOffset CriteriaLastChangedAt(IReadOnlyList<InvestmentThesisRevisionDto> revisions)
    {
        var index = revisions.Count - 1;
        while (index > 0 && SameCriteria(revisions[index], revisions[index - 1]))
            index--;
        return revisions[index].StatedAt;
    }

    private static bool SameCriteria(InvestmentThesisRevisionDto left, InvestmentThesisRevisionDto right) =>
        left.Criteria.Select(CriterionKey).SequenceEqual(right.Criteria.Select(CriterionKey), StringComparer.Ordinal);

    private static string CriterionKey(InvestmentThesisCriterionDto criterion) =>
        $"{criterion.Stage}|{criterion.Measure}|{criterion.Threshold.ToString(CultureInfo.InvariantCulture)}";

    private static InvestmentThesisStageEvidenceDto ReadStage(StrategyRunEntry run, IReadOnlyList<InvestmentThesisCriterionDto> criteria)
    {
        var figures = StrategyRunResearchComparisonService.ReadRetainedFigures(run);
        var readings = criteria.Select(criterion => ReadCriterion(criterion, run, figures)).ToArray();
        return new InvestmentThesisStageEvidenceDto(
            run.RunId,
            run.RunType.ToString(),
            figures?.From,
            figures?.To,
            figures is not null,
            readings,
            readings.Count(static reading => reading.Reading == Tokens.ReadingMet),
            readings.Count(static reading => reading.Reading == Tokens.ReadingNotMet),
            readings.Count(static reading => reading.Reading == Tokens.ReadingUnavailable));
    }

    private static InvestmentThesisCriterionReadingDto ReadCriterion(
        InvestmentThesisCriterionDto criterion,
        StrategyRunEntry run,
        StrategyRunRetainedFigures? figures)
    {
        decimal? observed = null;
        string? detail = null;
        var isWalkForward = criterion.Measure is Tokens.MeasureOutOfSampleSharpe or Tokens.MeasureWalkForwardDegradation;
        if (isWalkForward)
        {
            if (run.WalkForwardEvidence is not { } walkForward)
            {
                detail = "No walk-forward evidence is recorded on this run.";
            }
            else
            {
                observed = ToDecimal(criterion.Measure == Tokens.MeasureOutOfSampleSharpe
                    ? walkForward.OutOfSampleSharpeRatio
                    : walkForward.DegradationRatio);
                detail = observed is null
                    ? "The recorded walk-forward figure is not a usable number."
                    : $"From walk-forward evidence over {walkForward.WindowCount} window(s).";
            }
        }
        else if (figures is null || run.Metrics?.Metrics is not { } metrics)
        {
            detail = run.EndedAt is null
                ? "The run has not retained a result yet."
                : "The run retained no result.";
        }
        else
        {
            switch (criterion.Measure)
            {
                case Tokens.MeasureTotalReturn:
                case Tokens.MeasureAnnualizedReturn:
                    // An imported summary reports a total return of 0 when its source carried none.
                    // Its annualized figure is either the source's own or derived from that total,
                    // so each measure is judged on its own figure: a zero may be a placeholder.
                    var figure = criterion.Measure == Tokens.MeasureTotalReturn ? figures.TotalReturn : metrics.AnnualizedReturn;
                    if (figure is null)
                        detail = "The run's return is withheld: its retained result describes a whole account or carries no reported return.";
                    else if (run.RunType == RunType.Backtest && run.HasSummaryOnlyResult && figure == 0m)
                        detail = "The result is an imported summary whose return of zero may be a placeholder.";
                    else
                        observed = figure;
                    break;
                case Tokens.MeasureMaxDrawdown:
                    observed = figures.MaxDrawdownFraction;
                    detail = observed is null ? "The result carries no measured drawdown for this run: it is an imported summary, or it describes a whole account." : null;
                    break;
                case Tokens.MeasureSharpeRatio:
                    // An imported summary reports 0 when its source carried no Sharpe ratio.
                    observed = run.HasSummaryOnlyResult && metrics.SharpeRatio == 0d ? null : ToDecimal(metrics.SharpeRatio);
                    detail = observed is null ? "The result does not carry a measured Sharpe ratio." : null;
                    break;
                case Tokens.MeasureFillCount:
                    observed = figures.FillCount;
                    detail = observed is null ? "The result does not retain a fill count." : null;
                    break;
                default:
                    detail = "This measure is not one this version of the application reads.";
                    break;
            }
        }

        var reading = observed is not { } value
            ? Tokens.ReadingUnavailable
            : (criterion.Comparator == Tokens.ComparatorAtMost ? value <= criterion.Threshold : value >= criterion.Threshold)
                ? Tokens.ReadingMet
                : Tokens.ReadingNotMet;
        return new InvestmentThesisCriterionReadingDto(
            criterion.Code, criterion.Measure, criterion.Comparator, criterion.Threshold,
            observed is null ? null : Math.Round(observed.Value, 6), reading, detail);
    }

    private static decimal? ToDecimal(double value) =>
        double.IsFinite(value) && Math.Abs(value) < 1e12 ? (decimal)value : null;

    private static string Fingerprint(
        InvestmentThesisRevisionDto current,
        IReadOnlyList<InvestmentThesisCandidateEvidenceDto> evidence,
        IReadOnlyList<InvestmentThesisCandidateDto> withdrawn)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"r{current.Revision}");
        // A withdrawn candidate is a trial that was made: linking and withdrawing one must not
        // bring an earlier conclusion back into force.
        foreach (var candidate in withdrawn.OrderBy(static item => item.CandidateId, StringComparer.Ordinal))
            text.Append(CultureInfo.InvariantCulture, $"|w:{candidate.CandidateId}");
        foreach (var candidate in evidence.OrderBy(static item => item.Candidate.CandidateId, StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture,
                $"|{candidate.Candidate.CandidateId}:{candidate.BacktestsOfVersion}:{candidate.BacktestsOfVersionMeetingResearchCriteria}");
            AppendStage(text, candidate.Research);
            AppendStage(text, candidate.Deployed);
        }

        return Hash(text.ToString())[..24];

        static void AppendStage(StringBuilder text, InvestmentThesisStageEvidenceDto? stage)
        {
            if (stage is null)
            {
                text.Append(";none");
                return;
            }

            text.Append(CultureInfo.InvariantCulture, $";{stage.RunId}");
            foreach (var reading in stage.Readings)
            {
                text.Append(CultureInfo.InvariantCulture,
                    $",{reading.Code}={reading.Observed?.ToString(CultureInfo.InvariantCulture) ?? "?"}/{reading.Reading}");
            }
        }
    }

    private static string Hash(string text) =>
        Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(text);

    private static InvestmentThesisCandidateDto NewCandidate(
        StrategyRunEntry run, string? label, string actor, DateTimeOffset now, int sequence, int revision) =>
        new($"cand-{sequence.ToString(CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..8]}", run.RunId, run.StrategyId, run.StrategyName, run.StrategyArtifactId, label, actor, now, revision);

    /// <summary>One past the highest sequence retained, so a damaged line never causes a number to be reused.</summary>
    private static int NextSequence(IReadOnlyList<StoredInvestmentThesisEvent> existing) =>
        existing.Count == 0 ? 1 : Math.Max(existing.Count, existing.Max(static stored => stored.Sequence)) + 1;

    private static bool IsOfVersion(StrategyRunEntry run, InvestmentThesisCandidateDto candidate) =>
        candidate.StrategyArtifactId is not null
            ? string.Equals(run.StrategyArtifactId, candidate.StrategyArtifactId, StringComparison.Ordinal)
            : run.RunId == candidate.RunId ||
              (run.StrategyArtifactId is null && string.Equals(run.ParentRunId, candidate.RunId, StringComparison.Ordinal));

    private static string? Relate(StrategyRunEntry run, InvestmentThesisCandidateDto candidate)
    {
        if (run.RunId == candidate.RunId ||
            (candidate.StrategyArtifactId is not null && candidate.StrategyArtifactId == run.StrategyArtifactId &&
             candidate.StrategyId == run.StrategyId))
        {
            return Tokens.RelationCandidateVersion;
        }

        if (candidate.StrategyArtifactId is null && run.StrategyArtifactId is null && run.ParentRunId == candidate.RunId)
            return Tokens.RelationCandidateDescendant;

        return run.StrategyId == candidate.StrategyId ? Tokens.RelationSameStrategyOtherVersion : null;
    }

    private static int RelationRank(string relation) => relation switch
    {
        Tokens.RelationCandidateVersion => 0,
        Tokens.RelationCandidateDescendant => 1,
        _ => 2
    };

    private static string RelationDetail(string relation) => relation switch
    {
        Tokens.RelationCandidateVersion =>
            "This run's strategy version is a candidate of the thesis. Its criteria are read on this version's runs.",
        Tokens.RelationCandidateDescendant =>
            "This run was started from a candidate's research backtest and retained no version of its own.",
        _ =>
            "Another version of this strategy is a candidate. This run's version has not been linked, so the thesis's " +
            "criteria are not read on it. Link its backtest to have it read as a candidate."
    };

    private static void AddUnreadableNote(List<string> notes, int unreadableLines)
    {
        if (unreadableLines > 0)
        {
            notes.Add($"{unreadableLines} stored thesis record(s) could not be read. A revision, a link, a withdrawal or a conclusion may be missing from what is shown.");
        }
    }

    private static InvestmentThesisRevisionDto? BuildRevision(
        int revisionNumber,
        string? title,
        string? rationale,
        string? expectedReturnSource,
        string? universe,
        string? horizon,
        string? benchmark,
        string? invalidatedBy,
        IReadOnlyList<InvestmentThesisCriterionRequest>? criteria,
        string actor,
        DateTimeOffset now,
        string? revisionReason,
        List<string> errors,
        string? expectedSign = null)
    {
        var before = errors.Count;
        var cleanTitle = Clean(title, MaxTitleLength, "The title", errors);
        if (cleanTitle is null && errors.Count == before)
            errors.Add("Give the thesis a title.");
        var beforeRationale = errors.Count;
        var cleanRationale = Clean(rationale, MaxRationaleLength, "The rationale", errors);
        if (cleanRationale is null && errors.Count == beforeRationale)
            errors.Add("State the economic rationale: why this should earn a return.");

        var cleanSource = Clean(expectedReturnSource, MaxFieldLength, "The expected source of return", errors);
        var cleanUniverse = Clean(universe, MaxFieldLength, "The universe", errors);
        var cleanHorizon = Clean(horizon, MaxFieldLength, "The horizon", errors);
        var cleanBenchmark = Clean(benchmark, MaxFieldLength, "The benchmark", errors);
        var cleanInvalidatedBy = Clean(invalidatedBy, MaxFieldLength, "What would count against the thesis", errors);
        var builtCriteria = BuildCriteria(criteria, errors);
        // The sign is optional; when given it must be one the thesis can be read against.
        var cleanSign = string.IsNullOrWhiteSpace(expectedSign) ? null : expectedSign.Trim().ToLowerInvariant();
        if (cleanSign is not null && !Tokens.ExpectedSigns.Contains(cleanSign, StringComparer.Ordinal))
            errors.Add($"The expected sign must be one of: {string.Join(", ", Tokens.ExpectedSigns)}.");
        if (errors.Count > before)
            return null;

        return new InvestmentThesisRevisionDto(
            revisionNumber, cleanTitle!, cleanRationale!, cleanSource, cleanUniverse, cleanHorizon, cleanBenchmark,
            cleanInvalidatedBy, builtCriteria, actor, now, revisionReason, cleanSign);
    }

    private static IReadOnlyList<InvestmentThesisCriterionDto> BuildCriteria(
        IReadOnlyList<InvestmentThesisCriterionRequest>? requested,
        List<string> errors)
    {
        if (requested is null || requested.Count == 0)
            return [];
        if (requested.Count > MaxCriteria)
        {
            errors.Add($"A thesis states at most {MaxCriteria} criteria.");
            return [];
        }

        var built = new List<InvestmentThesisCriterionDto>(requested.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < requested.Count; index++)
        {
            var item = requested[index];
            var position = index + 1;
            var measure = item?.Measure?.Trim();
            if (item is null || measure is null || !Tokens.Measures.Contains(measure, StringComparer.Ordinal))
            {
                errors.Add($"Criterion {position}: the measure must be one of: {string.Join(", ", Tokens.Measures)}.");
                continue;
            }

            var stage = string.IsNullOrWhiteSpace(item.Stage) ? Tokens.StageResearch : item.Stage.Trim();
            if (stage is not (Tokens.StageResearch or Tokens.StageDeployed))
            {
                errors.Add($"Criterion {position}: the stage must be {Tokens.StageResearch} or {Tokens.StageDeployed}.");
                continue;
            }

            if (stage == Tokens.StageDeployed && ResearchOnlyMeasures.Contains(measure))
            {
                errors.Add($"Criterion {position}: {measure} is read on a backtest only. A paper or live result does not carry a figure that can be relied on for it.");
                continue;
            }

            if (item.Threshold is not { } threshold)
            {
                errors.Add($"Criterion {position}: state the threshold.");
                continue;
            }

            var thresholdError = measure switch
            {
                Tokens.MeasureMaxDrawdown when threshold is < 0m or > 1m =>
                    "a drawdown limit is a fraction of the peak between 0 and 1 (0.15 is 15%).",
                Tokens.MeasureFillCount when threshold < 1m || threshold != decimal.Truncate(threshold) || threshold > 100_000_000m =>
                    "a fill count is a whole number of at least 1.",
                Tokens.MeasureTotalReturn or Tokens.MeasureAnnualizedReturn when threshold is <= -1m or > 100m =>
                    "a return is a fraction above -1 (0.10 is 10%).",
                Tokens.MeasureSharpeRatio or Tokens.MeasureOutOfSampleSharpe or Tokens.MeasureWalkForwardDegradation
                    when threshold is < -100m or > 100m =>
                    "the threshold is outside the range this measure can take.",
                _ => null
            };
            if (thresholdError is not null)
            {
                errors.Add($"Criterion {position}: {thresholdError}");
                continue;
            }

            if (!seen.Add($"{stage}|{measure}"))
            {
                errors.Add($"Criterion {position}: {measure} is already stated for the {stage} stage.");
                continue;
            }

            var noteErrors = errors.Count;
            var note = Clean(item.Note, MaxFieldLength, $"Criterion {position}: the note", errors);
            if (errors.Count > noteErrors)
                continue;

            built.Add(new InvestmentThesisCriterionDto(
                $"c{position}",
                measure,
                measure == Tokens.MeasureMaxDrawdown ? Tokens.ComparatorAtMost : Tokens.ComparatorAtLeast,
                threshold,
                stage,
                note));
        }

        return built;
    }

    /// <summary>Trims; null for blank. Over-long text is an error, never silently cut.</summary>
    private static string? Clean(string? value, int maxLength, string name, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            errors.Add($"{name} is longer than {maxLength} characters.");
            return null;
        }

        return trimmed;
    }

    private async Task<IReadOnlyList<StrategyRunEntry>> GetVisibleRunsAsync(string strategyId, StrategyRunReadScope scope, CancellationToken ct)
    {
        var runs = new List<StrategyRunEntry>();
        await foreach (var run in repository.GetRunsAsync(strategyId, ct).ConfigureAwait(false))
        {
            if (StrategyRunRepositoryVisibility.IsVisible(run, scope))
                runs.Add(run);
        }

        return runs;
    }

    /// <summary>
    /// Folds events into theses, reading only those recorded in the caller's tenant and company.
    /// A thesis exists once its first wording is retained; events before that are not applied.
    /// </summary>
    private static IReadOnlyList<ThesisState> Fold(IReadOnlyList<StoredInvestmentThesisEvent> events, StrategyRunReadScope scope)
    {
        var states = new Dictionary<string, ThesisState>(StringComparer.Ordinal);
        var order = new List<ThesisState>();
        foreach (var stored in events)
        {
            if (!string.Equals(stored.TenantId, scope.TenantId, StringComparison.Ordinal) ||
                !string.Equals(stored.CompanyId, scope.CompanyId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!states.TryGetValue(stored.ThesisId, out var state))
            {
                if (stored.Kind != Kinds.Stated || stored.Revision is null)
                    continue;
                state = new ThesisState(stored.ThesisId);
                states[stored.ThesisId] = state;
                order.Add(state);
            }

            state.EventCount++;
            state.LastChangedAt = stored.At;
            switch (stored.Kind)
            {
                case Kinds.Stated or Kinds.Revised when stored.Revision is not null:
                    state.Revisions.Add(stored.Revision);
                    break;
                case Kinds.CandidateLinked when stored.Candidate is not null:
                    state.Candidates.Add(stored.Candidate);
                    break;
                case Kinds.CandidateWithdrawn when stored.WithdrawnCandidateId is not null:
                    var index = state.Candidates.FindIndex(candidate =>
                        candidate.CandidateId == stored.WithdrawnCandidateId && candidate.WithdrawnAt is null);
                    if (index >= 0)
                    {
                        state.Candidates[index] = state.Candidates[index] with
                        {
                            WithdrawnBy = stored.Actor,
                            WithdrawnAt = stored.At,
                            WithdrawalReason = stored.Reason
                        };
                    }

                    break;
                case Kinds.Concluded when stored.Conclusion is not null:
                    state.Conclusions.Add(stored.Conclusion);
                    break;
                case Kinds.Retired when stored.Retirement is not null:
                    state.Retirements.Add(stored.Retirement);
                    break;
            }
        }

        return order;
    }

    private sealed class ThesisState(string thesisId)
    {
        public string ThesisId { get; } = thesisId;
        public List<InvestmentThesisRevisionDto> Revisions { get; } = [];
        public List<InvestmentThesisCandidateDto> Candidates { get; } = [];
        public List<InvestmentThesisConclusionDto> Conclusions { get; } = [];
        public List<StrategyRetirementDto> Retirements { get; } = [];
        public int EventCount { get; set; }
        public DateTimeOffset LastChangedAt { get; set; }
        public InvestmentThesisRevisionDto Current => Revisions[^1];
        public IReadOnlyList<InvestmentThesisCandidateDto> ActiveCandidates =>
            Candidates.Where(static candidate => candidate.WithdrawnAt is null).ToArray();
    }
}
