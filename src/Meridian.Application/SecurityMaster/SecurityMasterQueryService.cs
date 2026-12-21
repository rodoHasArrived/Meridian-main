using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Reads current and historical security details from Security Master projections and retained
/// records.
/// </summary>
public sealed class SecurityMasterQueryService :
    ISecurityMasterQueryService,
    ISecurityMasterReportingQueryService,
    ISecurityTradingParameterHistory,
    ICurrentSecurityBatchReader
{
    private readonly ISecurityMasterEventStore _eventStore;
    private readonly ISecurityMasterStore _store;
    private readonly SecurityMasterAggregateRebuilder _rebuilder;

    public SecurityMasterQueryService(
        ISecurityMasterEventStore eventStore,
        ISecurityMasterStore store,
        SecurityMasterAggregateRebuilder rebuilder)
    {
        _eventStore = eventStore;
        _store = store;
        _rebuilder = rebuilder ?? throw new ArgumentNullException(nameof(rebuilder));
    }

    public Task<SecurityDetailDto?> GetByIdAsync(Guid securityId, CancellationToken ct = default)
        => _store.GetDetailAsync(securityId, ct);

    public async Task<IReadOnlyDictionary<Guid, SecurityDetailDto>> GetCurrentDetailsAsync(
        IReadOnlyCollection<Guid> securityIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(securityIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(securityIds.Count, ICurrentSecurityBatchReader.MaxBatchSize);
        ct.ThrowIfCancellationRequested();
        if (_store is ICurrentSecurityBatchReader batch)
            return await batch.GetCurrentDetailsAsync(securityIds, ct).ConfigureAwait(false);

        var results = new Dictionary<Guid, SecurityDetailDto>();
        foreach (var id in securityIds.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            if (await GetByIdAsync(id, ct).ConfigureAwait(false) is { } detail)
                results.Add(id, detail);
        }
        return results;
    }

    public async Task<SecurityDetailDto?> GetByIdAsOfAsync(Guid securityId, DateTimeOffset asOfUtc, CancellationToken ct = default)
    {
        var current = await _store.GetProjectionAsync(securityId, ct).ConfigureAwait(false);
        var asOfProjection = await _rebuilder.RebuildAsOfAsync(securityId, asOfUtc, current, ct).ConfigureAwait(false);
        return asOfProjection is null ? null : SecurityMasterMapping.ToDetail(asOfProjection);
    }

    public async Task<SecurityDetailDto?> GetRecordedByIdAsOfAsync(
        Guid securityId,
        DateTimeOffset asOfUtc,
        CancellationToken ct = default)
    {
        // Use retained timestamp-eligible rows even if today's projection is absent. These reads
        // do not reconstruct commit visibility: an in-flight write may become eligible after commit.
        var recordedAliases = await _store
            .GetAliasesRecordedAsOfAsync(securityId, asOfUtc, ct)
            .ConfigureAwait(false);

        var asOfProjection = await _rebuilder
            .RebuildRecordedAsOfAsync(securityId, asOfUtc, projectionWithAliases: null, ct, recordedAliases)
            .ConfigureAwait(false);
        return asOfProjection is null ? null : SecurityMasterMapping.ToDetail(asOfProjection);
    }

    public Task<IReadOnlyList<SecurityIdentityClaim>?> FindTickerOwnersAsync(
        string ticker, DateTimeOffset from, DateTimeOffset through, CancellationToken ct = default)
        => _store.FindTickerOwnersAsync(ticker, from, through, ct);

    public async Task<SecurityDetailDto?> GetByIdentifierAsync(SecurityIdentifierKind identifierKind, string identifierValue, string? provider, CancellationToken ct = default, DateTimeOffset? asOfUtc = null)
    {
        var asOf = asOfUtc ?? DateTimeOffset.UtcNow;
        var projection = await TryGetProjectionByIdentifierAsync(
                identifierKind,
                identifierValue,
                provider,
                asOf,
                allowIdentityFallback: asOfUtc is not null,
                ct)
            .ConfigureAwait(false);
        if (projection is null)
        {
            return null;
        }

        if (asOfUtc is null)
        {
            return SecurityMasterMapping.ToDetail(projection);
        }

        // An explicit cutoff selects terms by the retained event timestamp —
        // resolving the identifier as-of and then returning the current projection would
        // silently hand back today's terms under yesterday's identity.
        var asOfProjection = await _rebuilder.RebuildAsOfAsync(projection.SecurityId, asOf, projection, ct)
            .ConfigureAwait(false);
        return asOfProjection is null ? null : SecurityMasterMapping.ToDetail(asOfProjection);
    }

    /// <inheritdoc cref="Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService.GetRecordedByIdentifierAsOfAsync" />
    public async Task<SecurityDetailDto?> GetRecordedByIdentifierAsOfAsync(
        SecurityIdentifierKind identifierKind,
        string identifierValue,
        string? provider,
        DateTimeOffset recordedAsOfUtc,
        DateTimeOffset? effectiveAsOfUtc = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var normalizedValue = SecurityIdentifierNormalizer.NormalizeValue(identifierKind, identifierValue);
        if (normalizedValue.Length == 0)
        {
            return null;
        }

        var normalizedProvider = SecurityIdentifierNormalizer.NormalizeProvider(provider);
        var effectiveAsOf = effectiveAsOfUtc ?? recordedAsOfUtc;

        // Enumerate retained streams rather than today's projection membership or identifier rows.
        // Stored event/revision timestamps determine eligibility, not commit time. Pages and alias
        // reads observe rows when read and do not share a historical visibility snapshot. This
        // retained-event query pays the replay cost; the compatibility lookup remains indexed.
        const int pageSize = 1000;
        var latestEvents = new Dictionary<Guid, SecurityMasterEventEnvelope>();
        long sequence = 0;
        while (true)
        {
            var page = await _eventStore.LoadSinceSequenceAsync(sequence, pageSize, ct).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            var nextSequence = sequence;
            foreach (var @event in page)
            {
                if (@event.GlobalSequence is not { } eventSequence || eventSequence <= sequence)
                {
                    throw new InvalidOperationException("Recorded identifier lookup requires an advancing global event sequence.");
                }

                nextSequence = Math.Max(nextSequence, eventSequence);
                if (@event.EventTimestamp <= recordedAsOfUtc
                    && (!latestEvents.TryGetValue(@event.SecurityId, out var latest)
                        || @event.StreamVersion > latest.StreamVersion))
                {
                    latestEvents[@event.SecurityId] = @event;
                }
            }

            sequence = nextSequence;
            if (page.Count < pageSize)
            {
                break;
            }
        }

        SecurityProjectionRecord? match = null;
        foreach (var @event in latestEvents.Values)
        {
            ct.ThrowIfCancellationRequested();
            var economic = SecurityMasterMapping.FromEventEnvelope(@event);
            var recordedAliases = await _store.GetAliasesRecordedAsOfAsync(
                    @event.SecurityId, recordedAsOfUtc, ct)
                .ConfigureAwait(false);
            var aliases = recordedAliases
                .Where(alias => alias.CreatedAt <= recordedAsOfUtc
                                && alias.ValidFrom <= effectiveAsOf
                                && (!alias.ValidTo.HasValue || alias.ValidTo.Value > effectiveAsOf))
                .ToArray();

            var identifierMatches = economic.Identifiers.Any(identifier =>
                identifier.Kind == identifierKind
                && identifier.ValidFrom <= effectiveAsOf
                && (!identifier.ValidTo.HasValue || identifier.ValidTo.Value > effectiveAsOf)
                && SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(identifier).Equals(normalizedValue, StringComparison.Ordinal)
                && ProviderMatches(identifier.Provider, identifier.NormalizedProvider, normalizedProvider));
            var aliasMatches = aliases.Any(alias =>
                alias.IsEnabled
                && string.Equals(alias.AliasKind, identifierKind.ToString(), StringComparison.OrdinalIgnoreCase)
                && SecurityIdentifierNormalizer.NormalizeValue(identifierKind, alias.AliasValue).Equals(normalizedValue, StringComparison.Ordinal)
                && ProviderMatches(alias.Provider, normalizedProvider));
            if (!identifierMatches && !aliasMatches)
            {
                continue;
            }

            if (match is not null)
            {
                // Neither a current primary flag nor enumeration order can settle historical
                // ownership shared by multiple securities.
                return null;
            }

            match = SecurityEconomicDefinitionAdapter.ToProjection(economic, aliases);
        }

        return match is null ? null : SecurityMasterMapping.ToDetail(match);
    }

    public async Task<IReadOnlyList<SecuritySummaryDto>> SearchAsync(SecuritySearchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!HasProfileSearchCriteria(request))
        {
            return await _store.SearchAsync(request, ct).ConfigureAwait(false);
        }

        var query = request.Query?.Trim() ?? string.Empty;
        var rows = await _store.LoadAllAsync(ct).ConfigureAwait(false);
        return rows
            .Where(record => MatchesSearchRequest(record, request, query))
            .OrderBy(static record => record.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static record => record.SecurityId)
            .Skip(Math.Max(0, request.Skip))
            .Take(Math.Max(0, request.Take))
            .Select(SecurityMasterDbMapper.ToSummary)
            .ToArray();
    }

    public async Task<IReadOnlyList<SecurityMasterEventEnvelope>> GetHistoryAsync(SecurityHistoryRequest request, CancellationToken ct = default)
    {
        var history = await _eventStore.LoadAsync(request.SecurityId, ct).ConfigureAwait(false);
        return history.Count <= request.Take ? history : history.Take(request.Take).ToArray();
    }

    public async Task<SecurityEconomicDefinitionRecord?> GetEconomicDefinitionByIdAsync(Guid securityId, CancellationToken ct = default)
    {
        var projection = await _store.GetProjectionAsync(securityId, ct).ConfigureAwait(false);
        return await _rebuilder.RebuildEconomicDefinitionAsync(securityId, projection, ct).ConfigureAwait(false);
    }

    public async Task<SecurityMasterReportingReference?> GetReportingReferenceByIdentifierAsOfAsync(
        SecurityIdentifierKind identifierKind,
        string identifierValue,
        string? provider,
        DateTimeOffset asOfUtc,
        CancellationToken ct = default)
    {
        var detail = await GetByIdentifierAsync(
                identifierKind,
                identifierValue,
                provider,
                ct,
                asOfUtc)
            .ConfigureAwait(false);
        if (detail is null)
        {
            return null;
        }

        var events = await _eventStore.LoadAsync(detail.SecurityId, ct).ConfigureAwait(false);
        if (events.Count == 0)
        {
            var currentEconomicDefinition = await GetEconomicDefinitionByIdAsync(detail.SecurityId, ct)
                .ConfigureAwait(false);
            return new SecurityMasterReportingReference(
                detail,
                currentEconomicDefinition,
                asOfUtc,
                SecurityMasterReportingResolutionMode.CurrentProjectionFallback);
        }

        var sourceEvent = events.LastOrDefault(@event => @event.EventTimestamp <= asOfUtc);
        if (sourceEvent is null)
        {
            return null;
        }

        var currentProjection = await _store.GetProjectionAsync(detail.SecurityId, ct).ConfigureAwait(false);
        var historicalProjection = await _rebuilder
            .RebuildAsOfAsync(detail.SecurityId, asOfUtc, currentProjection, ct)
            .ConfigureAwait(false);
        if (historicalProjection is null)
        {
            return null;
        }

        return new SecurityMasterReportingReference(
            SecurityMasterMapping.ToDetail(historicalProjection),
            SecurityEconomicDefinitionAdapter.ToEconomicRecord(historicalProjection),
            asOfUtc,
            SecurityMasterReportingResolutionMode.HistoricalEvent,
            sourceEvent.GlobalSequence,
            sourceEvent.StreamVersion,
            sourceEvent.EventTimestamp);
    }

    public async Task<TradingParametersDto?> GetTradingParametersAsync(Guid securityId, DateTimeOffset asOf, CancellationToken ct = default)
    {
        var terms = await new SecurityMasterValidTimeQuery(_eventStore)
            .GetAsync(securityId, asOf, asOf, ct).ConfigureAwait(false);
        return terms is null ? null : TradingParameters(securityId, terms.Definition.CommonTerms, asOf);
    }

    public async Task<TradingParametersDto?> GetCurrentTradingParametersAsync(Guid securityId, CancellationToken ct = default)
    {
        var detail = await _store.GetDetailAsync(securityId, ct).ConfigureAwait(false);
        return detail is null ? null : TradingParameters(securityId, detail.CommonTerms, DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<TradingParametersDto>> GetTradingParameterHistoryAsync(
        Guid securityId, DateTimeOffset through, CancellationToken ct = default)
    {
        var events = await _eventStore.LoadAsync(securityId, ct).ConfigureAwait(false);
        var changes = new List<TradingParametersDto>();
        foreach (var terms in SecurityMasterValidTimeQuery.ReplayChanges(securityId, events, through, ct))
            changes.Add(TradingParameters(securityId, terms.Definition.CommonTerms, terms.ValidAt));
        return changes;
    }

    private static TradingParametersDto TradingParameters(Guid securityId, System.Text.Json.JsonElement common, DateTimeOffset asOf)
    {
        return new TradingParametersDto(
            SecurityId: securityId,
            LotSize: ReadDecimal(common, "lotSize") ?? ReadDecimal(common, "minimumTradeIncrement"),
            TickSize: ReadDecimal(common, "tickSize") ?? ReadDecimal(common, "priceIncrement"),
            ContractMultiplier: ReadDecimal(common, "contractMultiplier"),
            MarginRequirementPct: ReadDecimal(common, "marginRequirementPct"),
            TradingHoursUtc: ReadString(common, "tradingHoursUtc"),
            CircuitBreakerThresholdPct: ReadDecimal(common, "circuitBreakerThresholdPct"),
            AsOf: asOf)
        {
            IsMarginable = ReadBool(common, "isMarginable"),
            IsShortable = ReadBool(common, "isShortable"),
            IsEasyToBorrow = ReadBool(common, "isEasyToBorrow"),
            IsFractionable = ReadBool(common, "isFractionable"),
            RoundLotSize = common.TryGetProperty("roundLotSize", out var lot) && lot.ValueKind == System.Text.Json.JsonValueKind.Number
                && lot.TryGetInt32(out var size) && size > 0 ? size : null,
            MinimumOrderSize = ReadDecimal(common, "minimumOrderSize"),
            MinimumTradeIncrement = ReadDecimal(common, "minimumTradeIncrement"),
            PriceIncrement = ReadDecimal(common, "priceIncrement")
        };
    }

    private static decimal? ReadDecimal(System.Text.Json.JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == System.Text.Json.JsonValueKind.Number
            ? prop.GetDecimal() : null;

    private static string? ReadString(System.Text.Json.JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == System.Text.Json.JsonValueKind.String
            ? prop.GetString() : null;

    private static bool? ReadBool(System.Text.Json.JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var prop) &&
            (prop.ValueKind == System.Text.Json.JsonValueKind.True || prop.ValueKind == System.Text.Json.JsonValueKind.False)
            ? prop.GetBoolean() : null;

    private static DateOnly? ReadDateOnly(System.Text.Json.JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop) || prop.ValueKind != System.Text.Json.JsonValueKind.String)
            return null;
        return DateOnly.TryParseExact(prop.GetString(), "yyyy-MM-dd", out var date) ? date : null;
    }

    private static bool IsNullOrUndefined(System.Text.Json.JsonElement element)
        => element.ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined;

    private static System.Text.Json.JsonElement? ReadObject(System.Text.Json.JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == System.Text.Json.JsonValueKind.Object
            ? prop
            : null;

    public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(Guid securityId, CancellationToken ct = default)
        => _eventStore.LoadCorporateActionsAsync(securityId, ct);

    public async Task<PreferredEquityTermsDto?> GetPreferredEquityTermsAsync(Guid securityId, CancellationToken ct = default)
    {
        var projection = await _store.GetProjectionAsync(securityId, ct).ConfigureAwait(false);
        if (projection is null || !SecurityAssetClassCatalog.GetOrDefault(projection.AssetClass).SupportsEquityClassification)
            return null;

        if (!projection.AssetSpecificTerms.TryGetProperty("preferredTerms", out var pt) ||
            IsNullOrUndefined(pt))
            return null;

        var assetSpecific = projection.AssetSpecificTerms;
        var participation = ReadObject(pt, "participationTerms");
        var liquidationPreference = ReadObject(pt, "liquidationPreference");
        // Old rows carry only the retired dividendType; it fills the one dimension it names.
        PreferredDividendDimensions.TryResolve(
            ReadString(pt, "dividendType"),
            ReadString(pt, "dividendCalculation"),
            ReadString(pt, "dividendAccumulation"),
            out var dividend,
            out _);

        return new PreferredEquityTermsDto(
            SecurityId: securityId,
            Classification: SecurityTermReader.ReadEquityClassification(assetSpecific)
                ?? ReadString(pt, "classification"),
            DividendRate: ReadDecimal(pt, "dividendRate"),
            DividendType: dividend.LegacyLabel,
            IsCumulative: ReadBool(pt, "isCumulative") ?? dividend.IsCumulative,
            RedemptionPrice: ReadDecimal(pt, "redemptionPrice"),
            RedemptionDate: ReadDateOnly(pt, "redemptionDate"),
            CallableDate: ReadDateOnly(pt, "callableDate"),
            ParticipatesInCommonDividends: ReadBool(pt, "participatesInCommonDividends") ?? (participation.HasValue ? ReadBool(participation.Value, "participatesInCommonDividends") : null),
            AdditionalDividendThreshold: ReadDecimal(pt, "additionalDividendThreshold") ?? (participation.HasValue ? ReadDecimal(participation.Value, "additionalDividendThreshold") : null),
            LiquidationPreferenceKind: ReadString(pt, "liquidationPreferenceKind") ?? (liquidationPreference.HasValue ? ReadString(liquidationPreference.Value, "kind") : null),
            LiquidationPreferenceMultiple: ReadDecimal(pt, "liquidationPreferenceMultiple") ?? (liquidationPreference.HasValue ? ReadDecimal(liquidationPreference.Value, "multiple") : null),
            Version: projection.Version)
        {
            DividendCalculation = dividend.Calculation,
            DividendAccumulation = dividend.Accumulation
        };
    }

    public async Task<ConvertibleEquityTermsDto?> GetConvertibleEquityTermsAsync(Guid securityId, CancellationToken ct = default)
    {
        var projection = await _store.GetProjectionAsync(securityId, ct).ConfigureAwait(false);
        if (projection is null || !SecurityAssetClassCatalog.GetOrDefault(projection.AssetClass).SupportsEquityClassification)
            return null;

        if (!projection.AssetSpecificTerms.TryGetProperty("convertibleTerms", out var convertibleTermsEl) ||
            IsNullOrUndefined(convertibleTermsEl))
            return null;

        Guid? underlyingId = null;
        if (convertibleTermsEl.TryGetProperty("underlyingSecurityId", out var uidProp) &&
            uidProp.ValueKind == System.Text.Json.JsonValueKind.String &&
            Guid.TryParse(uidProp.GetString(), out var parsedGuid))
        {
            underlyingId = parsedGuid;
        }

        var assetSpecific = projection.AssetSpecificTerms;
        var classification = SecurityTermReader.ReadEquityClassification(assetSpecific);

        return new ConvertibleEquityTermsDto(
            SecurityId: securityId,
            Classification: classification,
            UnderlyingSecurityId: underlyingId,
            ConversionRatio: ReadDecimal(convertibleTermsEl, "conversionRatio"),
            ConversionPrice: ReadDecimal(convertibleTermsEl, "conversionPrice"),
            ConversionStartDate: ReadDateOnly(convertibleTermsEl, "conversionStartDate"),
            ConversionEndDate: ReadDateOnly(convertibleTermsEl, "conversionEndDate"),
            Version: projection.Version);
    }

    private async Task<SecurityProjectionRecord?> TryGetProjectionByIdentifierAsync(
        SecurityIdentifierKind identifierKind,
        string identifierValue,
        string? provider,
        DateTimeOffset asOf,
        bool allowIdentityFallback,
        CancellationToken ct)
    {
        var providerCandidates = BuildLookupCandidates(provider, SecurityIdentifierNormalizer.NormalizeProvider);
        foreach (var valueCandidate in BuildLookupCandidates(identifierValue, value => SecurityIdentifierNormalizer.NormalizeValue(identifierKind, value)).Where(static candidate => candidate is not null))
        {
            foreach (var providerCandidate in providerCandidates)
            {
                var exactProjection = await _store.GetByIdentifierAsync(
                        identifierKind,
                        valueCandidate!,
                        providerCandidate,
                        asOf,
                        includeInactive: true,
                        ct)
                    .ConfigureAwait(false);

                if (exactProjection is not null)
                {
                    return exactProjection;
                }
            }
        }

        var normalizedValue = SecurityIdentifierNormalizer.NormalizeValue(identifierKind, identifierValue);
        if (normalizedValue.Length == 0)
        {
            return null;
        }

        // Canonical claims first: provider is identity only for provider-scoped kinds, so a
        // provider-less lookup finds a ticker a provider ingest mastered. A claim is accepted only
        // when it is unique; an identifier claimed by several securities resolves to none.
        var claims = await _store.FindIdentityClaimsAsync(identifierKind, identifierValue, provider, asOf, ignoreValidityWindow: false, ct)
            .ConfigureAwait(false);
        if (claims.Count > 0)
        {
            return await ProjectionForUniqueClaimAsync(claims, ct).ConfigureAwait(false);
        }

        var normalizedProvider = SecurityIdentifierNormalizer.NormalizeProvider(provider);
        if (normalizedProvider.Length == 0 && !SecurityIdentifierNormalizer.IsProviderScoped(identifierKind))
        {
            normalizedProvider = AnyProvider;
        }

        var universe = await _store.LoadAllAsync(ct).ConfigureAwait(false);
        var asOfMatch = SelectUnique(universe.Where(candidate =>
            MatchesIdentifier(candidate, identifierKind, normalizedValue, normalizedProvider, asOf)));
        if (asOfMatch.Matched || !allowIdentityFallback)
        {
            return asOfMatch.Record;
        }

        // As-of fallback: an identifier row's recorded validity window is frequently its
        // data-entry time rather than the real-world assignment time, so a point-in-time lookup
        // can miss a security whose identity is genuinely stable. When nothing is active at the
        // requested as-of, resolve by identity while ignoring the temporal window. The caller's
        // as-of term rebuild still governs which economic terms are returned, so this only
        // restores identity resolution — it never hands back today's terms under yesterday's
        // identity. Only a UNIQUE claimant is returned: a recycled ticker whose window-free
        // history names several securities must not resolve to whichever loaded first.
        var windowFreeClaims = await _store.FindIdentityClaimsAsync(identifierKind, identifierValue, provider, asOf, ignoreValidityWindow: true, ct)
            .ConfigureAwait(false);
        if (windowFreeClaims.Count > 0)
        {
            return await ProjectionForUniqueClaimAsync(windowFreeClaims, ct).ConfigureAwait(false);
        }

        var identifierKindText = identifierKind.ToString();
        return SelectUnique(universe.Where(candidate =>
            MatchesIdentifierIgnoringWindow(candidate, identifierKind, identifierKindText, normalizedValue, normalizedProvider))).Record;
    }

    /// <summary>Sentinel provider meaning "provider is provenance here; match any".</summary>
    private const string AnyProvider = "\0any-provider";

    private async Task<SecurityProjectionRecord?> ProjectionForUniqueClaimAsync(
        IReadOnlyList<SecurityIdentityClaim> claims, CancellationToken ct)
    {
        var resolution = SecurityCanonicalResolution.FromClaims(claims, activeOnly: false);
        if (resolution.Status != SecurityResolutionStatus.Resolved)
        {
            // Several claimants: prefer the single active one (a recycled ticker), else refuse.
            resolution = SecurityCanonicalResolution.FromClaims(claims, activeOnly: true);
        }

        return resolution is { Status: SecurityResolutionStatus.Resolved, SecurityId: { } securityId }
            ? await _store.GetProjectionAsync(securityId, ct).ConfigureAwait(false)
            : null;
    }

    private static (bool Matched, SecurityProjectionRecord? Record) SelectUnique(IEnumerable<SecurityProjectionRecord> matches)
    {
        var distinct = matches.DistinctBy(static record => record.SecurityId).ToArray();
        if (distinct.Length == 0)
        {
            return (false, null);
        }

        if (distinct.Length == 1)
        {
            return (true, distinct[0]);
        }

        var active = distinct.Where(static record => record.Status == SecurityStatusDto.Active).ToArray();
        return (true, active.Length == 1 ? active[0] : null);
    }

    private static IReadOnlyList<string?> BuildLookupCandidates(string? value, Func<string?, string> normalize)
    {
        var results = new List<string?>(2);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        static void AddCandidate(List<string?> target, HashSet<string> seenValues, string? candidate)
        {
            if (candidate is null)
            {
                if (!seenValues.Contains("<null>"))
                {
                    target.Add(null);
                    seenValues.Add("<null>");
                }

                return;
            }

            if (candidate.Length == 0 || !seenValues.Add(candidate))
            {
                return;
            }

            target.Add(candidate);
        }

        AddCandidate(results, seen, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
        AddCandidate(results, seen, normalize(value));
        return results;
    }

    private static bool MatchesIdentifier(
        SecurityProjectionRecord candidate,
        SecurityIdentifierKind identifierKind,
        string normalizedValue,
        string normalizedProvider,
        DateTimeOffset asOf)
    {
        if (candidate.Identifiers.Any(identifier =>
                identifier.Kind == identifierKind
                && identifier.ValidFrom <= asOf
                && (!identifier.ValidTo.HasValue || identifier.ValidTo.Value > asOf)
                && SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(identifier).Equals(normalizedValue, StringComparison.Ordinal)
                && ProviderMatches(identifier.Provider, identifier.NormalizedProvider, normalizedProvider)))
        {
            return true;
        }

        if (candidate.Aliases.Any(alias =>
                string.Equals(alias.AliasKind, identifierKind.ToString(), StringComparison.OrdinalIgnoreCase)
                && alias.ValidFrom <= asOf
                && (!alias.ValidTo.HasValue || alias.ValidTo.Value > asOf)
                && alias.IsEnabled
                && SecurityIdentifierNormalizer.NormalizeValue(identifierKind, alias.AliasValue).Equals(normalizedValue, StringComparison.Ordinal)
                && ProviderMatches(alias.Provider, normalizedProvider)))
        {
            return true;
        }

        return MatchesLegacyPrimaryIdentifier(
            candidate,
            identifierKind,
            identifierKind.ToString(),
            normalizedValue,
            normalizedProvider);
    }

    private static bool MatchesIdentifierIgnoringWindow(
        SecurityProjectionRecord candidate,
        SecurityIdentifierKind identifierKind,
        string identifierKindText,
        string normalizedValue,
        string normalizedProvider)
    {
        if (candidate.Identifiers.Any(identifier =>
                identifier.Kind == identifierKind
                && SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(identifier).Equals(normalizedValue, StringComparison.Ordinal)
                && ProviderMatches(identifier.Provider, identifier.NormalizedProvider, normalizedProvider)))
        {
            return true;
        }

        if (candidate.Aliases.Any(alias =>
                string.Equals(alias.AliasKind, identifierKindText, StringComparison.OrdinalIgnoreCase)
                && alias.IsEnabled
                && SecurityIdentifierNormalizer.NormalizeValue(identifierKind, alias.AliasValue).Equals(normalizedValue, StringComparison.Ordinal)
                && ProviderMatches(alias.Provider, normalizedProvider)))
        {
            return true;
        }

        return MatchesLegacyPrimaryIdentifier(
            candidate,
            identifierKind,
            identifierKindText,
            normalizedValue,
            normalizedProvider);
    }

    private static bool ProviderMatches(string? provider, string normalizedProvider)
    {
        if (normalizedProvider == AnyProvider)
        {
            return true;
        }

        var candidateProvider = SecurityIdentifierNormalizer.NormalizeProvider(provider);
        return normalizedProvider.Length == 0
            ? candidateProvider.Length == 0
            : candidateProvider.Equals(normalizedProvider, StringComparison.Ordinal);
    }

    private static bool ProviderMatches(string? provider, string? normalizedProvider, string expectedNormalizedProvider)
    {
        if (expectedNormalizedProvider == AnyProvider)
        {
            return true;
        }

        var candidateProvider = string.IsNullOrWhiteSpace(normalizedProvider)
            ? SecurityIdentifierNormalizer.NormalizeProvider(provider)
            : SecurityIdentifierNormalizer.NormalizeProvider(normalizedProvider);
        return expectedNormalizedProvider.Length == 0
            ? candidateProvider.Length == 0
            : candidateProvider.Equals(expectedNormalizedProvider, StringComparison.Ordinal);
    }

    private static bool MatchesLegacyPrimaryIdentifier(
        SecurityProjectionRecord candidate,
        SecurityIdentifierKind identifierKind,
        string identifierKindText,
        string normalizedValue,
        string normalizedProvider)
    {
        if ((normalizedProvider.Length != 0 && normalizedProvider != AnyProvider)
            || !string.Equals(candidate.PrimaryIdentifierKind, identifierKindText, StringComparison.OrdinalIgnoreCase)
            || !SecurityIdentifierNormalizer.NormalizeValue(identifierKind, candidate.PrimaryIdentifierValue)
                .Equals(normalizedValue, StringComparison.Ordinal))
        {
            return false;
        }

        // The denormalized primary fields predate authoritative identifier rows and carry no
        // provider namespace. Use them only for genuinely legacy projections. Once a matching
        // identifier row exists, its provider and validity window must remain authoritative.
        return !candidate.Identifiers.Any(identifier =>
            identifier.Kind == identifierKind
            && SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(identifier)
                .Equals(normalizedValue, StringComparison.Ordinal));
    }

    private static bool HasProfileSearchCriteria(SecuritySearchRequest request)
        => !string.IsNullOrWhiteSpace(request.CustomProfileId)
           || request.ProfileVersion.HasValue
           || !string.IsNullOrWhiteSpace(request.ProfileFieldKey)
           || !string.IsNullOrWhiteSpace(request.ProfileFieldValue);

    private static bool MatchesSearchRequest(SecurityProjectionRecord record, SecuritySearchRequest request, string query)
    {
        if (request.ActiveOnly && record.Status != SecurityStatusDto.Active)
        {
            return false;
        }

        if (!MatchesProfileCriteria(record, request))
        {
            return false;
        }

        return query.Length == 0 || MatchesTextQuery(record, query);
    }

    private static bool MatchesProfileCriteria(SecurityProjectionRecord record, SecuritySearchRequest request)
    {
        if (!IsProfileBacked(record))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.CustomProfileId)
            && !JsonStringEquals(record.AssetSpecificTerms, "customProfileId", request.CustomProfileId))
        {
            return false;
        }

        if (request.ProfileVersion.HasValue
            && (!record.AssetSpecificTerms.TryGetProperty("profileVersion", out var profileVersion)
                || profileVersion.ValueKind != System.Text.Json.JsonValueKind.Number
                || !profileVersion.TryGetInt32(out var version)
                || version != request.ProfileVersion.Value))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.ProfileFieldKey)
            && !TryGetProfileField(record, request.ProfileFieldKey, out _))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.ProfileFieldValue))
        {
            if (string.IsNullOrWhiteSpace(request.ProfileFieldKey))
            {
                return ProfileFieldsContain(record, request.ProfileFieldValue);
            }

            return TryGetProfileField(record, request.ProfileFieldKey, out var profileField)
                   && JsonElementContains(profileField, request.ProfileFieldValue);
        }

        return true;
    }

    private static bool IsProfileBacked(SecurityProjectionRecord record)
        => record.AssetSpecificTerms.ValueKind == System.Text.Json.JsonValueKind.Object
           && record.AssetSpecificTerms.TryGetProperty("customProfileId", out var profileId)
           && profileId.ValueKind == System.Text.Json.JsonValueKind.String
           && !string.IsNullOrWhiteSpace(profileId.GetString());

    private static bool MatchesTextQuery(SecurityProjectionRecord record, string query)
        => Contains(record.DisplayName, query)
           || Contains(record.AssetClass, query)
           || Contains(record.PrimaryIdentifierValue, query)
           || record.Identifiers.Any(identifier => Contains(identifier.Value, query) || Contains(identifier.Kind.ToString(), query))
           || ProfileFieldsContain(record, query);

    private static bool TryGetProfileField(SecurityProjectionRecord record, string fieldKey, out System.Text.Json.JsonElement profileField)
    {
        profileField = default;
        return record.AssetSpecificTerms.ValueKind == System.Text.Json.JsonValueKind.Object
               && record.AssetSpecificTerms.TryGetProperty("profileFields", out var profileFields)
               && profileFields.ValueKind == System.Text.Json.JsonValueKind.Object
               && profileFields.TryGetProperty(fieldKey, out profileField);
    }

    private static bool ProfileFieldsContain(SecurityProjectionRecord record, string value)
    {
        if (record.AssetSpecificTerms.ValueKind != System.Text.Json.JsonValueKind.Object
            || !record.AssetSpecificTerms.TryGetProperty("profileFields", out var profileFields)
            || profileFields.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return false;
        }

        foreach (var field in profileFields.EnumerateObject())
        {
            if (Contains(field.Name, value) || JsonElementContains(field.Value, value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool JsonElementContains(System.Text.Json.JsonElement element, string expected)
        => element.ValueKind switch
        {
            System.Text.Json.JsonValueKind.String => Contains(element.GetString(), expected),
            System.Text.Json.JsonValueKind.Number => Contains(element.GetRawText(), expected),
            System.Text.Json.JsonValueKind.True => Contains("true", expected),
            System.Text.Json.JsonValueKind.False => Contains("false", expected),
            _ => Contains(element.GetRawText(), expected)
        };

    private static bool JsonStringEquals(System.Text.Json.JsonElement element, string propertyName, string expected)
        => element.ValueKind == System.Text.Json.JsonValueKind.Object
           && element.TryGetProperty(propertyName, out var property)
           && property.ValueKind == System.Text.Json.JsonValueKind.String
           && string.Equals(property.GetString(), expected, StringComparison.OrdinalIgnoreCase);

    private static bool Contains(string? value, string expected)
        => !string.IsNullOrWhiteSpace(value)
           && value.Contains(expected, StringComparison.OrdinalIgnoreCase);
}
