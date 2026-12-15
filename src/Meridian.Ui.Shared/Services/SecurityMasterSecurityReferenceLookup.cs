using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Domain;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Adapts Security Master query services to workstation-facing symbol enrichment.
/// </summary>
public sealed class SecurityMasterSecurityReferenceLookup : IBatchSecurityReferenceLookup
{
    private readonly ISecurityMasterQueryService _queryService;

    public SecurityMasterSecurityReferenceLookup(ISecurityMasterQueryService queryService)
    {
        _queryService = queryService ?? throw new ArgumentNullException(nameof(queryService));
    }

    private readonly IReadOnlyDictionary<Guid, SecurityDetailDto?>? _prepared;

    private SecurityMasterSecurityReferenceLookup(
        ISecurityMasterQueryService queryService, IReadOnlyDictionary<Guid, SecurityDetailDto?> prepared)
        : this(queryService) => _prepared = prepared;

    public async Task<ISecurityReferenceLookup> PrepareAsync(IReadOnlyCollection<Guid> securityIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(securityIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(securityIds.Count, ICurrentSecurityBatchReader.MaxBatchSize);
        ct.ThrowIfCancellationRequested();
        if (_queryService is not ICurrentSecurityBatchReader batch || securityIds.Count == 0)
            return this;

        var details = await batch.GetCurrentDetailsAsync(securityIds, ct).ConfigureAwait(false);
        // Include misses so a missing row takes the normal identifier fallback without another ID read.
        var prepared = securityIds.Distinct().ToDictionary(id => id, id => details.GetValueOrDefault(id));
        return new SecurityMasterSecurityReferenceLookup(_queryService, prepared);
    }

    public Task<WorkstationSecurityReference?> GetBySymbolAsync(string symbol, CancellationToken ct = default)
        => GetByCanonicalAsync(
            new SecurityReferenceLookupRequest(
                IdentifierKind: SecurityIdentifierKind.Ticker.ToString(),
                IdentifierValue: symbol,
                Symbol: symbol,
                Source: "symbol"),
            ct);

    public async Task<WorkstationSecurityReference?> GetByCanonicalAsync(
        SecurityReferenceLookupRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var normalizedIdentifierKind = request.IdentifierKind;
        var normalizedIdentifierValue = request.IdentifierValue;
        var normalizedProvider = SecurityIdentifierNormalizer.NormalizeProvider(request.Venue);
        var lookupPath = "none";
        SecurityDetailDto? detail = null;

        if (request.SecurityId is Guid securityId)
        {
            ct.ThrowIfCancellationRequested();
            if (_prepared is null || !_prepared.TryGetValue(securityId, out detail))
                detail = await _queryService.GetByIdAsync(securityId, ct).ConfigureAwait(false);
            if (detail is not null && MatchesRequest(detail, request))
            {
                lookupPath = "security-id";
            }
            else
            {
                detail = null;
            }
        }

        if (detail is null)
        {
            var identifierValue = normalizedIdentifierValue;
            if (string.IsNullOrWhiteSpace(identifierValue))
            {
                identifierValue = string.IsNullOrWhiteSpace(request.Symbol) ? null : request.Symbol;
                if (identifierValue is not null && string.IsNullOrWhiteSpace(normalizedIdentifierKind))
                {
                    normalizedIdentifierKind = SecurityIdentifierKind.Ticker.ToString();
                }
            }

            if (!string.IsNullOrWhiteSpace(identifierValue))
            {
                if (!Enum.TryParse<SecurityIdentifierKind>(normalizedIdentifierKind, ignoreCase: true, out var kind))
                {
                    kind = SecurityIdentifierKind.Ticker;
                }

                detail = await _queryService
                    .GetByIdentifierAsync(kind, identifierValue, request.Venue, ct)
                    .ConfigureAwait(false);

                normalizedIdentifierKind = kind.ToString();
                normalizedIdentifierValue = SecurityIdentifierNormalizer.NormalizeValue(kind, identifierValue);
                lookupPath = request.Venue is null ? "identifier" : "identifier+venue";
            }
        }

        if (detail is null)
        {
            return null;
        }

        var primaryIdentifier = detail.Identifiers
            .FirstOrDefault(static identifier => identifier.IsPrimary)?.Value
            ?? detail.Identifiers.FirstOrDefault()?.Value;

        var inferred = request.SecurityId is null
            && !string.IsNullOrWhiteSpace(request.Symbol)
            && !string.Equals(normalizedIdentifierValue, request.Symbol, StringComparison.OrdinalIgnoreCase);

        var riskCountry = TryGetCommonTermsString(detail.CommonTerms, "countryOfRisk");

        return new WorkstationSecurityReference(
            SecurityId: detail.SecurityId,
            DisplayName: detail.DisplayName,
            AssetClass: detail.AssetClass,
            Currency: detail.Currency,
            Status: detail.Status,
            PrimaryIdentifier: primaryIdentifier,
            SubType: DeriveSubType(detail.AssetClass),
            CoverageStatus: WorkstationSecurityCoverageStatus.Resolved,
            MatchedIdentifierKind: normalizedIdentifierKind,
            MatchedIdentifierValue: normalizedIdentifierValue,
            MatchedProvider: normalizedProvider.Length == 0 ? null : normalizedProvider,
            ResolutionReason: request.Source,
            LookupPath: lookupPath,
            LookupSource: request.Source,
            IsInferredMatch: inferred,
            RiskCountry: riskCountry);
    }

    private static bool MatchesRequest(SecurityDetailDto detail, SecurityReferenceLookupRequest request)
    {
        var requestedSymbol = request.Symbol;
        var requestedIdentifier = request.IdentifierValue;

        if (string.IsNullOrWhiteSpace(requestedSymbol) && string.IsNullOrWhiteSpace(requestedIdentifier))
        {
            return true;
        }

        return detail.Identifiers.Any(identifier =>
            MatchesIdentifier(identifier, requestedSymbol, requestedIdentifier)
            && MatchesVenue(identifier, request.Venue));
    }

    private static bool MatchesIdentifier(
        SecurityIdentifierDto identifier,
        string? requestedSymbol,
        string? requestedIdentifier)
        => (!string.IsNullOrWhiteSpace(requestedSymbol)
            && SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(identifier).Equals(
                SecurityIdentifierNormalizer.NormalizeValue(SecurityIdentifierKind.Ticker, requestedSymbol),
                StringComparison.Ordinal))
           || (!string.IsNullOrWhiteSpace(requestedIdentifier)
               && SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(identifier).Equals(
                   SecurityIdentifierNormalizer.NormalizeValue(identifier.Kind, requestedIdentifier),
                   StringComparison.Ordinal));

    private static bool MatchesVenue(SecurityIdentifierDto identifier, string? requestedVenue)
        => string.IsNullOrWhiteSpace(requestedVenue)
           || string.IsNullOrWhiteSpace(identifier.Provider)
           || SecurityIdentifierNormalizer.GetOrComputeNormalizedProvider(identifier).Equals(
               SecurityIdentifierNormalizer.NormalizeProvider(requestedVenue),
               StringComparison.Ordinal);

    /// <summary>
    /// Attempts to read a string property from a <see cref="System.Text.Json.JsonElement"/>
    /// CommonTerms blob. Returns null if the property is absent, null, or not a string.
    /// </summary>
    internal static string? TryGetCommonTermsString(JsonElement commonTerms, string propertyName)
    {
        if (commonTerms.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!commonTerms.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    /// <summary>
    /// Derives the most likely sub-type from the asset class string without requiring a full
    /// aggregate rebuild. Returns null for asset classes that do not have a unique sub-type
    /// (e.g. Equity, which can be CommonShare, Adr, or ReitShare).
    /// </summary>
    /// <summary>
    /// Workstation sub-type spellings that predate the registry-derived default. Reconciliation
    /// lines and workstation reads carry these exact values, so they stay as declared exceptions
    /// rather than converging on the domain labels ("CorporateBond", "TimeDeposit",
    /// "MoneyMarketFund"). <c>WorkstationSecuritySubTypeCoverageTests</c> pins every catalog
    /// class's derived value, these three included.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> LegacyWorkstationSubTypes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Bond"] = "Bond",
            ["Deposit"] = "Deposit",
            ["MoneyMarketFund"] = "MoneyMarket",
        };

    /// <summary>
    /// Classes whose records carry sub-variants the class name alone cannot pick, so the class
    /// derives no sub-type: an Equity record may be a common share, preferred share, ADR or MLP
    /// unit, and the registry's <c>CommonShare</c> is only the default for a plain equity kind.
    /// Bond, Deposit and MoneyMarketFund are the same situation handled the pre-registry way:
    /// their legacy spellings above are deliberately generic labels rather than the registry's
    /// defaults.
    /// </summary>
    private static readonly IReadOnlySet<string> SubTypeAmbiguousClasses =
        new HashSet<string>(StringComparer.Ordinal) { "Equity" };

    /// <summary>
    /// The workstation sub-type for a canonical asset-class name: the legacy workstation spelling
    /// where one is declared above, null where the class is declared sub-type-ambiguous, else the
    /// asset-class registry's declared sub-type label — so every catalog class resolves or is a
    /// declared exception, instead of the eleven a hand-written switch happened to cover.
    /// A name the registry does not declare (vendor spellings, free text) stays null, as before.
    /// </summary>
    internal static string? DeriveSubType(string? assetClass)
    {
        if (string.IsNullOrWhiteSpace(assetClass) || SubTypeAmbiguousClasses.Contains(assetClass))
        {
            return null;
        }

        if (LegacyWorkstationSubTypes.TryGetValue(assetClass, out var legacySpelling))
        {
            return legacySpelling;
        }

        var descriptor = AssetClassRegistry.tryDescriptorByName(assetClass);
        return descriptor is null ? null : SecurityClassificationModule.subTypeName(descriptor.Value.SubType);
    }
}
