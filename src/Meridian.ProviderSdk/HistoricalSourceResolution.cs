using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.ProviderSdk.Declarative;

namespace Meridian.ProviderSdk;

/// <summary>
/// The purpose historical observations are acquired for. Licensing commonly differs by use, so a
/// source must be entitled for the use before it is ranked.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<HistoricalDataUse>))]
public enum HistoricalDataUse
{
    /// <summary>Internal research and analysis.</summary>
    Research,

    /// <summary>Internal backtesting and strategy validation.</summary>
    Backtest,

    /// <summary>Display to internal operators.</summary>
    Display,

    /// <summary>Redistribution outside the organization, including client and investor reports.</summary>
    Redistribution,

    /// <summary>
    /// Input to a valuation. Entitlement only permits the use; observations never become approved
    /// accounting valuations or ledger entries by themselves.
    /// </summary>
    Valuation
}

/// <summary>What a consumer needs from historical daily bars, evaluated before any source is ranked.</summary>
/// <param name="Symbol">Canonical Meridian symbol.</param>
/// <param name="From">First session, when bounded.</param>
/// <param name="To">Last session, when bounded.</param>
/// <param name="PriceBasis">
/// Required price basis. Null accepts any declared basis; <see cref="HistoricalPriceBasis.Unknown"/>
/// is not a requirement and is refused.
/// </param>
/// <param name="Currency">Required ISO 4217 currency, when the consumer needs one.</param>
/// <param name="Use">Intended use of the observations.</param>
/// <param name="Market">Required market coverage, for example <c>US</c>.</param>
/// <param name="PinnedSources">
/// When set, only these sources may serve the request (historical reproducibility). Pinning never
/// overrides any other constraint.
/// </param>
/// <param name="Completeness">
/// How complete an acquisition must be. Null applies the use's default: research and display allow
/// explicitly partial acquisitions; backtest, valuation and redistribution require complete ones.
/// Valuation and redistribution can never allow partial acquisitions.
/// </param>
public sealed record HistoricalSourceRequirement(
    string Symbol,
    DateOnly? From,
    DateOnly? To,
    HistoricalPriceBasis? PriceBasis,
    string? Currency,
    HistoricalDataUse Use = HistoricalDataUse.Research,
    string? Market = null,
    IReadOnlyList<string>? PinnedSources = null,
    HistoricalCompletenessRequirement? Completeness = null)
{
    /// <summary>The completeness requirement in force: the stated one, or the use's default.</summary>
    public HistoricalCompletenessRequirement EffectiveCompleteness => Completeness ?? HistoricalAcquisitionAdmission.DefaultFor(Use);
}

/// <summary>
/// A persisted, symbol-independent source requirement for backfill requests, jobs and schedules.
/// Values are names so the policy round-trips through JSON job and schedule files unchanged.
/// </summary>
public sealed record HistoricalSourcePolicy
{
    /// <summary><c>raw</c>, <c>splitAdjusted</c>, <c>dividendAdjusted</c> or <c>fullyAdjusted</c>; null accepts any declared basis.</summary>
    public string? PriceBasis { get; init; }

    /// <summary>Required ISO 4217 currency, when any.</summary>
    public string? Currency { get; init; }

    /// <summary><c>research</c> (default), <c>backtest</c>, <c>display</c>, <c>redistribution</c> or <c>valuation</c>.</summary>
    public string? Use { get; init; }

    /// <summary>Required market coverage, when any.</summary>
    public string? Market { get; init; }

    /// <summary>When set, only these sources may serve, in this order.</summary>
    public IReadOnlyList<string>? PinnedSources { get; init; }

    /// <summary>
    /// <c>allowPartial</c>, <c>complete</c> or <c>attested</c>; null applies the use's default
    /// (research and display allow partial acquisitions, every other use requires complete ones).
    /// </summary>
    public string? Completeness { get; init; }

    /// <summary>Every problem with the policy's values; empty when valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (!string.IsNullOrWhiteSpace(PriceBasis) && DeclarativeConnectorDocument.ParsePriceBasis(PriceBasis) is null)
            problems.Add("priceBasis must be raw, splitAdjusted, dividendAdjusted or fullyAdjusted.");
        if (!string.IsNullOrWhiteSpace(Currency) && !(Currency.Trim().Length == 3 && Currency.Trim().All(char.IsAsciiLetter)))
            problems.Add("currency must be an ISO 4217 code.");
        else if (!ProviderCurrencyCodes.TryNormalize(Currency, out _, out var refusal))
            problems.Add(refusal!);
        if (!string.IsNullOrWhiteSpace(Use) && (char.IsAsciiDigit(Use.Trim()[0]) || HistoricalSourceResolver.ParseUse(Use) is null))
            problems.Add("use must be research, backtest, display, redistribution or valuation.");
        HistoricalSourcePins.Parse(PinnedSources, out var pinError);
        if (pinError is not null)
            problems.Add(pinError);
        if (!string.IsNullOrWhiteSpace(Completeness))
        {
            var completeness = HistoricalAcquisitionAdmission.Parse(Completeness);
            if (completeness is null)
                problems.Add("completeness must be allowPartial, complete or attested.");
            else if (!string.IsNullOrWhiteSpace(Use) && HistoricalSourceResolver.ParseUse(Use) is { } use &&
                     completeness < HistoricalAcquisitionAdmission.MinimumFor(use))
                problems.Add($"{use.ToString().ToLowerInvariant()} use cannot allow partial acquisitions.");
        }

        return problems;
    }

    /// <summary>The requirement for one symbol and range. Throws when the policy is invalid.</summary>
    public HistoricalSourceRequirement ToRequirement(string symbol, DateOnly? from, DateOnly? to)
    {
        var problems = Validate();
        if (problems.Count > 0)
            throw new ArgumentException(string.Join(" ", problems));
        return new(symbol, from, to,
            string.IsNullOrWhiteSpace(PriceBasis) ? null : DeclarativeConnectorDocument.ParsePriceBasis(PriceBasis),
            ProviderCurrencyCodes.Canonicalize(Currency),
            string.IsNullOrWhiteSpace(Use) ? HistoricalDataUse.Research : HistoricalSourceResolver.ParseUse(Use)!.Value,
            string.IsNullOrWhiteSpace(Market) ? null : Market.Trim(),
            PinnedSources is { Count: > 0 } ? PinnedSources.Select(static p => p.Trim()).ToArray() : null,
            string.IsNullOrWhiteSpace(Completeness) ? null : HistoricalAcquisitionAdmission.Parse(Completeness));
    }

    /// <summary>Whether any source requires a specific instance revision.</summary>
    public bool HasRevisionPins() => PinnedSources?.Any(static pin => pin?.Contains('@') == true) == true;

    /// <summary>Short stable label, for example <c>basis=raw;currency=USD;use=research</c>.</summary>
    public string Describe()
        => string.Join(';', new[]
        {
            $"basis={(string.IsNullOrWhiteSpace(PriceBasis) ? "any" : PriceBasis.Trim())}",
            $"currency={ProviderCurrencyCodes.Canonicalize(Currency) ?? "any"}",
            $"use={(string.IsNullOrWhiteSpace(Use) ? "research" : Use.Trim().ToLowerInvariant())}",
            string.IsNullOrWhiteSpace(Market) ? null : $"market={Market.Trim()}",
            PinnedSources is { Count: > 0 } ? $"pinned={string.Join(',', PinnedSources)}" : null,
            // Only an explicit requirement is named, so feeds written before it existed keep their label.
            string.IsNullOrWhiteSpace(Completeness) ? null
                : $"completeness={HistoricalAcquisitionAdmission.Name(HistoricalAcquisitionAdmission.Parse(Completeness) ?? HistoricalCompletenessRequirement.RequireComplete)}",
        }.Where(static p => p is not null));
}

/// <summary>What is known about one source without contacting it.</summary>
/// <param name="SourceId">Provider or provider-instance identity (the <c>Source</c> of its bars).</param>
/// <param name="Kind"><c>native</c> (compiled adapter) or <c>declarative</c> (configured instance).</param>
/// <param name="State">
/// <c>active</c> (can serve), <c>disabled</c>, <c>rejected</c> (configuration invalid) or
/// <c>inactive</c> (registered but not activated, for example a missing secret).
/// </param>
/// <param name="Priority">Fallback order; lower is preferred.</param>
/// <param name="DeclaredPriceBasis">Price basis the source declares for its bars, when declared.</param>
/// <param name="DeclaredCurrency">Currency the source declares for its prices, when declared.</param>
/// <param name="Markets">Markets the source declares; empty when undeclared.</param>
/// <param name="PermittedUses">Uses the operator has entitled the source for; null when undeclared.</param>
/// <param name="InstrumentMap">Instrument identity map for the source; null when the source maps symbols itself.</param>
/// <param name="StateDetail">Why the source is not active, safe to show an operator.</param>
/// <param name="Health">
/// Health observed from the source's retained acquisition evidence: <c>healthy</c>,
/// <c>degraded</c>, <c>failing</c> or <c>no-evidence</c>; null when the host has no evidence for it.
/// Health orders eligible sources; it never makes an incompatible source eligible and never
/// excludes a compatible one.
/// </param>
/// <param name="HealthDetail">The most severe health signal, safe to show an operator.</param>
public sealed record HistoricalSourceCandidate(
    string SourceId,
    string Kind,
    string State,
    int Priority,
    HistoricalPriceBasis? DeclaredPriceBasis,
    string? DeclaredCurrency,
    IReadOnlyList<string> Markets,
    IReadOnlyCollection<HistoricalDataUse>? PermittedUses,
    DeclarativeInstrumentMap? InstrumentMap = null,
    string? StateDetail = null,
    string? Health = null,
    string? HealthDetail = null)
{
    /// <summary>Revision of the concrete instance, when available before dispatch.</summary>
    public string? InstanceRevision { get; init; }

    /// <summary>
    /// This candidate with health taken from an assessment of its retained receipts. An assessment
    /// for another source is ignored.
    /// </summary>
    public HistoricalSourceCandidate WithHealth(DeclarativeInstanceHealthAssessment? assessment)
    {
        if (assessment is null || !string.Equals(assessment.InstanceId, SourceId, StringComparison.OrdinalIgnoreCase))
            return this;
        var signal = assessment.Signals.Count > 0 ? assessment.Signals[0] : null;
        return this with
        {
            Health = assessment.Status,
            HealthDetail = signal is null ? null : $"{signal.Code}: {signal.Detail}"
        };
    }
}

/// <summary>One reason a source is, or is not, eligible.</summary>
/// <param name="Code">Stable machine-readable code.</param>
/// <param name="Detail">Explanation safe to show an operator.</param>
/// <param name="Blocking">Whether the finding excludes the source.</param>
public sealed record HistoricalSourceFinding(string Code, string Detail, bool Blocking);

/// <summary>How one source was judged for a requirement.</summary>
/// <param name="SourceId">Source identity.</param>
/// <param name="Kind">native or declarative.</param>
/// <param name="Eligible">Whether every mandatory constraint holds.</param>
/// <param name="Rank">1-based order among eligible sources; null when excluded.</param>
/// <param name="Instrument">Instrument resolution, when the source declares a map.</param>
/// <param name="Findings">Every constraint outcome worth explaining, blocking ones first.</param>
public sealed record HistoricalSourceEvaluation(
    string SourceId,
    string Kind,
    bool Eligible,
    int? Rank,
    DeclarativeInstrumentResolution? Instrument,
    IReadOnlyList<HistoricalSourceFinding> Findings)
{
    /// <summary>Configuration observed during resolution. Use sourceId@instanceRevision to require it on acquisition.</summary>
    public string? InstanceRevision { get; init; }
}

/// <summary>The explainable outcome of resolving a requirement against every known source.</summary>
/// <param name="Requirement">The requirement as evaluated.</param>
/// <param name="Status"><c>resolved</c> when at least one source is eligible, otherwise <c>unavailable</c>.</param>
/// <param name="EligibleInOrder">Eligible sources in the order they will be tried.</param>
/// <param name="Evaluations">Every source considered, eligible ones first in rank order.</param>
public sealed record HistoricalSourceDecision(
    HistoricalSourceRequirement Requirement,
    string Status,
    IReadOnlyList<string> EligibleInOrder,
    IReadOnlyList<HistoricalSourceEvaluation> Evaluations)
{
    /// <summary>Whether any source may serve the requirement.</summary>
    public bool IsResolved => EligibleInOrder.Count > 0;
}

/// <summary>
/// Capability-based source resolution for historical daily bars. Mandatory financial, licensing
/// and identity constraints are evaluated first; only sources that satisfy all of them are ranked,
/// so a preferred or high-priority source can never override an incompatible price basis, another
/// currency, an unentitled use or an unresolved instrument. The decision records why each source
/// was selected or excluded. Nothing here contacts a provider.
/// </summary>
/// <remarks>
/// Ranking among eligible sources: pinned order (when pinned), then observed health
/// (healthy or unassessed, then <c>degraded</c>, then <c>failing</c>), then priority. Health only
/// reorders: a failing source stays eligible and is tried last, so it can recover through a later
/// acquisition and a request is never refused only because of past failures. Pinned order is
/// never changed by health, because pinning exists to reproduce a result from named sources.
/// </remarks>
public static class HistoricalSourceResolver
{
    /// <summary>Uses permitted when a source declares no entitlements: internal use only.</summary>
    public static IReadOnlyCollection<HistoricalDataUse> InternalUses { get; } =
        [HistoricalDataUse.Research, HistoricalDataUse.Backtest, HistoricalDataUse.Display];

    /// <summary>Evaluates every candidate against the requirement and ranks the eligible ones.</summary>
    public static HistoricalSourceDecision Resolve(
        HistoricalSourceRequirement requirement,
        IEnumerable<HistoricalSourceCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentException.ThrowIfNullOrWhiteSpace(requirement.Symbol);
        if (requirement.PriceBasis == HistoricalPriceBasis.Unknown)
            throw new ArgumentException("An unknown price basis cannot be required; omit it to accept any declared basis.", nameof(requirement));
        if (requirement.From is { } from && requirement.To is { } to && from > to)
            throw new ArgumentException("From must not be after To.", nameof(requirement));
        if (requirement.EffectiveCompleteness < HistoricalAcquisitionAdmission.MinimumFor(requirement.Use))
            throw new ArgumentException($"{requirement.Use} use cannot allow partial acquisitions.", nameof(requirement));

        var pinned = HistoricalSourcePins.Parse(requirement.PinnedSources, out var pinError);
        if (pinError is not null)
            throw new ArgumentException(pinError, nameof(requirement));

        var evaluations = new List<(HistoricalSourceCandidate Candidate, HistoricalSourceEvaluation Evaluation)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (candidate is null || !seen.Add(candidate.SourceId))
                continue;
            evaluations.Add((candidate, Evaluate(requirement, candidate, pinned)));
        }

        var eligible = evaluations
            .Where(static e => e.Evaluation.Eligible)
            .OrderBy(e => pinned?.Rank(e.Candidate.SourceId) ?? 0)
            .ThenBy(static e => HealthTier(e.Candidate.Health))
            .ThenBy(static e => e.Candidate.Priority)
            .ThenBy(static e => e.Candidate.SourceId, StringComparer.Ordinal)
            .Select(static (e, i) => e.Evaluation with { Rank = i + 1 })
            .ToList();
        var excluded = evaluations
            .Where(static e => !e.Evaluation.Eligible)
            .OrderBy(static e => e.Candidate.Priority)
            .ThenBy(static e => e.Candidate.SourceId, StringComparer.Ordinal)
            .Select(static e => e.Evaluation);

        return new(requirement, eligible.Count > 0 ? "resolved" : "unavailable",
            eligible.Select(static e => e.SourceId).ToArray(), eligible.Concat(excluded).ToArray());
    }

    private static HistoricalSourceEvaluation Evaluate(
        HistoricalSourceRequirement requirement,
        HistoricalSourceCandidate candidate,
        HistoricalSourcePins? pinned)
    {
        var findings = new List<HistoricalSourceFinding>();
        void Block(string code, string detail) => findings.Add(new(code, detail, true));
        void Note(string code, string detail) => findings.Add(new(code, detail, false));

        if (!string.Equals(candidate.State, "active", StringComparison.OrdinalIgnoreCase))
            Block($"source-{candidate.State.ToLowerInvariant()}",
                candidate.StateDetail ?? $"The source is {candidate.State.ToLowerInvariant()} and cannot serve new requests.");

        if (pinned?.Check(candidate) is { } finding)
            findings.Add(finding);

        var uses = candidate.PermittedUses ?? InternalUses;
        if (!uses.Contains(requirement.Use))
        {
            Block("use-not-entitled", candidate.PermittedUses is null
                ? $"No entitlements are declared for this source; only internal use (research, backtest, display) is assumed, not {Name(requirement.Use)}."
                : $"The source is entitled for {string.Join(", ", candidate.PermittedUses.Select(Name))}, not {Name(requirement.Use)}.");
        }
        else if (candidate.PermittedUses is null)
        {
            Note("entitlement-undeclared", "No entitlements are declared; internal use is assumed.");
        }

        if (requirement.PriceBasis is { } basis)
        {
            if (candidate.DeclaredPriceBasis is not { } declared || declared == HistoricalPriceBasis.Unknown)
                Block("price-basis-undeclared", $"The request requires {basis} prices and the source does not declare its basis before acquisition.");
            else if (declared != basis)
                Block("price-basis-mismatch", $"The source supplies {declared} prices; {basis} was required. Bases are never substituted.");
        }

        if (ProviderCurrencyCodes.Canonicalize(requirement.Currency) is { } required)
        {
            if (candidate.DeclaredCurrency is null)
                Block("currency-undeclared", $"The request requires {required} and the source does not declare its currency.");
            else if (!string.Equals(ProviderCurrencyCodes.Canonicalize(candidate.DeclaredCurrency), required, StringComparison.Ordinal))
                Block("currency-mismatch", $"The source prices in {candidate.DeclaredCurrency}; {required} was required. Prices are never converted here.");
        }

        if (!string.IsNullOrWhiteSpace(requirement.Market) && candidate.Markets.Count > 0 &&
            !candidate.Markets.Contains(requirement.Market.Trim(), StringComparer.OrdinalIgnoreCase))
            Block("market-not-covered", $"The source covers {string.Join(", ", candidate.Markets)}, not {requirement.Market.Trim()}.");

        DeclarativeInstrumentResolution? instrument = null;
        if (candidate.InstrumentMap is not null)
        {
            instrument = candidate.InstrumentMap.Resolve(requirement.Symbol, requirement.From, requirement.To);
            switch (instrument.Status)
            {
                case "unresolved":
                    Block("instrument-unresolved", $"The source has no identifier for {instrument.CanonicalSymbol} on the requested sessions.");
                    break;
                case "partially-mapped":
                    Note("instrument-partially-mapped",
                        $"The source has no identifier for {instrument.CanonicalSymbol} on {instrument.Unresolved.Count} requested range(s); those sessions will be reported unresolved.");
                    break;
                case "pass-through":
                    Note("instrument-pass-through", "No mapping is declared; the canonical symbol is presented unchanged.");
                    break;
            }
        }

        switch (candidate.Health?.Trim().ToLowerInvariant())
        {
            case "failing":
                Note(pinned is null ? "source-failing" : "source-failing-pinned", pinned is null
                    ? $"Recent acquisitions from this source admitted nothing; it is tried after healthier eligible sources.{Detail(candidate)}"
                    : $"Recent acquisitions from this source admitted nothing; it keeps its pinned position.{Detail(candidate)}");
                break;
            case "degraded":
                Note("source-degraded", $"Recent acquisitions from this source raised health signals; it is tried after healthy eligible sources.{Detail(candidate)}");
                break;
        }

        var ordered = findings.OrderByDescending(static f => f.Blocking).ToArray();
        return new(candidate.SourceId, candidate.Kind, !ordered.Any(static f => f.Blocking), null, instrument, ordered)
        { InstanceRevision = candidate.InstanceRevision };
    }

    /// <summary>0 for healthy or unassessed sources, 1 for degraded, 2 for failing.</summary>
    public static int HealthTier(string? health)
        => health?.Trim().ToLowerInvariant() switch
        {
            "failing" => 2,
            "degraded" => 1,
            _ => 0
        };

    private static string Detail(HistoricalSourceCandidate candidate)
        => string.IsNullOrWhiteSpace(candidate.HealthDetail) ? string.Empty : $" ({candidate.HealthDetail})";

    /// <summary>Parses a use name (case-insensitive); null when unknown.</summary>
    public static HistoricalDataUse? ParseUse(string? value)
        => Enum.TryParse<HistoricalDataUse>(value?.Trim(), ignoreCase: true, out var use) && Enum.IsDefined(use)
            && string.Equals(use.ToString(), value?.Trim(), StringComparison.OrdinalIgnoreCase) ? use : null;

    private static string Name(HistoricalDataUse use) => use.ToString().ToLowerInvariant();
}
