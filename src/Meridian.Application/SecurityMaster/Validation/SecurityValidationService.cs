using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster.Validation;

/// <summary>
/// Validates individual security records and the Security Master universe.
/// </summary>
public interface ISecurityValidationService
{
    Task<SecurityValidationReportDto> ValidateSecurityAsync(Guid securityId, CancellationToken ct = default);
    Task<SecurityValidationReportDto> ValidateUniverseAsync(CancellationToken ct = default);
    SecurityValidationReportDto ValidateRecord(
        SecurityProjectionRecord record,
        IReadOnlyList<SecurityProjectionRecord> universe,
        DateTimeOffset? evaluatedAtUtc = null);
}

/// <summary>
/// Runs record and universe validation using registered asset-class rules and reference evidence.
/// </summary>
public sealed class SecurityValidationService : ISecurityValidationService
{
    private static readonly TimeSpan StaleReferenceDataAge = TimeSpan.FromDays(90);
    private static readonly HashSet<SecurityIdentifierKind> CanonicalDuplicateIdentifierKinds =
    [
        SecurityIdentifierKind.Cusip,
        SecurityIdentifierKind.Isin,
        SecurityIdentifierKind.Sedol,
        SecurityIdentifierKind.Figi,
        SecurityIdentifierKind.OccOptionSymbol,
        SecurityIdentifierKind.InternalCode,
        SecurityIdentifierKind.PermId,
        SecurityIdentifierKind.Bbgid,
        SecurityIdentifierKind.Wkn,
        SecurityIdentifierKind.Valoren,
        SecurityIdentifierKind.PermTicker,
        SecurityIdentifierKind.Ric,
        // A UTI names exactly one reported trade. UPI and RED codes are shared reference data and
        // deliberately stay out (SecurityIdentifierNormalizer.IsSharedReferenceKind).
        SecurityIdentifierKind.Uti
    ];

    private readonly ISecurityMasterStore _store;
    private readonly AssetClassValidatorRegistry _assetClassValidators;
    private readonly IOperatorOverridesStore? _operatorOverridesStore;

    public SecurityValidationService(
        ISecurityMasterStore store,
        AssetClassValidatorRegistry assetClassValidators,
        IOperatorOverridesStore? operatorOverridesStore = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _assetClassValidators = assetClassValidators ?? throw new ArgumentNullException(nameof(assetClassValidators));
        _operatorOverridesStore = operatorOverridesStore;
    }

    public async Task<SecurityValidationReportDto> ValidateSecurityAsync(Guid securityId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var record = await _store.GetProjectionAsync(securityId, ct).ConfigureAwait(false);
        if (record is null)
        {
            return BuildReport(
                securityId,
                "Security",
                DateTimeOffset.UtcNow,
                [
                    SecurityValidationIssueFactory.Create(
                        SecurityValidationSeverityDto.Critical,
                        "SM_SECURITY_NOT_FOUND",
                        "Security Master record was not found",
                        $"Security '{securityId}' was not found in the Security Master projection.",
                        ["securityId"],
                        "Refresh the projection or create the missing Security Master record before downstream use.")
                ]);
        }

        var evaluatedAt = DateTimeOffset.UtcNow;
        var duplicateCandidates = await LoadDuplicateCandidatesAsync(record, evaluatedAt, ct).ConfigureAwait(false);
        var issues = ValidateRecord(record, duplicateCandidates, evaluatedAt).Issues.ToList();
        issues.AddRange(await ValidateOperatorOverridesAsync(securityId, ct).ConfigureAwait(false));

        return BuildReport(record.SecurityId, "Security", evaluatedAt, issues);
    }

    /// <summary>
    /// Loads the other securities that could share one of <paramref name="record"/>'s active duplicate-checked
    /// identifiers, whatever their validity window. <see cref="ValidateCrossRecordDuplicates"/> is the only rule
    /// that reads other records and still applies its own key and window tests, so this set gives the same report
    /// as the whole universe. It runs once per posted fill and reconciliation line, so it must not load everything.
    /// </summary>
    private async Task<IReadOnlyList<SecurityProjectionRecord>> LoadDuplicateCandidatesAsync(
        SecurityProjectionRecord record, DateTimeOffset evaluatedAtUtc, CancellationToken ct)
    {
        var identifiers = record.Identifiers
            .Where(identifier => IsDuplicateChecked(identifier.Kind) && IsActive(identifier, evaluatedAtUtc))
            .ToArray();
        if (identifiers.Length == 0)
        {
            return [];
        }

        // The candidate lookup skips values that normalize to nothing, but the duplicate rule compares them.
        if (identifiers.Any(static identifier => SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(identifier).Length == 0))
        {
            return await _store.LoadAllAsync(ct).ConfigureAwait(false);
        }

        return await _store.FindIdentifierCandidatesAsync(identifiers, [record.SecurityId], ct).ConfigureAwait(false);
    }

    private static bool IsDuplicateChecked(SecurityIdentifierKind kind)
        => kind == SecurityIdentifierKind.ProviderSymbol || CanonicalDuplicateIdentifierKinds.Contains(kind);

    public async Task<SecurityValidationReportDto> ValidateUniverseAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var universe = await _store.LoadAllAsync(ct).ConfigureAwait(false);
        var evaluatedAtUtc = DateTimeOffset.UtcNow;
        var issues = new List<SecurityValidationIssueDto>();

        foreach (var record in universe.OrderBy(static record => record.SecurityId))
        {
            ct.ThrowIfCancellationRequested();
            issues.AddRange(ValidateRecord(record, universe, evaluatedAtUtc).Issues);
            issues.AddRange(await ValidateOperatorOverridesAsync(record.SecurityId, ct).ConfigureAwait(false));
        }

        return BuildReport(null, "Universe", evaluatedAtUtc, issues);
    }

    public SecurityValidationReportDto ValidateRecord(
        SecurityProjectionRecord record,
        IReadOnlyList<SecurityProjectionRecord> universe,
        DateTimeOffset? evaluatedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(universe);

        var evaluatedAt = evaluatedAtUtc ?? DateTimeOffset.UtcNow;
        var issues = new List<SecurityValidationIssueDto>();

        issues.AddRange(ValidateCommonRecordShape(record, evaluatedAt));
        issues.AddRange(ValidateSchemaCompatibility(record));
        issues.AddRange(ValidateIdentifiers(record, universe, evaluatedAt));
        issues.AddRange(ValidateProvenance(record, evaluatedAt));
        issues.AddRange(ValidateValuationAndAccountingMetadata(record));
        issues.AddRange(ValidateCurrencyCodes(record));

        if (_assetClassValidators.TryGetValidator(record.AssetClass, out var assetClassValidator))
        {
            // The class rules read the terms at the class's current terms version (ADR-024), the way
            // every decoder does; the schema and format rules above, and the terms-version notice,
            // judge the stored payload. Identity steps keep the record as it is.
            var termsRecord = SecurityAssetClassTermsUpgrader.TryUpgradeForRead(record.AssetClass, record.AssetSpecificTerms, out var upgradedTerms)
                ? record with { AssetSpecificTerms = upgradedTerms }
                : record;
            issues.AddRange(assetClassValidator.Validate(new SecurityValidationContext(termsRecord, evaluatedAt)));
        }
        else
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_ASSET_CLASS_UNSUPPORTED",
                "Security asset class is unsupported",
                $"Asset class '{record.AssetClass}' is not registered in the Security Master validator registry.",
                ["assetClass"],
                $"Register an asset-class validator or map the record to one of: {string.Join(", ", _assetClassValidators.SupportedAssetClasses.Order())}."));
        }

        return BuildReport(record.SecurityId, "Security", evaluatedAt, issues);
    }

    private static IReadOnlyList<SecurityValidationIssueDto> ValidateCommonRecordShape(
        SecurityProjectionRecord record,
        DateTimeOffset evaluatedAtUtc)
    {
        var issues = new List<SecurityValidationIssueDto>();

        if (string.IsNullOrWhiteSpace(record.DisplayName))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_DISPLAY_NAME_REQUIRED",
                "Display name is missing",
                "Security Master records must include a display name for operator review and report evidence.",
                ["displayName", "commonTerms.displayName"],
                "Populate the canonical display name from the winning source system."));
        }

        if (string.IsNullOrWhiteSpace(record.Currency))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_CURRENCY_REQUIRED",
                "Currency is missing",
                "Security Master records must include a currency for valuation, ledger, and reporting workflows.",
                ["currency", "commonTerms.currency"],
                "Populate the instrument currency using the winning source system."));
        }

        if (record.EffectiveTo is { } effectiveTo && effectiveTo <= record.EffectiveFrom)
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_EFFECTIVE_WINDOW_INVALID",
                "Effective-date window is invalid",
                "Security Master EffectiveTo must be later than EffectiveFrom when present.",
                ["effectiveFrom", "effectiveTo"],
                "Correct the effective-dated record window before downstream workflows consume the record."));
        }

        if (record.Status == SecurityStatusDto.Active
            && record.EffectiveTo.HasValue
            && record.EffectiveTo.Value <= evaluatedAtUtc)
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Warning,
                "SM_ACTIVE_RECORD_EXPIRED",
                "Active record has already expired",
                "The record is marked Active even though its EffectiveTo timestamp has passed.",
                ["status", "effectiveTo"],
                "Deactivate the record or extend the effective window with an audited amendment."));
        }

        return issues;
    }

    private static IReadOnlyList<SecurityValidationIssueDto> ValidateSchemaCompatibility(SecurityProjectionRecord record)
    {
        var issues = new List<SecurityValidationIssueDto>();
        if (!TryGetJsonInt(record.AssetSpecificTerms, "schemaVersion", out var schemaVersion))
        {
            issues.Add(record.AssetSpecificTerms.ValueKind == JsonValueKind.Object
                && !record.AssetSpecificTerms.TryGetProperty("schemaVersion", out _)
                ? SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Warning,
                    "SM_ASSET_SPECIFIC_SCHEMA_VERSION_MISSING",
                    "Asset-specific schema version is missing",
                    "Asset-specific Security Master payloads should carry schemaVersion so compatibility adapters can distinguish legacy terms from newer payload families.",
                    ["assetSpecificTerms.schemaVersion"],
                    $"Stamp assetSpecificTerms.schemaVersion with {SecurityMasterSchemaVersions.LegacyAssetSpecificTerms} when persisting legacy asset-specific payloads.")
                : SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Error,
                    "SM_ASSET_SPECIFIC_SCHEMA_VERSION_INVALID",
                    "Asset-specific schema version is invalid",
                    "assetSpecificTerms.schemaVersion must be an integer so the workstation can apply compatibility-safe deserialization rules.",
                    ["assetSpecificTerms.schemaVersion"],
                    $"Persist assetSpecificTerms.schemaVersion as integer version {SecurityMasterSchemaVersions.LegacyAssetSpecificTerms}."));
            return issues;
        }

        var isProfileBackedRecord = IsProfileBackedRecord(record);
        var isSupportedSchemaVersion = SecurityMasterSchemaVersions.IsAcceptedAssetSpecificTermsVersion(
            schemaVersion, isProfileBackedRecord);
        if (!isSupportedSchemaVersion)
        {
            var supportedVersions = SecurityMasterSchemaVersions.DescribeAcceptedAssetSpecificTermsVersions(
                isProfileBackedRecord);
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_ASSET_SPECIFIC_SCHEMA_VERSION_UNSUPPORTED",
                "Asset-specific schema version is unsupported",
                $"assetSpecificTerms.schemaVersion '{schemaVersion}' is not supported by the current Security Master compatibility adapter for asset class '{record.AssetClass}'.",
                ["assetSpecificTerms.schemaVersion", "assetClass"],
                $"Migrate the payload to schema version {supportedVersions} or extend the compatibility adapter before this record is used downstream."));
        }

        issues.AddRange(ValidateTermsFormat(record));
        issues.AddRange(ValidateAssetClassTermsVersion(record));
        return issues;
    }

    /// <summary>
    /// Every terms payload must declare its family (<see cref="SecurityTermsEnvelope.FormatKey"/>) so
    /// readers never classify it by shape (ADR-024). A missing tag is an error: live readers refuse an
    /// untagged payload, the projection store refuses to persist it, and migration 068's constraint
    /// refuses it in storage (amendment 2026-11-13 step 5). A declared tag this node does not know is
    /// an error, because the projection store refuses to persist it.
    /// </summary>
    private static IReadOnlyList<SecurityValidationIssueDto> ValidateTermsFormat(SecurityProjectionRecord record)
    {
        if (record.AssetSpecificTerms.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var declared = SecurityTermsEnvelope.GetDeclaredFormat(record.AssetSpecificTerms);
        if (declared is null)
        {
            return
            [
                SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Error,
                    "SM_ASSET_SPECIFIC_TERMS_FORMAT_MISSING",
                    "Asset-specific terms format is missing",
                    $"assetSpecificTerms.{SecurityTermsEnvelope.FormatKey} is absent; this node no longer infers the payload family by shape, so readers and the projection store refuse the payload.",
                    [$"assetSpecificTerms.{SecurityTermsEnvelope.FormatKey}"],
                    $"Re-persist the payload through a writer that declares {SecurityTermsEnvelope.FormatKey} as '{SecurityTermsFormats.Flat}' or '{SecurityTermsFormats.CustomProfile}' (SecurityTermsEnvelope.StampDeclaredFormat or StampFlat; '{SecurityTermsFormats.Economic}' is not accepted on writes), or apply migration 068 to stored rows.")
            ];
        }

        if (!SecurityTermsFormats.IsKnown(declared))
        {
            return
            [
                SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Error,
                    "SM_ASSET_SPECIFIC_TERMS_FORMAT_UNKNOWN",
                    "Asset-specific terms format is unknown",
                    $"assetSpecificTerms.{SecurityTermsEnvelope.FormatKey} '{declared}' is not a terms format this node understands; the projection store refuses to persist it.",
                    [$"assetSpecificTerms.{SecurityTermsEnvelope.FormatKey}"],
                    $"Declare {SecurityTermsEnvelope.FormatKey} as '{SecurityTermsFormats.Flat}' or '{SecurityTermsFormats.CustomProfile}' (SecurityTermsEnvelope.StampDeclaredFormat or StampFlat; '{SecurityTermsFormats.Economic}' is not accepted on writes), or upgrade this node before the record is used downstream.")
            ];
        }

        return [];
    }

    /// <summary>
    /// An informational notice for a flat payload stamped (or, unstamped, read as) below its class's
    /// S2 document stamp: the decoded held terms floored at the descriptor's stamp floor. The
    /// upgrader still owns the valid flat-codec domain and transform execution; a raised write
    /// ceiling alone does not make an undeclared document behind. This notice never blocks.
    /// </summary>
    private static IReadOnlyList<SecurityValidationIssueDto> ValidateAssetClassTermsVersion(SecurityProjectionRecord record)
    {
        if (!SecurityAssetClassTermsUpgrader.TryGetPendingUpgrade(
                record.AssetClass,
                record.AssetSpecificTerms,
                out var declared,
                out _))
        {
            return [];
        }
        var current = SecurityTermsEnvelope.GetDocumentStampVersion(record.AssetClass, record.AssetSpecificTerms);
        if (declared >= current)
            return [];

        var key = SecurityTermsEnvelope.AssetClassTermsVersionKey;
        var stamped = record.AssetSpecificTerms.TryGetProperty(key, out var stamp)
                      && stamp.ValueKind == JsonValueKind.Number
                      && stamp.TryGetInt32(out _);
        var reading = $"the payload is read through the class's upgrade steps from version {declared} to {current}.";
        var message = stamped
            ? $"assetSpecificTerms.{key} is {declared}, but asset class '{record.AssetClass}' is at terms version {current}; {reading}"
            : $"assetSpecificTerms.{key} is absent or not an integer, so the payload reads as version {declared}, but asset class '{record.AssetClass}' is at terms version {current}; {reading}";

        return
        [
            SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Info,
                "SM_ASSET_CLASS_TERMS_VERSION_BEHIND",
                "Asset-class terms version is behind the current contract",
                message,
                [$"assetSpecificTerms.{key}"],
                $"No action is needed to read the record. A governed amendment, or any writer that stamps {key} = {current} (SecurityTermsEnvelope.StampFlat), clears this notice.")
        ];
    }

    private static bool IsProfileBackedRecord(SecurityProjectionRecord record)
        => SecurityAssetClassCatalog.GetOrDefault(record.AssetClass).RequiresProfileReference
           || (record.AssetSpecificTerms.ValueKind == JsonValueKind.Object
               && record.AssetSpecificTerms.TryGetProperty("customProfileId", out var customProfileId)
               && customProfileId.ValueKind == JsonValueKind.String
               && !string.IsNullOrWhiteSpace(customProfileId.GetString()));

    private static IReadOnlyList<SecurityValidationIssueDto> ValidateIdentifiers(
        SecurityProjectionRecord record,
        IReadOnlyList<SecurityProjectionRecord> universe,
        DateTimeOffset evaluatedAtUtc)
    {
        var issues = new List<SecurityValidationIssueDto>();
        foreach (var identifier in record.Identifiers)
        {
            if (identifier.ValidTo is { } validTo && validTo <= identifier.ValidFrom)
            {
                issues.Add(SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Error,
                    "SM_IDENTIFIER_EFFECTIVE_WINDOW_INVALID",
                    "Identifier effective-date window is invalid",
                    $"{identifier.Kind} '{identifier.Value}' expires on or before it becomes effective.",
                    [$"identifiers.{identifier.Kind}.validFrom", $"identifiers.{identifier.Kind}.validTo"],
                    "Correct the identifier effective-date range before downstream workflows consume the record."));
            }
        }

        var activeIdentifiers = record.Identifiers
            .Where(identifier => IsActive(identifier, evaluatedAtUtc))
            .ToArray();
        var activePrimaryIdentifiers = activeIdentifiers
            .Where(static identifier => identifier.IsPrimary)
            .ToArray();

        if (activeIdentifiers.Length == 0)
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_IDENTIFIER_MISSING",
                "Active identifier is missing",
                "Security Master records must have at least one active identifier for deterministic resolution.",
                ["identifiers"],
                "Attach a canonical identifier such as ISIN, CUSIP, FIGI, provider symbol, or InternalCode."));
        }

        var primaryCount = activePrimaryIdentifiers.Length;
        if (primaryCount == 0)
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_PRIMARY_IDENTIFIER_MISSING",
                "Primary identifier is missing",
                "Security Master records must have exactly one active primary identifier.",
                ["identifiers.isPrimary"],
                "Mark the deterministic canonical identifier as primary."));
        }
        else if (primaryCount > 1)
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_PRIMARY_IDENTIFIER_AMBIGUOUS",
                "Primary identifier is ambiguous",
                "Security Master records must not have more than one active primary identifier.",
                ["identifiers.isPrimary"],
                "Retain exactly one primary identifier and expire or demote the others."));
        }

        issues.AddRange(ValidatePrimaryIdentifierProjection(record, activePrimaryIdentifiers));

        // Provider only distinguishes ProviderSymbol identities; canonical identifiers (ISIN,
        // FIGI, RIC, ...) are provider-independent, so a repeated canonical value must collide
        // even when the duplicate rows carry different provider annotations. Keep this consistent
        // with cross-record duplicate detection below.
        var duplicateInRecord = activeIdentifiers
            .GroupBy(
                static identifier => IdentifierKey(
                    identifier,
                    includeProvider: identifier.Kind == SecurityIdentifierKind.ProviderSymbol),
                StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(static group => group.Count() > 1);
        if (duplicateInRecord is not null)
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_IDENTIFIER_DUPLICATE_ACTIVE",
                "Duplicate active identifier exists on the record",
                $"The record contains duplicate active identifier '{duplicateInRecord.Key}'.",
                ["identifiers"],
                "Expire duplicate identifiers or consolidate them into a single active identifier."));
        }

        foreach (var identifier in activeIdentifiers)
        {
            if (identifier.Kind == SecurityIdentifierKind.ProviderSymbol
                && string.IsNullOrWhiteSpace(identifier.Provider))
            {
                issues.Add(SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Error,
                    "SM_PROVIDER_SYMBOL_PROVIDER_REQUIRED",
                    "Provider symbol is missing its provider",
                    "ProviderSymbol identifiers must keep the raw provider namespace separate from canonical security identity.",
                    [$"identifiers.{identifier.Kind}"],
                    "Set the provider name on the ProviderSymbol identifier."));
            }

            if (identifier.Kind == SecurityIdentifierKind.OccOptionSymbol
                && !SecurityAssetClassCatalog.GetOrDefault(record.AssetClass).UsesOccOptionSymbols)
            {
                issues.Add(SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Warning,
                    "SM_OCC_SYMBOL_ASSET_CLASS_MISMATCH",
                    "OCC option symbol is attached to a non-option security",
                    $"Identifier '{identifier.Value}' uses OCC option syntax but the record asset class is '{record.AssetClass}'.",
                    [$"identifiers.{identifier.Kind}", "assetClass"],
                    "Move the OCC symbol to the listed option or warrant contract, or replace it with the canonical identifier for this asset class."));
            }

            if (!SecurityAssetClassCatalog.MayCarryIdentifierKind(record.AssetClass, identifier.Kind))
            {
                issues.Add(SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Warning,
                    "SM_REGULATORY_IDENTIFIER_ASSET_CLASS_MISMATCH",
                    "Regulatory derivatives identifier is attached to an asset class that does not report it",
                    $"{identifier.Kind} '{identifier.Value}' is a regulatory derivatives-reporting identifier, but the record asset class is '{record.AssetClass}'. Permitted classes: {string.Join(", ", (SecurityAssetClassCatalog.GetPermittedAssetClasses(identifier.Kind) ?? new HashSet<string>()).Order(StringComparer.Ordinal))}.",
                    [$"identifiers.{identifier.Kind}", "assetClass"],
                    "Move the identifier to the OTC derivative contract it reports, or record it as an alias with an explanatory reason."));
            }

            if (identifier.IsPrimary && SecurityIdentifierNormalizer.IsSharedReferenceKind(identifier.Kind))
            {
                issues.Add(SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Error,
                    "SM_SHARED_IDENTIFIER_NOT_PRIMARY",
                    "Shared reference identifier cannot be the primary identifier",
                    $"{identifier.Kind} '{identifier.Value}' names a product or reference entity shared by many contracts, so it cannot identify this record uniquely.",
                    [$"identifiers.{identifier.Kind}", "identifiers.isPrimary"],
                    "Mark a contract-level identifier (UTI, internal code or provider symbol) as primary and keep the UPI/RED code as a secondary identifier."));
            }

            if (!SecurityIdentifierNormalizer.TryValidateFormat(identifier.Kind, identifier.Value, out var formatMessage))
            {
                issues.Add(SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Error,
                    "SM_IDENTIFIER_FORMAT_INVALID",
                    "Identifier format is invalid",
                    $"{identifier.Kind} '{identifier.Value}' is invalid. {formatMessage}",
                    [$"identifiers.{identifier.Kind}"],
                    "Correct the identifier value or move the raw vendor token into an alias/provider-mapping field."));
            }

            var normalizedValue = SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(identifier);
            if (RequiresCanonicalNormalizationWarning(identifier.Kind)
                && !string.Equals(identifier.Value, normalizedValue, StringComparison.Ordinal))
            {
                issues.Add(SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Warning,
                    "SM_IDENTIFIER_NORMALIZATION_RECOMMENDED",
                    "Identifier should use its canonical normalized form",
                    $"{identifier.Kind} '{identifier.Value}' normalizes to '{normalizedValue}'.",
                    [$"identifiers.{identifier.Kind}"],
                    "Preserve the raw vendor string in provenance or aliases, but store the canonical comparable code on the active identifier."));
            }
        }

        issues.AddRange(ValidateCrossRecordDuplicates(record, universe, activeIdentifiers, evaluatedAtUtc));
        return issues;
    }

    private static IReadOnlyList<SecurityValidationIssueDto> ValidatePrimaryIdentifierProjection(
        SecurityProjectionRecord record,
        IReadOnlyList<SecurityIdentifierDto> activePrimaryIdentifiers)
    {
        var issues = new List<SecurityValidationIssueDto>();
        if (string.IsNullOrWhiteSpace(record.PrimaryIdentifierKind)
            || string.IsNullOrWhiteSpace(record.PrimaryIdentifierValue))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_PRIMARY_IDENTIFIER_PROJECTION_MISSING",
                "Projection primary identifier is missing",
                "The denormalized Security Master projection must carry primary identifier kind and value so search, resolution, and UI summaries remain deterministic.",
                ["primaryIdentifierKind", "primaryIdentifierValue", "identifiers.isPrimary"],
                "Rebuild the projection from the winning active primary identifier before downstream workflows consume this record."));
            return issues;
        }

        if (activePrimaryIdentifiers.Count != 1)
        {
            return issues;
        }

        var activePrimaryIdentifier = activePrimaryIdentifiers[0];
        if (!Enum.TryParse<SecurityIdentifierKind>(record.PrimaryIdentifierKind, ignoreCase: true, out var projectionKind))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_PRIMARY_IDENTIFIER_KIND_INVALID",
                "Projection primary identifier kind is invalid",
                $"Projection primary identifier kind '{record.PrimaryIdentifierKind}' is not a supported SecurityIdentifierKind.",
                ["primaryIdentifierKind"],
                "Rebuild the projection using a supported primary identifier kind from the active identifier set."));
            return issues;
        }

        var projectionNormalizedValue = SecurityIdentifierNormalizer.NormalizeValue(projectionKind, record.PrimaryIdentifierValue);
        var activeNormalizedValue = SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(activePrimaryIdentifier);
        if (projectionKind != activePrimaryIdentifier.Kind
            || !projectionNormalizedValue.Equals(activeNormalizedValue, StringComparison.Ordinal))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_PRIMARY_IDENTIFIER_PROJECTION_MISMATCH",
                "Projection primary identifier is out of sync",
                $"Projection primary identifier '{record.PrimaryIdentifierKind}:{record.PrimaryIdentifierValue}' does not match the active primary identifier '{activePrimaryIdentifier.Kind}:{activePrimaryIdentifier.Value}'.",
                ["primaryIdentifierKind", "primaryIdentifierValue", "identifiers.isPrimary"],
                "Rebuild the projection or correct the active primary identifier so identifier resolution and UI summaries stay aligned."));
        }

        return issues;
    }

    private static IReadOnlyList<SecurityValidationIssueDto> ValidateCrossRecordDuplicates(
        SecurityProjectionRecord record,
        IReadOnlyList<SecurityProjectionRecord> universe,
        IReadOnlyList<SecurityIdentifierDto> activeIdentifiers,
        DateTimeOffset evaluatedAtUtc)
    {
        var issues = new List<SecurityValidationIssueDto>();
        foreach (var identifier in activeIdentifiers.OrderBy(static id => id.Kind).ThenBy(static id => id.Value, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsDuplicateChecked(identifier.Kind))
            {
                continue;
            }

            var isProviderSymbol = identifier.Kind == SecurityIdentifierKind.ProviderSymbol;
            var includeProvider = isProviderSymbol;
            var key = IdentifierKey(identifier, includeProvider);
            var conflicts = universe
                .Where(candidate => candidate.SecurityId != record.SecurityId)
                .Where(candidate => candidate.Identifiers.Any(other =>
                    IsActive(other, evaluatedAtUtc)
                    && IdentifierKey(other, includeProvider).Equals(key, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(static candidate => candidate.SecurityId)
                .ToArray();

            if (conflicts.Length == 0)
            {
                continue;
            }

            var evidenceLinks = conflicts
                .Select(conflict => new SecurityEvidenceLinkDto(
                    EvidenceKind: "SecurityMasterRecord",
                    EvidenceId: conflict.SecurityId.ToString(),
                    Route: UiApiRoutes.SecurityMasterById.Replace("{securityId:guid}", conflict.SecurityId.ToString(), StringComparison.Ordinal),
                    Summary: $"{conflict.DisplayName} ({conflict.AssetClass})"))
                .ToArray();

            issues.Add(SecurityValidationIssueFactory.Create(
                isProviderSymbol ? SecurityValidationSeverityDto.Error : SecurityValidationSeverityDto.Critical,
                isProviderSymbol ? "SM_PROVIDER_SYMBOL_CONFLICT" : "SM_DUPLICATE_CANONICAL_IDENTIFIER",
                isProviderSymbol ? "Provider symbol maps to multiple securities" : "Canonical identifier maps to multiple securities",
                isProviderSymbol
                    ? $"Provider symbol '{identifier.Value}' for provider '{identifier.Provider}' is assigned to more than one SecurityId."
                    : $"{identifier.Kind} '{identifier.Value}' is assigned to more than one SecurityId.",
                [$"identifiers.{identifier.Kind}"],
                isProviderSymbol
                    ? "Resolve the provider symbol mapping before reconciliation, execution, or lot import consumes this identifier."
                    : "Merge duplicate instruments or expire the losing identifier before downstream workflows consume this record.",
                evidenceLinks));
        }

        return issues;
    }

    private static IReadOnlyList<SecurityValidationIssueDto> ValidateProvenance(
        SecurityProjectionRecord record,
        DateTimeOffset evaluatedAtUtc)
    {
        var issues = new List<SecurityValidationIssueDto>();

        var sourceSystem = TryGetJsonString(record.Provenance, "sourceSystem");
        if (string.IsNullOrWhiteSpace(sourceSystem))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_PROVENANCE_SOURCE_REQUIRED",
                "Source system is missing",
                "Security Master records must identify the source system that supplied the winning terms.",
                ["provenance.sourceSystem"],
                "Populate provenance.sourceSystem from the source adapter or operator override workflow."));
        }

        if (string.IsNullOrWhiteSpace(TryGetJsonString(record.Provenance, "updatedBy")))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_PROVENANCE_UPDATED_BY_REQUIRED",
                "Provenance actor is missing",
                "Security Master records must identify the actor or service that last updated the winning terms.",
                ["provenance.updatedBy"],
                "Populate provenance.updatedBy from the source adapter or operator override workflow."));
        }

        if (!TryGetJsonDateTimeOffset(record.Provenance, "asOf", out var asOf))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_PROVENANCE_ASOF_REQUIRED",
                "Provenance as-of timestamp is missing",
                "Security Master records must include the source as-of timestamp used to judge stale reference data.",
                ["provenance.asOf"],
                "Populate provenance.asOf with the source data timestamp."));
        }
        else if (evaluatedAtUtc - asOf > StaleReferenceDataAge)
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Warning,
                "SM_REFERENCE_DATA_STALE",
                "Reference data is stale",
                $"The winning reference data is older than {StaleReferenceDataAge.TotalDays:0} days.",
                ["provenance.asOf"],
                "Refresh the record from the winning source system or record an audited exception."));
        }

        return issues;
    }

    /// <summary>
    /// Top-level term keys that hold a currency code wherever a class's schema declares them (FX and
    /// NDF pairs, NDF settlement, a fund's NAV currency).
    /// </summary>
    private static readonly string[] CurrencyTermKeys = ["baseCurrency", "quoteCurrency", "settlementCurrency", "navCurrency"];

    /// <summary>Pair keys a class may declare as asset tickers instead of currencies.</summary>
    private static readonly string[] PairTermKeys = ["baseCurrency", "quoteCurrency"];

    /// <summary>
    /// Reports currency codes that are not ISO 4217 (or an accepted market extension) as a Warning,
    /// so existing records can be counted before the check blocks anything. A blank record currency
    /// is <c>SM_CURRENCY_REQUIRED</c>'s job and is not reported here.
    /// </summary>
    private static IReadOnlyList<SecurityValidationIssueDto> ValidateCurrencyCodes(SecurityProjectionRecord record)
    {
        var affected = new List<string>();
        if (!string.IsNullOrWhiteSpace(record.Currency) && !Iso4217Currencies.IsRecognized(record.Currency))
        {
            affected.Add("currency");
        }

        var terms = record.AssetSpecificTerms;
        var pairsAreTickers = SecurityAssetClassCatalog.TryGet(record.AssetClass, out var descriptor) && descriptor.PairCurrenciesAreAssetTickers;
        foreach (var field in CurrencyTermKeys)
        {
            if (SecurityAssetTermsSchema.Field(record.AssetClass, field) is null
                || (pairsAreTickers && PairTermKeys.Contains(field, StringComparer.Ordinal)))
            {
                continue;
            }

            if (JsonValidationReader.TryGetAssetTermString(terms, field, record.AssetClass, out var code)
                && !Iso4217Currencies.IsRecognized(code))
            {
                affected.Add($"assetSpecificTerms.{field}");
            }
        }

        // Array elements that declare a currency (swap legs) are checked through the schema too.
        foreach (var arrayField in SecurityAssetTermsSchema.Fields(record.AssetClass)
                     .Where(static field => field.Type == SecurityAssetTermFieldType.Array))
        {
            if (!SecurityAssetTermsSchema.ElementFields(record.AssetClass, arrayField.Key)
                    .Any(static element => element.Key.Equals("currency", StringComparison.OrdinalIgnoreCase))
                || !JsonValidationReader.TryGetAssetTermProperty(terms, arrayField.Key, record.AssetClass, out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var index = 0;
            foreach (var item in items.EnumerateArray())
            {
                if (JsonValidationReader.TryGetElementTermProperty(item, record.AssetClass, arrayField.Key, "currency", out var currency)
                    && JsonValidationReader.HasNonBlankString(currency)
                    && !Iso4217Currencies.IsRecognized(currency.GetString()))
                {
                    affected.Add($"assetSpecificTerms.{arrayField.Key}.{index}.currency");
                }

                index++;
            }
        }

        return affected.Count == 0
            ? []
            : [SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Warning,
                "SM_CURRENCY_NOT_ISO4217",
                "Currency code is not ISO 4217",
                "One or more currency codes are not current ISO 4217 codes (or an accepted market code such as CNH or GBX); codes are compared exactly, so lowercase or padded codes are reported too.",
                affected,
                "Correct the currency to its ISO 4217 code through a governed amendment.")];
    }

    private static IReadOnlyList<SecurityValidationIssueDto> ValidateValuationAndAccountingMetadata(SecurityProjectionRecord record)
    {
        var issues = new List<SecurityValidationIssueDto>();

        if (!HasPricingSource(record))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Warning,
                "SM_PRICING_SOURCE_MISSING",
                "Pricing source is missing",
                "The record does not identify a pricing or valuation source for marks, valuation, and report-pack evidence.",
                ["commonTerms.pricingSource", "assetSpecificTerms.pricingSource", "assetSpecificTerms.valuationProfile.pricingSource"],
                "Attach a pricing source or valuation profile before using the record for governed valuation outputs."));
        }

        if (!HasAccountingClassification(record))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Warning,
                "SM_ACCOUNTING_CLASSIFICATION_MISSING",
                "Accounting classification is missing",
                "The record does not expose an accounting classification for ledger posting and report grouping.",
                ["commonTerms.accountingClassification", "assetSpecificTerms.accountingClassification", "assetSpecificTerms.classification"],
                "Attach the ledger/reporting accounting classification before journal generation relies on the record."));
        }

        return issues;
    }

    private async Task<IReadOnlyList<SecurityValidationIssueDto>> ValidateOperatorOverridesAsync(
        Guid securityId,
        CancellationToken ct)
    {
        if (_operatorOverridesStore is null)
        {
            return [];
        }

        var overrides = await _operatorOverridesStore.GetAsync(securityId, ct).ConfigureAwait(false);
        if (overrides is null || overrides.Values.Count == 0)
        {
            return [];
        }

        var issues = new List<SecurityValidationIssueDto>();
        if (overrides.ApprovalStatus != SecurityOverrideApprovalStatusDto.Approved)
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_OVERRIDE_APPROVAL_REQUIRED",
                "Operator override requires approval",
                "The record has operator override values that are not approved for governed run, ledger, reconciliation, or report-pack use.",
                ["operatorOverrides", "operatorOverrides.approvalStatus"],
                "Route the override through reviewer approval or remove the override before governed workflows consume the record.",
                [
                    new SecurityEvidenceLinkDto(
                        EvidenceKind: "SecurityOperatorOverride",
                        EvidenceId: securityId.ToString(),
                        Route: UiApiRoutes.SecurityMasterOperatorOverrides.Replace("{securityId:guid}", securityId.ToString(), StringComparison.Ordinal),
                        Summary: $"Override approval status is {overrides.ApprovalStatus}.")
                ]));
        }

        if (overrides.ApprovalStatus == SecurityOverrideApprovalStatusDto.Approved
            && (string.IsNullOrWhiteSpace(overrides.ReviewedBy) || overrides.ReviewedAt is null))
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Error,
                "SM_OVERRIDE_SIGNOFF_INCOMPLETE",
                "Operator override sign-off is incomplete",
                "Approved operator overrides must include reviewer identity and reviewed-at timestamp for audit reconstruction.",
                ["operatorOverrides.reviewedBy", "operatorOverrides.reviewedAt"],
                "Capture reviewer sign-off metadata before using this override in governed workflows."));
        }

        if (overrides.AuditTrail.Count == 0)
        {
            issues.Add(SecurityValidationIssueFactory.Create(
                SecurityValidationSeverityDto.Warning,
                "SM_OVERRIDE_AUDIT_TRAIL_MISSING",
                "Operator override audit trail is missing",
                "The override row does not expose immutable audit events for its current values.",
                ["operatorOverrides.auditTrail"],
                "Backfill or migrate override audit events so operator review can reconstruct who changed and approved the values."));
        }

        return issues;
    }

    private static bool HasPricingSource(SecurityProjectionRecord record)
        => HasNonBlankString(record.CommonTerms, "pricingSource")
           || HasNonBlankString(record.AssetSpecificTerms, "pricingSource")
           || HasNestedNonBlankString(record.CommonTerms, "valuationProfile", "pricingSource")
           || HasNestedNonBlankString(record.AssetSpecificTerms, "valuationProfile", "pricingSource");

    private static bool HasAccountingClassification(SecurityProjectionRecord record)
        => HasNonBlankString(record.CommonTerms, "accountingClassification")
           || HasNonBlankString(record.AssetSpecificTerms, "accountingClassification")
           || HasNonBlankString(record.AssetSpecificTerms, "classification")
           || HasNestedNonBlankString(record.AssetSpecificTerms, "accountingClassification", "ledgerCategory")
           || HasNestedNonBlankString(record.CommonTerms, "accountingClassification", "ledgerCategory");

    private static bool HasNonBlankString(JsonElement element, string propertyName)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(propertyName, out var property)
           && property.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(property.GetString());

    private static bool HasNestedNonBlankString(JsonElement element, string objectName, string propertyName)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(objectName, out var nested)
           && nested.ValueKind == JsonValueKind.Object
           && HasNonBlankString(nested, propertyName);

    private static string? TryGetJsonString(JsonElement element, string propertyName)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(propertyName, out var property)
           && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool TryGetJsonDateTimeOffset(JsonElement element, string propertyName, out DateTimeOffset value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object
               && element.TryGetProperty(propertyName, out var property)
               && property.ValueKind == JsonValueKind.String
               && DateTimeOffset.TryParse(property.GetString(), out value);
    }

    private static bool TryGetJsonInt(JsonElement element, string propertyName, out int value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value))
        {
            return true;
        }

        return property.ValueKind == JsonValueKind.String && int.TryParse(property.GetString(), out value);
    }

    private static bool IsActive(SecurityIdentifierDto identifier, DateTimeOffset asOf)
        => identifier.ValidFrom <= asOf
           && (!identifier.ValidTo.HasValue || identifier.ValidTo.Value > asOf);

    private static string IdentifierKey(SecurityIdentifierDto identifier, bool includeProvider)
    {
        var normalizedValue = SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(identifier);
        if (!includeProvider)
        {
            return $"{identifier.Kind}|{normalizedValue}";
        }

        return $"{identifier.Kind}|{normalizedValue}|{SecurityIdentifierNormalizer.GetOrComputeNormalizedProvider(identifier)}";
    }

    private static bool RequiresCanonicalNormalizationWarning(SecurityIdentifierKind kind)
        => kind is SecurityIdentifierKind.Isin
            or SecurityIdentifierKind.Cusip
            or SecurityIdentifierKind.Sedol
            or SecurityIdentifierKind.OccOptionSymbol
            or SecurityIdentifierKind.Lei
            or SecurityIdentifierKind.Wkn
            or SecurityIdentifierKind.Valoren
            or SecurityIdentifierKind.Cik
            or SecurityIdentifierKind.LoanX
            or SecurityIdentifierKind.Clip
            or SecurityIdentifierKind.Uti
            or SecurityIdentifierKind.Upi
            or SecurityIdentifierKind.MarkitRedEntity
            or SecurityIdentifierKind.MarkitRedPair;

    private static SecurityValidationReportDto BuildReport(
        Guid? securityId,
        string scope,
        DateTimeOffset evaluatedAtUtc,
        IReadOnlyList<SecurityValidationIssueDto> issues)
    {
        var orderedIssues = issues
            .OrderByDescending(static issue => issue.Severity)
            .ThenBy(static issue => issue.Code, StringComparer.Ordinal)
            .ThenBy(static issue => issue.Title, StringComparer.Ordinal)
            .ToArray();

        var criticalCount = orderedIssues.Count(static issue => issue.Severity == SecurityValidationSeverityDto.Critical);
        var errorCount = orderedIssues.Count(static issue => issue.Severity == SecurityValidationSeverityDto.Error);

        return new SecurityValidationReportDto(
            SecurityId: securityId,
            Scope: scope,
            EvaluatedAtUtc: evaluatedAtUtc,
            HasBlockingIssues: criticalCount + errorCount > 0,
            CriticalIssueCount: criticalCount,
            ErrorIssueCount: errorCount,
            Issues: orderedIssues);
    }
}

/// <summary>
/// Returns blocking validation reports when the Security Master validation service is unavailable.
/// </summary>
public sealed class NullSecurityValidationService : ISecurityValidationService
{
    public Task<SecurityValidationReportDto> ValidateSecurityAsync(Guid securityId, CancellationToken ct = default)
        => Task.FromResult(BuildUnavailableReport(securityId));

    public Task<SecurityValidationReportDto> ValidateUniverseAsync(CancellationToken ct = default)
        => Task.FromResult(BuildUnavailableReport(null));

    public SecurityValidationReportDto ValidateRecord(
        SecurityProjectionRecord record,
        IReadOnlyList<SecurityProjectionRecord> universe,
        DateTimeOffset? evaluatedAtUtc = null)
        => BuildUnavailableReport(record.SecurityId, evaluatedAtUtc);

    private static SecurityValidationReportDto BuildUnavailableReport(Guid? securityId, DateTimeOffset? evaluatedAtUtc = null)
    {
        var evaluatedAt = evaluatedAtUtc ?? DateTimeOffset.UtcNow;
        return new SecurityValidationReportDto(
            SecurityId: securityId,
            Scope: securityId.HasValue ? "Security" : "Universe",
            EvaluatedAtUtc: evaluatedAt,
            HasBlockingIssues: true,
            CriticalIssueCount: 1,
            ErrorIssueCount: 0,
            Issues:
            [
                SecurityValidationIssueFactory.Create(
                    SecurityValidationSeverityDto.Critical,
                    "SM_SECURITY_MASTER_UNCONFIGURED",
                    "Security Master is not configured",
                    "Security Master validation requires the runtime-backed Security Master store.",
                    ["securityMaster"],
                    "Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING and rerun validation.")
            ]);
    }
}
