using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>One source tried while serving a requirement.</summary>
/// <param name="SourceId">Source asked.</param>
/// <param name="Outcome">
/// <c>served</c>, <c>empty</c> (answered with no bars), <c>failed</c> (error, throttle, timeout or
/// refused response) or <c>refused-observations</c> (bars returned that contradict the requirement).
/// </param>
/// <param name="Detail">Explanation safe to show an operator.</param>
/// <param name="BarsReturned">Bars the source returned, admitted or not.</param>
public sealed record HistoricalSourceAttempt(string SourceId, string Outcome, string? Detail, int BarsReturned);

/// <summary>Bars served for a requirement, with the decision and every attempt that explains them.</summary>
/// <param name="Decision">Which sources were eligible and why others were excluded.</param>
/// <param name="Status">
/// <c>served</c>; <c>empty</c> when every eligible source answered with no bars; <c>unavailable</c>
/// when no source was eligible or every eligible source failed.
/// </param>
/// <param name="ServedBy">The single source the bars came from. Sources are never mixed in one answer.</param>
/// <param name="Bars">Admitted bars, ordered by session.</param>
/// <param name="Attempts">Sources tried, in order.</param>
public sealed record HistoricalSourceReadResult(
    HistoricalSourceDecision Decision,
    string Status,
    string? ServedBy,
    IReadOnlyList<HistoricalBar> Bars,
    IReadOnlyList<HistoricalSourceAttempt> Attempts);

/// <summary>
/// Serves daily bars for a <see cref="HistoricalSourceRequirement"/> from registered providers —
/// native adapters and declarative instances alike — through <see cref="HistoricalSourceResolver"/>:
/// only sources that satisfy every mandatory constraint are tried, in rank order, and failover never
/// leaves that eligible set. Returned bars are checked again against the requirement, so a source
/// that answers with another instrument or price basis is refused rather than substituted.
/// </summary>
/// <remarks>
/// Bars are taken from one source per request; observations from different sources are never
/// merged into one answer here. Each provider keeps its own rate limits, concurrency gates and
/// evidence. Results are acquisition observations, never accounting records.
/// </remarks>
public sealed class ResolvedHistoricalSourceReader
{
    private readonly Dictionary<string, IHistoricalDataProvider> _providers;
    private readonly Dictionary<string, HistoricalSourceCandidate> _candidates;
    private readonly ILogger _log;

    /// <param name="providers">Providers that can be asked. Duplicate names keep the first.</param>
    /// <param name="declared">
    /// Candidates with declared semantics and entitlements, for example from
    /// <see cref="DeclarativeConnectorRuntime.DescribeCandidates"/>. They replace the description
    /// inferred for a provider with the same name, and may name sources that cannot currently be
    /// asked (disabled, rejected or inactive) so the decision explains their exclusion.
    /// </param>
    /// <param name="log">Logger.</param>
    public ResolvedHistoricalSourceReader(
        IEnumerable<IHistoricalDataProvider> providers,
        IEnumerable<HistoricalSourceCandidate>? declared = null,
        ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _log = log ?? Log.ForContext<ResolvedHistoricalSourceReader>();
        _providers = new(StringComparer.OrdinalIgnoreCase);
        _candidates = new(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            if (provider is null || !_providers.TryAdd(provider.Name, provider))
                continue;
            _candidates[provider.Name] = Describe(provider);
        }

        foreach (var candidate in declared ?? [])
        {
            if (candidate is null)
                continue;
            // A declared source with no provider to ask can only be explained, never served.
            _candidates[candidate.SourceId] = _providers.ContainsKey(candidate.SourceId) || candidate.State != "active"
                ? candidate
                : candidate with { State = "inactive", StateDetail = "The source is not activated in this host." };
        }
    }

    /// <summary>Every source this reader knows about, as resolution sees it.</summary>
    public IReadOnlyCollection<HistoricalSourceCandidate> Candidates => _candidates.Values;

    /// <summary>Describes a provider from what it states about itself; native adapters declare no basis or entitlements up front.</summary>
    public static HistoricalSourceCandidate Describe(IHistoricalDataProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider is DeclarativeHistoricalDataProvider declarative)
        {
            return new(declarative.Name, "declarative", "active", declarative.Priority, declarative.Provenance.PriceBasis,
                declarative.Provenance.Currency, declarative.Capabilities.SupportedMarkets, null, declarative.Instruments);
        }

        return new(provider.Name, "native", "active", provider.Priority, null, null,
            provider.Capabilities?.SupportedMarkets ?? [], null);
    }

    /// <summary>Resolves the requirement without contacting any provider.</summary>
    public HistoricalSourceDecision Resolve(HistoricalSourceRequirement requirement)
        => HistoricalSourceResolver.Resolve(requirement, _candidates.Values);

    /// <summary>Resolves the requirement and asks eligible sources in order until one serves it.</summary>
    public async Task<HistoricalSourceReadResult> ReadAsync(HistoricalSourceRequirement requirement, CancellationToken ct = default)
    {
        var decision = Resolve(requirement);
        var attempts = new List<HistoricalSourceAttempt>();
        if (!decision.IsResolved)
            return new(decision, "unavailable", null, [], attempts);

        foreach (var sourceId in decision.EligibleInOrder)
        {
            ct.ThrowIfCancellationRequested();
            var provider = _providers[sourceId];
            IReadOnlyList<HistoricalBar> bars;
            try
            {
                bars = await provider.GetDailyBarsAsync(requirement.Symbol.Trim(), requirement.From, requirement.To, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warning("Historical source {Source} could not serve {Symbol}: {Reason}", sourceId, requirement.Symbol, ex.GetType().Name);
                attempts.Add(new(sourceId, "failed", $"{ex.GetType().Name}: {ex.Message}", 0));
                continue;
            }

            var refusal = Contradiction(requirement, bars);
            if (refusal is not null)
            {
                _log.Warning("Historical source {Source} returned observations that contradict the requirement for {Symbol}: {Reason}",
                    sourceId, requirement.Symbol, refusal);
                attempts.Add(new(sourceId, "refused-observations", refusal, bars.Count));
                continue;
            }

            if (bars.Count == 0)
            {
                attempts.Add(new(sourceId, "empty", "The source answered with no bars for the requested sessions.", 0));
                continue;
            }

            attempts.Add(new(sourceId, "served", null, bars.Count));
            return new(decision, "served", sourceId, bars.OrderBy(static b => b.SessionDate).ToArray(), attempts);
        }

        var status = attempts.Count > 0 && attempts.All(static a => a.Outcome == "empty") ? "empty" : "unavailable";
        return new(decision, status, null, [], attempts);
    }

    private static string? Contradiction(HistoricalSourceRequirement requirement, IReadOnlyList<HistoricalBar> bars)
    {
        var symbol = requirement.Symbol.Trim();
        foreach (var bar in bars)
        {
            if (!string.Equals(bar.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                return $"A bar is for '{bar.Symbol}', not the requested '{symbol}'.";
            if (requirement.PriceBasis is { } basis && bar.PriceBasis != basis)
                return $"A bar for {bar.SessionDate:yyyy-MM-dd} has {bar.PriceBasis} prices; {basis} was required.";
            if (requirement.From is { } from && bar.SessionDate < from || requirement.To is { } to && bar.SessionDate > to)
                return $"A bar for {bar.SessionDate:yyyy-MM-dd} lies outside the requested sessions.";
        }

        return null;
    }
}
