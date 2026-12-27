using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Kinds = Meridian.Strategies.Interfaces.InvestmentThesisEventKinds;
using Tokens = Meridian.Contracts.Workstation.InvestmentThesisTokens;

namespace Meridian.Strategies.Services;

public sealed partial class InvestmentThesisService
{
    /// <summary>
    /// Records that a strategy version is finished: the thesis outcome, its last deployed run beside
    /// its research, and what was learned. Refused while a run of the version can still trade. A run
    /// that is not executing but was never closed is ended with it. It closes no position, cancels
    /// no order and revokes nothing. The version cannot be promoted afterwards.
    /// </summary>
    public async Task<InvestmentThesisResult> RetireAsync(
        string thesisId,
        RetireStrategyVersionRequest request,
        StrategyRunReadScope scope,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thesisId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var errors = new List<string>();
        var lessons = Clean(request.Lessons, MaxReasonLength, "What was learned", errors);
        if (lessons is null && errors.Count == 0)
            errors.Add("State what was learned.");
        var holdingsNote = Clean(request.HoldingsNote, MaxReasonLength, "The note on positions", errors);
        if (string.IsNullOrWhiteSpace(request.CandidateId))
            errors.Add("Name the candidate to retire.");
        if (string.IsNullOrWhiteSpace(request.ExpectedFingerprint))
            errors.Add("Name the fingerprint of the reading the retirement is based on.");
        if (errors.Count > 0)
            return InvestmentThesisResult.Invalid(errors);

        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        var states = Fold(load.Events, scope);
        var state = states.FirstOrDefault(candidate => candidate.ThesisId == thesisId);
        if (state is null)
            return InvestmentThesisResult.NotFound();

        // One of them could be an earlier retirement of this version, or a revision of its thesis.
        if (load.UnreadableLines > 0)
            return InvestmentThesisResult.Invalid($"{load.UnreadableLines} stored thesis record(s) could not be read, so it is not known whether this version was already retired.");

        var candidateId = request.CandidateId!.Trim();
        var thesis = await BuildAsync(state, scope, load.UnreadableLines, ct).ConfigureAwait(false);
        var evidence = thesis.Candidates.FirstOrDefault(item => item.Candidate.CandidateId == candidateId);
        if (evidence is null)
            return InvestmentThesisResult.Invalid("The candidate named is not an active candidate of this thesis.");
        if (evidence.Candidate.StrategyArtifactId is not { Length: > 0 } artifactId)
            return InvestmentThesisResult.Invalid("This candidate's backtest retained no strategy version, so there is no version to retire. Withdraw the candidate instead.");
        if (states.FirstOrDefault(other => other.Retirements.Any(retired => retired.StrategyArtifactId == artifactId)) is { } earlier)
            return InvestmentThesisResult.Conflict($"This strategy version was already retired under the thesis \"{earlier.Current.Title}\".");
        if (!string.Equals(thesis.EvidenceFingerprint, request.ExpectedFingerprint!.Trim(), StringComparison.Ordinal))
            return InvestmentThesisResult.Conflict("The thesis, its candidates or their figures changed since they were read. Read the thesis again before retiring the version.");
        if (thesis.Conclusion is not { } conclusion || thesis.ConclusionCurrency != Tokens.CurrencyCurrent)
            return InvestmentThesisResult.Invalid("Record a conclusion on the current figures first. The retirement keeps it as the thesis outcome.");

        var deployed = (await GetVisibleRunsAsync(evidence.Candidate.StrategyId, scope, ct).ConfigureAwait(false))
            .Where(run => run.RunType != RunType.Backtest && IsOfVersion(run, evidence.Candidate))
            .OrderByDescending(static run => run.StartedAt)
            .ToArray();
        IReadOnlyList<StrategyRetirementRunDto> runs = [];
        if (deployed.Length > 0)
        {
            if (retirementChecks is null)
                return InvestmentThesisResult.Invalid("This host cannot check the version's orders and positions, so it cannot retire it.");
            var found = await retirementChecks.ReadAsync(evidence.Candidate.StrategyId, deployed, ct).ConfigureAwait(false);
            var refusals = found.Blocking.ToList();
            if (!request.EndIdleRuns)
                refusals.AddRange(found.Idle.Select(static runId =>
                    $"Run {runId} is not running, but could start again. Confirm that it is ended for good."));
            if (holdingsNote is null)
                refusals.AddRange(found.Runs.Where(static run => run.Flat != true).Select(static run =>
                    $"{run.Holdings} Close the position, or state what became of it."));
            if (refusals.Count > 0)
                return InvestmentThesisResult.Invalid(refusals);

            var ended = found.Runs.ToArray();
            foreach (var runId in found.Idle)
            {
                if (await retirementChecks.EndIdleRunAsync(runId, actor, ct).ConfigureAwait(false) is not { } endedAt)
                    return InvestmentThesisResult.Conflict($"Run {runId} could not be ended, because a run is starting or this host is shutting down. Try again.");
                var index = Array.FindIndex(ended, run => run.RunId == runId);
                ended[index] = ended[index] with { EndedAt = endedAt };
            }

            runs = ended;
        }

        var comparison = evidence.Deployed is { } last
            ? await new StrategyRunResearchComparisonService(repository).GetAsync(last.RunId, evidence.Candidate.RunId, scope, ct).ConfigureAwait(false)
            : null;
        var now = _time.GetUtcNow();
        var retirement = new StrategyRetirementDto(
            $"retirement-{Guid.NewGuid():N}", candidateId, evidence.Candidate.StrategyId, evidence.Candidate.StrategyName,
            artifactId, evidence.Candidate.Label, thesis.Current.Revision, conclusion, lessons!, evidence.Research,
            evidence.Deployed, comparison, runs, runs.All(static run => run.Flat == true) ? null : holdingsNote, actor, now);

        InvestmentThesisResult? refusal = null;
        await store.AppendAsync(thesisId, existing =>
        {
            if (Fold(existing, scope).FirstOrDefault()?.EventCount != state.EventCount)
            {
                refusal = InvestmentThesisResult.Conflict("The thesis changed while the retirement was being recorded. Read it again.");
                return null;
            }

            return new StoredInvestmentThesisEvent(
                thesisId, NextSequence(existing), Kinds.Retired, scope.TenantId, scope.CompanyId, actor, now, Retirement: retirement);
        }, ct).ConfigureAwait(false);

        return refusal ?? InvestmentThesisResult.Ok((await GetAsync(thesisId, scope, CancellationToken.None).ConfigureAwait(false))!);
    }
}
