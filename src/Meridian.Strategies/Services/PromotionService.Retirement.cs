using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Services;

public sealed partial class PromotionService
{
    private readonly IInvestmentThesisStore? _theses;

    /// <summary>Why the version the run used cannot be promoted, or null when it can.</summary>
    private async Task<string?> CheckSourceVersionAsync(StrategyRunEntry run, CancellationToken ct) =>
        await CheckRevisionProvenanceAsync(run, ct).ConfigureAwait(false)
        ?? await CheckRetirementAsync(run, ct).ConfigureAwait(false);

    /// <summary>
    /// A retired version is not promoted again. A record that cannot be read blocks only the version
    /// it names: one damaged line must not stop every promotion.
    /// </summary>
    private async Task<string?> CheckRetirementAsync(StrategyRunEntry run, CancellationToken ct)
    {
        if (_theses is null || run.StrategyArtifactId is not { Length: > 0 } artifactId)
            return null;

        InvestmentThesisLoad load;
        try
        {
            load = await _theses.LoadAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "The retirement records could not be read for run {RunId}.", run.RunId);
            return "The retirement records could not be read, so it is not known whether this strategy version was retired.";
        }

        // A run without a retained scope is held to every retirement of its version.
        var scoped = StrategyRunRepositoryVisibility.TryGetRetainedScope(run, out var scope);
        var retired = load.Events.FirstOrDefault(stored =>
            stored.Retirement is { } retirement &&
            string.Equals(retirement.StrategyArtifactId, artifactId, StringComparison.Ordinal) &&
            (!scoped || string.Equals(stored.TenantId, scope.TenantId, StringComparison.Ordinal) &&
                string.Equals(stored.CompanyId, scope.CompanyId, StringComparison.Ordinal)));
        if (retired is not null)
            return $"This strategy version was retired on {retired.At.UtcDateTime:yyyy-MM-dd} and cannot be promoted. Promote a new version instead.";
        return load.UnreadableText.Any(line => line.Contains(artifactId, StringComparison.Ordinal))
            ? "A stored thesis record that names this strategy version could not be read, so it is not known whether the version was retired."
            : null;
    }
}
