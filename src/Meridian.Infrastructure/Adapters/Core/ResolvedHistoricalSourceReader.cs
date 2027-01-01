using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.Execution.Logging;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>One source tried while serving a requirement.</summary>
/// <param name="SourceId">Source asked.</param>
/// <param name="Outcome">
/// <c>served</c>, <c>partial</c> (served, explicitly partial, under a requirement that allows it),
/// <c>incomplete</c> (refused: the acquisition does not satisfy the completeness requirement),
/// <c>empty</c> (answered with no bars), <c>failed</c> (error, throttle, timeout or refused
/// response) or <c>refused-observations</c> (bars returned that contradict the requirement).
/// </param>
/// <param name="Detail">Explanation safe to show an operator.</param>
/// <param name="BarsReturned">Bars the source returned, admitted or not.</param>
/// <param name="AcquisitionStatus">
/// What the acquisition itself was: <c>complete</c>, <c>partial</c>, <c>empty</c>,
/// <c>unattested</c> (no completeness guarantee), <c>unavailable</c>, <c>invalid</c> (response
/// refused), <c>rate-limited</c> or <c>evidence-retention-failed</c>; null when not acquired.
/// </param>
/// <param name="Acquisition">Evidence of exactly this acquisition, when the source answered.</param>
public sealed record HistoricalSourceAttempt(
    string SourceId,
    string Outcome,
    string? Detail,
    int BarsReturned,
    string? AcquisitionStatus = null,
    HistoricalAcquisitionAttestation? Acquisition = null)
{
    public HistoricalSessionCoverage? Coverage { get; init; }
    public bool Contacted { get; init; } = true;
}

/// <summary>Requested sessions compared with the sessions observed. Not an acquisition verdict.</summary>
/// <param name="ExpectedSessions">Sessions the consumer's calendar expects in the window.</param>
/// <param name="ObservedSessions">Expected sessions with an admitted observation.</param>
/// <param name="MissingSessions">
/// Expected sessions without an observation. A missing session may be legitimate (no trade, a
/// provider-specific closure); it is reported, never treated as an acquisition defect by itself.
/// </param>
public sealed record HistoricalSessionCoverage(int ExpectedSessions, int ObservedSessions, IReadOnlyList<DateOnly> MissingSessions)
{
    /// <summary>Observed share of expected sessions, or null when no session was expected.</summary>
    public double? Ratio => ExpectedSessions == 0 ? null : ObservedSessions / (double)ExpectedSessions;

    /// <summary>Coverage of <paramref name="bars"/> against <paramref name="expected"/>.</summary>
    public static HistoricalSessionCoverage Of(IReadOnlyCollection<DateOnly> expected, IEnumerable<HistoricalBar> bars)
    {
        var observed = bars.Where(static b => b.AggregateWindow is not { IsPartial: true })
            .Select(static b => b.SessionDate).ToHashSet();
        var missing = expected.Distinct().Where(d => !observed.Contains(d)).Order().ToArray();
        var expectedCount = expected.Distinct().Count();
        return new(expectedCount, expectedCount - missing.Length, missing);
    }
}

/// <summary>Bars served for a requirement, with the decision and every attempt that explains them.</summary>
/// <param name="Decision">Which sources were eligible and why others were excluded.</param>
/// <param name="Status">
/// <c>served</c>; <c>partial</c> when the bars are an explicitly partial acquisition served under a
/// requirement that allows it; <c>empty</c> when every eligible source answered with no bars;
/// <c>incomplete</c> when sources answered but none satisfied the completeness requirement;
/// <c>unavailable</c> when no source was eligible or every eligible source failed.
/// </param>
/// <param name="ServedBy">The single source the bars came from. Sources are never mixed in one answer.</param>
/// <param name="Bars">Admitted bars, ordered by session.</param>
/// <param name="Attempts">Sources tried, in order.</param>
/// <param name="Acquisition">Evidence of the acquisition that was served, when any.</param>
/// <param name="Coverage">Expected-session coverage of the served bars, when expected sessions were supplied.</param>
public sealed record HistoricalSourceReadResult(
    HistoricalSourceDecision Decision,
    string Status,
    string? ServedBy,
    IReadOnlyList<HistoricalBar> Bars,
    IReadOnlyList<HistoricalSourceAttempt> Attempts,
    HistoricalAcquisitionAttestation? Acquisition = null,
    HistoricalSessionCoverage? Coverage = null)
{
    /// <summary>Whether bars were served (complete, unattested or explicitly partial).</summary>
    public bool HasBars => Status is "served" or "partial";
}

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
/// <para>
/// Completeness is judged from the evidence each acquisition carries
/// (<see cref="IHistoricalAcquisitionEvidenceProvider"/>), never from shared provider state and
/// never from the bars being nonempty. Under <see cref="HistoricalSourceRequirement.EffectiveCompleteness"/>
/// an acquisition attested partial is refused and the next eligible source asked, or served and
/// labelled <c>partial</c> when the requirement allows it. A source whose instrument identity covers
/// only part of the window is not asked when the requirement needs completeness.
/// </para>
/// </remarks>
public sealed class ResolvedHistoricalSourceReader
{
    private readonly Dictionary<string, IHistoricalDataProvider> _providers;
    private Dictionary<string, HistoricalSourceCandidate> _candidates;
    private readonly ILogger _log;
    private readonly Lazy<Task>? _healthSnapshot;

    /// <param name="providers">Providers that can be asked. Duplicate names keep the first.</param>
    /// <param name="declared">
    /// Candidates with declared semantics and entitlements, for example from
    /// <see cref="DeclarativeConnectorRuntime.DescribeCandidates"/>. An active declarative instance supplies its own
    /// semantics and revision. Declarations may also name sources that cannot currently be
    /// asked (disabled, rejected or inactive) so the decision explains their exclusion.
    /// </param>
    /// <param name="log">Logger.</param>
    /// <param name="declarations">Operator declarations (permitted uses, currency) for compiled providers.</param>
    /// <param name="observeHealth">
    /// When true (default), the first asynchronous resolution reads each declarative instance's
    /// retained receipts once and orders eligible sources by the health they show. Health never
    /// changes eligibility.
    /// </param>
    public ResolvedHistoricalSourceReader(
        IEnumerable<IHistoricalDataProvider> providers,
        IEnumerable<HistoricalSourceCandidate>? declared = null,
        ILogger? log = null,
        IEnumerable<HistoricalSourceDeclarationConfig>? declarations = null,
        bool observeHealth = true)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _log = log ?? Log.ForContext<ResolvedHistoricalSourceReader>();
        _healthSnapshot = observeHealth ? new Lazy<Task>(() => Task.Run(ObserveHealthAsync)) : null;
        _providers = new(StringComparer.OrdinalIgnoreCase);
        _candidates = new(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            if (provider is null || !_providers.TryAdd(provider.Name, provider))
                continue;
            _candidates[provider.Name] = Describe(provider);
        }

        foreach (var declaration in declarations ?? [])
        {
            if (declaration?.ProviderId is { } id && _candidates.TryGetValue(id.Trim(), out var described) && described.Kind == "native")
                _candidates[described.SourceId] = ApplyDeclaration(described, declaration);
        }

        foreach (var candidate in declared ?? [])
        {
            if (candidate is null)
                continue;
            // A discovery snapshot may precede a reload. It cannot attest a different live
            // instance, grant it wider entitlements or supply a revision for a native adapter.
            if (string.Equals(candidate.State, "active", StringComparison.OrdinalIgnoreCase) &&
                _providers.TryGetValue(candidate.SourceId, out var live))
            {
                var revision = (live as DeclarativeHistoricalDataProvider)?.Provenance.InstanceRevision;
                if (candidate.InstanceRevision is not null &&
                    !string.Equals(candidate.InstanceRevision, revision, StringComparison.OrdinalIgnoreCase))
                {
                    _candidates[candidate.SourceId] = Describe(live) with
                    {
                        State = "inactive",
                        StateDetail = "Discovery and the active provider disagree on the instance revision."
                    };
                    continue;
                }

                if (revision is not null)
                {
                    var active = Describe(live);
                    if (candidate.PermittedUses is { } restriction)
                    {
                        var allowed = active.PermittedUses ?? HistoricalSourceResolver.InternalUses;
                        active = active with { PermittedUses = allowed.Intersect(restriction).ToArray() };
                    }

                    _candidates[candidate.SourceId] = active;
                    continue;
                }
            }

            // A declared source with no provider to ask can only be explained, never served.
            _candidates[candidate.SourceId] = _providers.ContainsKey(candidate.SourceId) ||
                !string.Equals(candidate.State, "active", StringComparison.OrdinalIgnoreCase)
                ? candidate
                : candidate with { State = "inactive", StateDetail = "The source is not activated in this host." };
        }
    }

    /// <summary>Every source this reader knows about, as resolution sees it.</summary>
    public IReadOnlyCollection<HistoricalSourceCandidate> Candidates => Volatile.Read(ref _candidates).Values;

    /// <summary>Describes a provider from what it states about itself; native adapters declare no basis or entitlements up front.</summary>
    public static HistoricalSourceCandidate Describe(IHistoricalDataProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider is DeclarativeHistoricalDataProvider declarative)
        {
            return new(declarative.Name, "declarative", "active", declarative.Priority, declarative.Provenance.PriceBasis,
                declarative.Provenance.Currency, declarative.Capabilities.SupportedMarkets, declarative.PermittedUses, declarative.Instruments)
            { InstanceRevision = declarative.Provenance.InstanceRevision };
        }

        var basis = provider.DeclaredDailyPriceBasis;
        return new(provider.Name, "native", "active", provider.Priority, basis == HistoricalPriceBasis.Unknown ? null : basis, null,
            provider.Capabilities?.SupportedMarkets ?? [], null);
    }

    /// <summary>
    /// Applies an operator declaration to a compiled provider's description. Invalid values leave
    /// the description unchanged for that field: an unreadable entitlement never widens access.
    /// </summary>
    public static HistoricalSourceCandidate ApplyDeclaration(HistoricalSourceCandidate candidate, HistoricalSourceDeclarationConfig declaration)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(declaration);
        var uses = candidate.PermittedUses;
        if (declaration.PermittedUses is { } declared)
        {
            var parsed = declared.Select(static u => string.IsNullOrWhiteSpace(u) || char.IsAsciiDigit(u.Trim()[0]) ? null : HistoricalSourceResolver.ParseUse(u)).ToArray();
            // Any unreadable entry: declare nothing beyond what parsed cleanly.
            uses = parsed.Where(static u => u is not null).Select(static u => u!.Value).Distinct().ToArray();
        }

        var currency = declaration.Currency is { Length: 3 } c && c.All(char.IsAsciiLetter)
            // A minor unit with no accepted code leaves the currency undeclared rather than read as the major one.
            ? ProviderCurrencyCodes.TryNormalize(c, out var declaredCode, out _) ? declaredCode : null
            : candidate.DeclaredCurrency;
        return candidate with { PermittedUses = uses, DeclaredCurrency = currency };
    }

    /// <summary>
    /// Resolves the requirement without contacting any provider, using health only if it has
    /// already been observed by <see cref="ResolveAsync"/> or <see cref="ReadAsync"/>.
    /// </summary>
    public HistoricalSourceDecision Resolve(HistoricalSourceRequirement requirement)
        => HistoricalSourceResolver.Resolve(requirement, Volatile.Read(ref _candidates).Values);

    /// <summary>
    /// Resolves the requirement without contacting any provider, after reading declarative
    /// instances' retained receipts once per reader so eligible sources are ordered by observed
    /// health. Health is a snapshot for the reader's lifetime (for example one backfill run).
    /// </summary>
    public async Task<HistoricalSourceDecision> ResolveAsync(HistoricalSourceRequirement requirement, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        ct.ThrowIfCancellationRequested();
        // Publish before starting any evidence I/O. Cancellation only detaches this waiter.
        if (_healthSnapshot is not null)
            await _healthSnapshot.Value.WaitAsync(ct).ConfigureAwait(false);

        return Resolve(requirement);
    }

    private async Task ObserveHealthAsync()
    {
        var current = Volatile.Read(ref _candidates);
        var updated = new Dictionary<string, HistoricalSourceCandidate>(current, StringComparer.OrdinalIgnoreCase);
        var observed = 0;
        foreach (var (sourceId, provider) in _providers)
        {
            if (provider is not DeclarativeHistoricalDataProvider declarative || !updated.TryGetValue(sourceId, out var candidate))
                continue;
            try
            {
                var assessment = await declarative.AssessHealthAsync(ct: CancellationToken.None).ConfigureAwait(false);
                if (assessment is null)
                    continue;
                updated[sourceId] = candidate.WithHealth(assessment);
                observed++;
            }
            catch (Exception ex)
            {
                // Unreadable evidence leaves the source unassessed: health only ever reorders.
                _log.Warning(ex, "Health of historical source {Source} could not be read from retained evidence", sourceId);
            }
        }

        if (observed > 0)
            Volatile.Write(ref _candidates, updated);
    }

    /// <summary>Resolves the requirement and asks eligible sources in order until one serves it.</summary>
    public Task<HistoricalSourceReadResult> ReadAsync(HistoricalSourceRequirement requirement, CancellationToken ct = default)
        => ReadAsync(requirement, expectedSessions: null, ct);

    /// <summary>
    /// Resolves the requirement and asks eligible sources in order until one serves it under the
    /// requirement's completeness rule.
    /// </summary>
    /// <param name="requirement">What the consumer needs.</param>
    /// <param name="expectedSessions">
    /// Sessions the consumer's calendar expects in the window, when known. Refusals that fall only on
    /// other days (a provider-specific non-trading row) do not make an acquisition incomplete, and
    /// served bars are reported against these sessions as coverage.
    /// </param>
    /// <param name="ct">Cancellation; propagates and is never recorded as a source outcome.</param>
    public async Task<HistoricalSourceReadResult> ReadAsync(
        HistoricalSourceRequirement requirement, IReadOnlyCollection<DateOnly>? expectedSessions, CancellationToken ct = default)
    {
        var decision = await ResolveAsync(requirement, ct).ConfigureAwait(false);
        var attempts = new List<HistoricalSourceAttempt>();
        if (!decision.IsResolved)
            return new(decision, "unavailable", null, [], attempts);

        var completeness = requirement.EffectiveCompleteness;
        // Explicit whole-response requirements cannot be relaxed by a calendar. For a
        // purpose default, non-trading placeholders continue to be immaterial.
        var admissionSessions = requirement.Completeness is HistoricalCompletenessRequirement.RequireComplete
            or HistoricalCompletenessRequirement.RequireAttestedComplete ? null : expectedSessions;
        foreach (var sourceId in decision.EligibleInOrder)
        {
            ct.ThrowIfCancellationRequested();
            var provider = _providers[sourceId];

            // A source that can only answer part of the window is not asked when the whole window is
            // needed. Configured windows are the whole map only when the instance loads no external
            // windows; otherwise the acquisition resolves the combined map and its attestation
            // reports any sessions still unresolved.
            var unresolved = provider is DeclarativeHistoricalDataProvider { LoadsExternalInstrumentWindows: true }
                ? []
                : decision.Evaluations.FirstOrDefault(e => string.Equals(e.SourceId, sourceId, StringComparison.OrdinalIgnoreCase))
                    ?.Instrument?.Unresolved ?? [];
            if (completeness != HistoricalCompletenessRequirement.AllowPartial && unresolved.Count > 0 &&
                HistoricalAcquisitionAdmission.AffectsExpectedSessions(
                    unresolved.Select(static r => new HistoricalAcquisitionGap(r.From, r.To, DeclarativeBarAcquisition.UnresolvedInstrumentCode)),
                    admissionSessions))
            {
                attempts.Add(new(sourceId, "incomplete",
                    $"{sourceId} has no provider identifier for part of the requested sessions; a complete acquisition is required, so it was not asked.",
                    0, "partial", new HistoricalAcquisitionAttestation(sourceId, HistoricalAcquisitionCompleteness.Partial,
                        0, 0, 0, 0, new Dictionary<string, int>(),
                        unresolved.Select(static r => new HistoricalAcquisitionGap(r.From, r.To, DeclarativeBarAcquisition.UnresolvedInstrumentCode)).ToArray(),
                        HistoricalEvidenceRetention.NotRetained))
                { Contacted = false });
                continue;
            }

            HistoricalDailyBarAcquisition acquired;
            try
            {
                acquired = await HistoricalAcquisitionEvidence.AcquireAsync(provider, requirement.Symbol.Trim(), requirement.From, requirement.To, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warning("Historical source {Source} could not serve {Symbol}: {Reason}", sourceId, LogSanitizer.Sanitize(requirement.Symbol), ex.GetType().Name);
                attempts.Add(new(sourceId, "failed", "The source request failed. Check provider status and retry.", 0, ClassifyFailure(ex),
                    FailureEvidence(ex)));
                continue;
            }

            var bars = acquired.Bars;
            var attestation = acquired.Attestation;
            var coverage = expectedSessions is null ? null : HistoricalSessionCoverage.Of(expectedSessions, bars);
            var refusal = Contradiction(requirement, bars);
            if (refusal is not null)
            {
                _log.Warning("Historical source {Source} returned observations that contradict the requirement for {Symbol}: {Reason}",
                    sourceId, LogSanitizer.Sanitize(requirement.Symbol), LogSanitizer.Sanitize(refusal));
                attempts.Add(new(sourceId, "refused-observations", refusal, bars.Count, Describe(attestation), attestation) { Coverage = coverage });
                continue;
            }

            if (bars.Count == 0)
            {
                // An empty answer for a window that was only partly requested, or without the evidence
                // the requirement needs, is not evidence of absence.
                var verdictEmpty = HistoricalAcquisitionAdmission.Evaluate(completeness, requirement.Use, attestation, admissionSessions);
                if (!verdictEmpty.Admitted || attestation.Completeness == HistoricalAcquisitionCompleteness.Partial)
                {
                    attempts.Add(new(sourceId, "incomplete", verdictEmpty.Detail, 0,
                        attestation.Completeness == HistoricalAcquisitionCompleteness.Partial ? "partial" : verdictEmpty.Status, attestation)
                    { Coverage = coverage });
                    continue;
                }

                attempts.Add(new(sourceId, "empty", "The source answered with no bars for the requested sessions.", 0,
                    attestation.IsAttested ? "empty" : "unattested", attestation)
                { Coverage = coverage });
                continue;
            }

            var verdict = HistoricalAcquisitionAdmission.Evaluate(completeness, requirement.Use, attestation, admissionSessions);
            if (!verdict.Admitted)
            {
                _log.Warning("Historical source {Source} acquisition for {Symbol} does not satisfy the {Completeness} requirement: {Reason}",
                    sourceId, LogSanitizer.Sanitize(requirement.Symbol), HistoricalAcquisitionAdmission.Name(completeness),
                    LogSanitizer.Sanitize(verdict.Detail ?? verdict.Status));
                attempts.Add(new(sourceId, "incomplete", verdict.Detail, bars.Count, Describe(attestation), attestation) { Coverage = coverage });
                continue;
            }

            var ordered = bars.OrderBy(static b => b.SessionDate).ToArray();
            var partial = verdict.Status == "partial";
            attempts.Add(new(sourceId, partial ? "partial" : "served", verdict.Detail, bars.Count, Describe(attestation), attestation) { Coverage = coverage });
            return new(decision, partial ? "partial" : "served", sourceId, ordered, attempts, attestation, coverage);
        }

        var status = attempts.Count > 0 && attempts.All(static a => a.Outcome == "empty") ? "empty"
            : attempts.Any(static a => a.Outcome == "incomplete") && attempts.All(static a => a.Outcome is "incomplete" or "empty")
                ? "incomplete"
                : "unavailable";
        return new(decision, status, null, [], attempts);
    }

    private static string Describe(HistoricalAcquisitionAttestation attestation)
        => attestation.Evidence == HistoricalEvidenceRetention.Failed
            ? "evidence-retention-failed"
            : attestation.Completeness switch
            {
                HistoricalAcquisitionCompleteness.Complete => "complete",
                HistoricalAcquisitionCompleteness.Partial => "partial",
                HistoricalAcquisitionCompleteness.Empty => "empty",
                HistoricalAcquisitionCompleteness.Failed => "failed",
                _ => "unattested"
            };

    internal static HistoricalAcquisitionAttestation? FailureEvidence(Exception error) =>
        DeclarativeResponseRejectedException.EvidenceFor(error)?.ToAttestation()
        ?? (error as Polygon.PolygonRejectedException)?.Attestation;

    /// <summary>Stable acquisition status for a source that did not answer with admissible observations.</summary>
    internal static string ClassifyFailure(Exception ex) => ex switch
    {
        Meridian.Core.Exceptions.RateLimitException => "rate-limited",
        DeclarativeInstrumentUnresolvedException => "unavailable",
        DeclarativeResponseRejectedException => "invalid",
        Polygon.PolygonRejectedException rejected => rejected.Status,
        _ => "unavailable"
    };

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

/// <summary>Raised when no eligible source could serve a requirement under a source policy.</summary>
public sealed class HistoricalSourceUnavailableException(string message, HistoricalSourceReadResult result) : Exception(message)
{
    /// <summary>The decision and attempts that explain the outcome.</summary>
    public HistoricalSourceReadResult Result { get; } = result;
}

/// <summary>
/// Applies a <see cref="HistoricalSourcePolicy"/> to backfill: daily bars are served through
/// <see cref="ResolvedHistoricalSourceReader"/> over the given sources, so only sources that satisfy
/// the policy's price basis, currency, use, market and pinning are tried, and returned bars that
/// contradict it are refused. When no eligible source serves, the request fails with
/// <see cref="HistoricalSourceUnavailableException"/> instead of falling back to an incompatible source.
/// </summary>
/// <remarks>
/// It replaces composite routing for the run it is used in: composite health ordering, rate-limit
/// rotation and cross-validation do not apply, and observations from different sources are never
/// merged for one symbol. Coverage is recorded under a feed that names the policy so it never
/// mixes with coverage written without one.
/// </remarks>
public sealed class SourcePolicyHistoricalDataProvider : IHistoricalAcquisitionEvidenceProvider
{
    private readonly ResolvedHistoricalSourceReader _reader;
    private readonly HistoricalSourcePolicy _policy;
    private readonly ILogger _log;

    /// <param name="name">Provider name the run was requested under (kept so routing and receipts are unchanged).</param>
    /// <param name="sources">Candidate sources. Composites are skipped; their underlying providers should be passed instead.</param>
    /// <param name="policy">The policy every acquisition must satisfy.</param>
    /// <param name="declarations">Operator declarations for compiled providers.</param>
    /// <param name="log">Logger.</param>
    public SourcePolicyHistoricalDataProvider(
        string name,
        IEnumerable<IHistoricalDataProvider> sources,
        HistoricalSourcePolicy policy,
        IEnumerable<HistoricalSourceDeclarationConfig>? declarations = null,
        ILogger? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(policy);
        var problems = policy.Validate();
        if (problems.Count > 0)
            throw new ArgumentException(string.Join(" ", problems), nameof(policy));

        Name = name;
        _policy = policy.PinnedSources is null ? policy : policy with
        {
            PinnedSources = Array.AsReadOnly(policy.PinnedSources.ToArray())
        };
        CoverageFeed = CoverageKey(_policy);
        _log = log ?? Log.ForContext<SourcePolicyHistoricalDataProvider>();
        Sources = sources.Where(static s => s is not null and not CompositeHistoricalDataProvider and not SourcePolicyHistoricalDataProvider)
            .DistinctBy(static s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        _reader = new ResolvedHistoricalSourceReader(Sources, log: _log, declarations: declarations);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public string DisplayName => $"{Name} ({_policy.Describe()})";

    /// <inheritdoc />
    public string Description => $"Sources eligible for {_policy.Describe()}, tried in resolved order.";

    /// <inheritdoc />
    public string CoverageFeed { get; }

    private static string CoverageKey(HistoricalSourcePolicy policy)
    {
        var revision = policy.HasRevisionPins();
        var pins = policy.PinnedSources ?? [];
        var complete = !string.IsNullOrWhiteSpace(policy.Completeness);
        // Keep unambiguous labels stable. Both readings of an ambiguous label need
        // fresh coverage, including the apparently ordinary list ["a", "b"] when a
        // previous run could have named the single provider "a,b".
        var ambiguousMarket = !string.IsNullOrWhiteSpace(policy.Market) &&
            (policy.Market.Contains(';') || pins.Count > 0 || complete);
        var ambiguousPins = pins.Count > 1 || (pins.Count == 1 &&
            (pins[0].Contains(',') || pins[0].Contains(';') || complete));
        if (!revision && !ambiguousMarket && !ambiguousPins)
            return "policy:" + policy.Describe();

        // Describe is for display. A market or source name can itself contain its delimiters.
        // Frame the five fields and every ordered pin separately in a distinct namespace.
        static string Field(string? value) => value is null ? "-:" : FormattableString.Invariant($"{value.Length}:{value}");
        var prefix = revision ? "policy-revision-v1:" : "policy-v2:";
        return prefix + Field(policy.PriceBasis) + Field(policy.Currency) +
            Field(policy.Use) + Field(policy.Market) + Field(policy.Completeness) +
            string.Concat(pins.Select(Field));
    }

    /// <summary>The policy applied.</summary>
    public HistoricalSourcePolicy Policy => _policy;

    internal IReadOnlyList<IHistoricalDataProvider> Sources { get; }

    /// <summary>The sources resolution considers.</summary>
    public IReadOnlyCollection<HistoricalSourceCandidate> Candidates => _reader.Candidates;

    /// <summary>Raised after every symbol request with the decision and attempts.</summary>
    public event Action<HistoricalSourceReadResult>? Resolved;

    /// <summary>
    /// Sessions the host's calendar expects for a symbol and window, when known. Used to tell
    /// refusals on non-trading days from refusals that leave expected sessions unobserved.
    /// </summary>
    public Func<string, DateOnly, DateOnly, CancellationToken, Task<IReadOnlyCollection<DateOnly>?>>? ResolveExpectedSessionsAsync { get; init; }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        => (await AcquireDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false)).Bars;

    /// <summary>
    /// Serves bars under the policy with the evidence of the acquisition that served them. An
    /// explicitly partial acquisition is served only when the policy's completeness allows it,
    /// and then carries a partial attestation.
    /// </summary>
    public async Task<HistoricalDailyBarAcquisition> AcquireDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var expected = ResolveExpectedSessionsAsync is { } resolve && from is { } start && to is { } end
            ? await resolve(symbol, start, end, ct).ConfigureAwait(false)
            : null;
        var result = await _reader.ReadAsync(_policy.ToRequirement(symbol, from, to), expected, ct).ConfigureAwait(false);
        try
        {
            Resolved?.Invoke(result);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Source policy observer failed for {Symbol}", LogSanitizer.Sanitize(symbol));
        }

        switch (result.Status)
        {
            case "served":
                _log.Information("Source policy {Policy} served {Symbol} from {Source} ({Bars} bars)",
                    _policy.Describe(), LogSanitizer.Sanitize(symbol), result.ServedBy, result.Bars.Count);
                return new(result.Bars, result.Acquisition ?? HistoricalAcquisitionAttestation.Unattested(result.ServedBy!, result.Bars.Count));
            case "partial":
                _log.Warning("Source policy {Policy} served an explicitly partial acquisition of {Symbol} from {Source}: {Detail}",
                    _policy.Describe(), LogSanitizer.Sanitize(symbol), result.ServedBy, LogSanitizer.Sanitize(result.Acquisition?.Describe() ?? "partial"));
                return new(result.Bars, result.Acquisition!);
            case "empty":
                return new([], result.Attempts.LastOrDefault()?.Acquisition
                    ?? HistoricalAcquisitionAttestation.Unattested(Name, 0) with { Completeness = HistoricalAcquisitionCompleteness.Empty });
            default:
                throw new HistoricalSourceUnavailableException(Explain(symbol, result), result);
        }
    }

    private string Explain(string symbol, HistoricalSourceReadResult result)
    {
        if (!result.Decision.IsResolved)
        {
            var reasons = result.Decision.Evaluations
                .Select(e => $"{e.SourceId}: {string.Join(", ", e.Findings.Where(static f => f.Blocking).Select(static f => f.Code))}");
            return $"No source satisfies {_policy.Describe()} for {symbol}. Excluded: {string.Join("; ", reasons)}.";
        }

        if (result.Status == "incomplete")
            return $"No source eligible under {_policy.Describe()} delivered a complete acquisition of {symbol}; partial observations are not admitted: " +
                   string.Join("; ", result.Attempts.Select(static a => $"{a.SourceId} {a.Outcome}{(a.Detail is null ? string.Empty : $" ({a.Detail})")}"));

        return $"Every source eligible under {_policy.Describe()} failed for {symbol}: " +
               string.Join("; ", result.Attempts.Select(static a => $"{a.SourceId} {a.Outcome}{(a.AcquisitionStatus is null ? string.Empty : $" [{a.AcquisitionStatus}]")}"));
    }
}
