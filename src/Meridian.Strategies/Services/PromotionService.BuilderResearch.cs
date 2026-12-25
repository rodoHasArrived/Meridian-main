using System.Globalization;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Services;

/// <summary>What the promotion review says about a run that came from a Strategy Builder definition.</summary>
public sealed partial class PromotionService
{
    private const string UnlinkedTrialsNote =
        "Treat this count as a minimum: variants tried in Strategy Builder, or outside Meridian, are not counted.";

    private sealed record UncountedTrials(string Note, bool MoreThanOne);

    /// <summary>
    /// The variants Strategy Builder counted for the definition a run came from, or null when the run
    /// names no definition. A count that cannot be read is unknown and is treated as a search.
    /// </summary>
    private async Task<UncountedTrials?> DescribeUncountedTrialsAsync(StrategyRunEntry run, CancellationToken ct)
    {
        if (run.ParameterSet?.GetValueOrDefault(StrategyBuilderRunParameters.DefinitionId) is not { Length: > 0 } definitionId ||
            !StrategyRunRepositoryVisibility.TryGetRetainedScope(run, out var scope))
            return null;

        int? count = null;
        if (_builderTrials is not null)
        {
            try
            {
                count = await _builderTrials.CountAsync(scope.TenantId, scope.CompanyId, definitionId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _logger.LogWarning(ex, "The Strategy Builder variant count for run {RunId} could not be read.", run.RunId);
            }
        }

        return count is { } tried
            ? new UncountedTrials(string.Create(CultureInfo.InvariantCulture,
                $"Strategy Builder counted {tried} distinct {(tried == 1 ? "variant" : "variants")} for the definition this run came from. The Sharpe ratio is not adjusted for them here. Treat this count as a minimum: it leaves out variants tried under another saved definition, including one this was copied from, walk-forward training runs, and anything tried before the definition was saved or outside Meridian."),
                tried > 1)
            : new UncountedTrials(
                "How many variants Strategy Builder tried for the definition this run came from could not be read, so it is unknown.", true);
    }

    /// <summary>The refusal, with how widely the definition was searched when the run came from Strategy Builder.</summary>
    private async Task<PromotionEvaluationResult> DescribeRefusedRunAsync(StrategyRunEntry run, string reason, CancellationToken ct)
    {
        var refused = PromotionEvaluationResult.NotReady(run.RunId, reason);
        if (!run.IsResearchOnly)
            return refused;

        refused = refused with
        {
            StrategyId = run.StrategyId,
            StrategyName = run.StrategyName,
            SourceMode = run.RunType,
            BlockingReasons = [reason],
            ApprovalBlockers = [new(PromotionApprovalBlockerCodes.ResearchOnly, reason)]
        };
        return await DescribeUncountedTrialsAsync(run, ct).ConfigureAwait(false) is { } trials
            ? refused with
            {
                Disclosures = [PromotionDisclosure.Create(
                    PromotionDisclosureCodes.Selection, trials.MoreThanOne, "Variants tried in Strategy Builder", trials.Note)]
            }
            : refused;
    }
}
