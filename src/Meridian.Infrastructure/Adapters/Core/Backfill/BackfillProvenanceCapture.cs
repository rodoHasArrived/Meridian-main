using System.Collections.Immutable;
using Meridian.Contracts.Operations;
using Meridian.ProviderSdk;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.NasdaqDataLink;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>Run-local collection of typed routing observations. Vendor errors never enter this collector.</summary>
public sealed class BackfillProvenanceCapture
{
    private readonly object _gate = new();
    private readonly Dictionary<IHistoricalDataProvider, Counts> _counts = new(ReferenceEqualityComparer.Instance);
    private readonly ImmutableArray<IHistoricalDataProvider> _candidates;
    private readonly bool _isComposite;
    public IReadOnlyList<HistoricalSourceDeclarationConfig>? SourceDeclarations { get; init; }
    private readonly bool _usesPolicy;
    private readonly List<ProviderCrossValidationResult> _crossValidation = [];
    private bool _fallbackOccurred;
    private readonly System.Collections.Concurrent.ConcurrentQueue<HistoricalAcquisitionReceipt> _acquisitions = new();

    public void RecordResolution(SourcePolicyHistoricalDataProvider gate, HistoricalSourceReadResult result)
    {
        var requirement = result.Decision.Requirement;
        foreach (var attempt in result.Attempts)
        {
            var candidate = gate.Candidates.First(c => string.Equals(c.SourceId, attempt.SourceId, StringComparison.OrdinalIgnoreCase));
            var provider = _candidates.First(p => string.Equals(p.Name, attempt.SourceId, StringComparison.OrdinalIgnoreCase));
            if (attempt.Contacted)
            {
                Observe(provider, BackfillProviderObservation.Requested);
                Observe(provider, attempt.Outcome switch
                {
                    "served" or "partial" => BackfillProviderObservation.Data,
                    "empty" => BackfillProviderObservation.Empty,
                    _ => BackfillProviderObservation.Unavailable
                });
            }
            RecordAcquisition(candidate, requirement.Symbol, requirement.From, requirement.To,
                attempt.Acquisition, attempt.Outcome, attempt.Coverage, requirement);
        }
        if (result.ServedBy is not null && result.Attempts.Count > 1)
        {
            lock (_gate)
                _fallbackOccurred = true;
        }
    }

    public void RecordFailure(IHistoricalDataProvider provider, string symbol, DateOnly? from, DateOnly? to, Exception error)
    {
        var failed = DeclarativeResponseRejectedException.EvidenceFor(error);
        RecordAcquisition(ResolvedHistoricalSourceReader.Describe(provider), symbol, from, to,
            failed?.ToAttestation(), "failed");
    }

    public void RecordAcquisition(HistoricalSourceCandidate source, string symbol, DateOnly? from, DateOnly? to,
        HistoricalAcquisitionAttestation? evidence, string outcome, HistoricalSessionCoverage? coverage = null,
        HistoricalSourceRequirement? requirement = null)
    {
        if (requirement is null && source.Kind == "native" && SourceDeclarations is not null)
        {
            foreach (var declaration in SourceDeclarations)
                if (string.Equals(declaration?.ProviderId?.Trim(), source.SourceId, StringComparison.OrdinalIgnoreCase))
                    source = ResolvedHistoricalSourceReader.ApplyDeclaration(source, declaration!);
        }
        // Never copy exception details, provider URLs, private instance names or vendor payloads.
        _acquisitions.Enqueue(new(
            ProviderProvenanceLabels.IsSymbol(symbol) ? symbol : "Withheld", from, to,
            ProviderProvenanceLabels.ProviderId(source.SourceId), source.DeclaredPriceBasis?.ToString() ?? "Unknown",
            source.DeclaredCurrency is { Length: 3 } currency && currency.All(char.IsAsciiLetter) ? currency : "Unknown",
            source.PermittedUses?.Select(static use => use.ToString()).ToArray(), requirement?.Use.ToString(),
            requirement is null ? null : HistoricalAcquisitionAdmission.Name(requirement.EffectiveCompleteness),
            outcome, evidence?.Completeness.ToString() ?? "Failed",
            evidence?.IsAttested == true ? evidence.RowsReceived : null, evidence?.RowsAdmitted ?? 0,
            evidence?.RowsRejected ?? 0, evidence?.DuplicateRowsCollapsed ?? 0,
            evidence?.Gaps.Select(static gap => new AcquisitionGapReceipt(gap.From, gap.To, gap.Code, gap.Dated)).ToArray() ?? [],
            evidence?.Evidence.ToString() ?? "NotRetained", evidence?.ReceiptId,
            coverage?.ExpectedSessions, coverage?.ObservedSessions, coverage?.MissingSessions.ToArray()));
    }

    public BackfillProvenanceCapture(IHistoricalDataProvider provider, DataGranularity granularity,
        bool symbolTimelineResolution, bool background = false, Func<string, int>? resolveStaleToleranceDays = null,
        Func<IHistoricalDataProvider, int>? resolvePriority = null)
    {
        _isComposite = provider is CompositeHistoricalDataProvider;
        var composite = provider as CompositeHistoricalDataProvider;
        _usesPolicy = provider is SourcePolicyHistoricalDataProvider;
        _candidates = provider is SourcePolicyHistoricalDataProvider gate
            ? gate.Sources.ToImmutableArray()
            : composite?.GetCandidates(granularity) ?? [provider];
        Sources = _candidates.Select(candidate => Describe(candidate) with
        {
            Priority = composite?.GetReceiptPriority(candidate) ?? resolvePriority?.Invoke(candidate) ?? candidate.Priority,
            StaleToleranceDays = composite?.ResolveValidationProfile(candidate.Name).StaleToleranceDays
                ?? resolveStaleToleranceDays?.Invoke(candidate.Name)
                ?? BackfillBarValidation.DefaultStaleToleranceDays
        }).ToImmutableArray();
        var crossValidationPolicy = granularity.IsIntraday() ? null : composite?.CrossValidationPolicy;
        var connections = _candidates.Select(ProviderRuntimeProvenance.Find).OfType<ProviderRuntimeProvenance.Connection>().ToArray();
        Access = new(connections.Select(c => c.TenantId).OfType<string>().Distinct(StringComparer.Ordinal).ToImmutableArray(),
            connections.Where(c => c.Id is not null && c.RuntimeRevision is not null)
                .DistinctBy(c => c.Id).ToImmutableDictionary(c => c.Id!, c => c.RuntimeRevision!, StringComparer.Ordinal));
        Validation = new ProviderProvenanceValidation(
            background ? "backfill-worker/v1" : "historical-backfill/v1",
            StaleToleranceDays: resolveStaleToleranceDays?.Invoke(provider.Name) ?? BackfillBarValidation.DefaultStaleToleranceDays,
            FutureToleranceDays: BackfillBarValidation.FutureToleranceDays,
            TryOtherProvidersForStaleBars: _isComposite && !granularity.IsIntraday(),
            SymbolResolution: composite?.ResolvesSymbols == true || symbolTimelineResolution,
            CrossValidation: !granularity.IsIntraday() && composite?.CrossValidates == true,
            RateLimitRotation: composite?.RotatesProviders,
            RateLimitRotationThreshold: composite?.RotationThreshold,
            RateLimitRetries: composite?.RateLimitRetries,
            RateLimitRetryBudgetSeconds: composite?.RateLimitRetryBudgetSeconds,
            FailureBackoffSeconds: composite?.FailureBackoffSeconds,
            CrossValidationCloseTolerancePercent: crossValidationPolicy?.BackfillCloseTolerancePercent,
            CrossValidationBarsToCompare: crossValidationPolicy?.BackfillBarsToCompare);
    }

    public ImmutableArray<ProviderProvenanceSource> Sources { get; }
    public ProviderProvenanceAccess Access { get; }
    public ProviderProvenanceValidation Validation { get; }
    public string RoutingDecision => _usesPolicy ? "Source policy" : _isComposite ? "Composite failover" : "Explicit provider";

    public static bool CanUseProviderForTenant(IHistoricalDataProvider provider, string? tenantId) =>
        tenantId is null || ProviderRuntimeProvenance.Find(provider)?.TenantId is not { } owner ||
        string.Equals(owner, tenantId, StringComparison.Ordinal);

    public Task<bool[]> CheckAvailabilityAsync(CancellationToken ct) =>
        Task.WhenAll(_candidates.Select(provider => CheckAsync(provider, ct)));

    private static async Task<bool> CheckAsync(IHistoricalDataProvider provider, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await provider.IsAvailableAsync(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static ProviderProvenanceSource Describe(IHistoricalDataProvider provider)
    {
        var connection = ProviderRuntimeProvenance.Find(provider);
        var providerId = ProviderProvenanceLabels.ProviderId(provider.Name);
        var feed = provider switch
        {
            AlpacaHistoricalDataProvider alpaca => alpaca.HistoricalFeed,
            NasdaqDataLinkHistoricalDataProvider nasdaq => nasdaq.IsWikiDataset ? "WIKI" : "Custom dataset",
            _ => provider.IsSimulated ? "Synthetic generator" : "Default historical feed"
        };
        var entitlement = providerId switch
        {
            "stooq" or "yahoo" => "Public feed",
            "nasdaq" when provider is NasdaqDataLinkHistoricalDataProvider { UsesAnonymousFeed: true } => "Public feed",
            "synthetic" => "Local simulation",
            _ => "Entitlement not reported"
        };
        var semantics = provider switch
        {
            AlpacaHistoricalDataProvider alpaca => $"Historical bars ({alpaca.HistoricalAdjustment} adjustment)",
            _ when provider.IsSimulated => "Synthetic bars",
            _ when providerId == "fred" => "Historical economic observations",
            _ => "Provider-reported historical bars"
        };
        var environment = providerId switch
        {
            "stooq" or "yahoo" => "Public",
            "nasdaq" when provider is NasdaqDataLinkHistoricalDataProvider { UsesAnonymousFeed: true } => "Public",
            "synthetic" => "Local",
            _ => connection?.Environment ?? ProviderProvenanceLabels.Unknown
        };
        return new(providerId, connection?.Id, environment, feed, entitlement, semantics, provider.Priority);
    }

    internal void Observe(IHistoricalDataProvider provider, BackfillProviderObservation observation)
    {
        lock (_gate)
        {
            if (!_counts.TryGetValue(provider, out var counts))
                _counts.Add(provider, counts = new Counts());
            _fallbackOccurred |= _isComposite && !_candidates.IsDefaultOrEmpty && !ReferenceEquals(_candidates[0], provider);
            switch (observation)
            {
                case BackfillProviderObservation.Requested:
                    counts.Requests++;
                    break;
                case BackfillProviderObservation.Data:
                    counts.ResponsesWithData++;
                    break;
                case BackfillProviderObservation.Unavailable:
                    counts.Unavailable++;
                    break;
                case BackfillProviderObservation.Empty:
                    counts.EmptyResponses++;
                    break;
                case BackfillProviderObservation.Stale:
                    counts.StaleResponses++;
                    break;
                case BackfillProviderObservation.StaleAccepted:
                    counts.StaleResponsesAccepted++;
                    break;
            }
        }
    }

    /// <summary>Retain one cross-provider comparison outcome for this run's receipt.</summary>
    internal void RecordCrossValidation(ProviderCrossValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate)
            _crossValidation.Add(result);
    }

    public async Task<IReadOnlyList<T>> ObserveDirectAsync<T>(IHistoricalDataProvider provider, Func<Task<IReadOnlyList<T>>> fetch)
    {
        Observe(provider, BackfillProviderObservation.Requested);
        try
        {
            var data = await fetch().ConfigureAwait(false);
            Observe(provider, data.Count > 0 ? BackfillProviderObservation.Data : BackfillProviderObservation.Empty);
            return data;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Observe(provider, BackfillProviderObservation.Unavailable);
            throw;
        }
    }

    public ProviderProvenanceReceipt Complete(ProviderProvenanceRequest request, DateTimeOffset startedUtc,
        DateTimeOffset completedUtc, string? unavailableReason = null)
    {
        var providers = Sources.ToBuilder();
        bool fallbackOccurred;
        ImmutableArray<ProviderCrossValidationResult>? crossValidation;
        lock (_gate)
        {
            for (var index = 0; index < _candidates.Length; index++)
            {
                if (!_counts.TryGetValue(_candidates[index], out var counts))
                    continue;
                providers[index] = providers[index] with
                {
                    Requests = counts.Requests,
                    ResponsesWithData = counts.ResponsesWithData,
                    Unavailable = counts.Unavailable,
                    EmptyResponses = counts.EmptyResponses,
                    StaleResponses = counts.StaleResponses,
                    StaleResponsesAccepted = counts.StaleResponsesAccepted
                };
            }
            fallbackOccurred = _fallbackOccurred;
            // Null when nothing was compared, so receipts are unchanged unless validation ran.
            crossValidation = _crossValidation.Count == 0 ? null : _crossValidation.ToImmutableArray();
        }
        var semantics = providers.Where(p => p.ResponsesWithData > 0 || p.StaleResponsesAccepted > 0)
            .Select(p => p.DataSemantics).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return new ProviderProvenanceReceipt(
            ProviderProvenanceReceipt.CurrentSchemaVersion, Guid.NewGuid(), "HistoricalBars", RoutingDecision,
            providers.ToImmutable(), _isComposite ? Sources.Select(p => p.ProviderId).ToImmutableArray() : [],
            fallbackOccurred, Validation, request, startedUtc, completedUtc,
            semantics.Length switch { 0 => "No provider data returned", 1 => semantics[0], _ => "Mixed historical data semantics" },
            unavailableReason,
            CrossValidationResults: crossValidation)
        {
            Acquisitions = _acquisitions.IsEmpty ? null : _acquisitions.ToArray()
        };
    }

    public static ProviderProvenanceRequest DescribeRequest(DateOnly? from, DateOnly? to, IEnumerable<string> symbols,
        DataGranularity granularity, int maxConcurrentSymbols, IReadOnlyDictionary<string, int>? priorities = null,
        bool resumeFromCheckpoint = false)
    {
        var selected = symbols.ToArray();
        var safeSymbols = selected.Where(ProviderProvenanceLabels.IsSymbol).ToImmutableArray();
        var safePriorities = priorities is null ? ImmutableArray<ProviderProvenanceSymbolPriority>.Empty : safeSymbols
            .Where(priorities.ContainsKey).Select(symbol => new ProviderProvenanceSymbolPriority(symbol, priorities[symbol]))
            .ToImmutableArray();
        return new(from, to, safeSymbols, granularity.ToString(), maxConcurrentSymbols, safePriorities,
            resumeFromCheckpoint, WithheldSymbolCount: selected.Length - safeSymbols.Length);
    }

    private sealed class Counts
    {
        public long Requests;
        public long ResponsesWithData;
        public long Unavailable;
        public long EmptyResponses;
        public long StaleResponses;
        public long StaleResponsesAccepted;
    }
}

internal enum BackfillProviderObservation
{
    Requested, Data, Unavailable, Empty, Stale, StaleAccepted
}
