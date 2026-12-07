using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Builds a <c>meridian.security-master-exchange</c> v1 package from the Security Master projections.
/// Read-only: it loads projections and writes nothing.
/// </summary>
/// <remarks>
/// The importable <see cref="SecurityMasterExchangePackage.Securities"/> section is limited to what the
/// governed JSON import reproduces faithfully. The importer restamps identifier validity, drops
/// providers and always creates active securities, so expired and not-yet-valid identifiers,
/// provider-scoped identifiers, aliases and inactive securities are kept out of that section and
/// reported as omissions; every one of them still travels in the crosswalk.
/// </remarks>
public sealed class SecurityMasterExchangeExporter
{
    private readonly ISecurityMasterStore _store;

    public SecurityMasterExchangeExporter(ISecurityMasterStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<SecurityMasterExchangePackage> ExportAsync(
        string actor,
        bool includeInactive = false,
        DateTimeOffset? asOfUtc = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var exportedAt = DateTimeOffset.UtcNow;
        var asOf = asOfUtc ?? exportedAt;
        var projections = includeInactive
            ? await _store.LoadAllAsync(ct).ConfigureAwait(false)
            : await _store.LoadActiveAsync(ct).ConfigureAwait(false);

        var securities = new List<CreateSecurityRequest>();
        var crosswalk = new List<SecurityMasterCrosswalkEntry>();
        var omissions = new List<SecurityMasterExchangeOmission>();
        foreach (var projection in projections.OrderBy(static p => p.SecurityId))
        {
            ct.ThrowIfCancellationRequested();
            var isActive = projection.Status == SecurityStatusDto.Active;
            if (!includeInactive && !isActive)
                continue;

            var carried = new List<SecurityIdentifierDto>();
            var identifierEntries = new List<SecurityMasterCrosswalkEntry>();
            foreach (var identifier in projection.Identifiers
                         .OrderBy(static i => i.Kind)
                         .ThenBy(static i => i.Value, StringComparer.Ordinal)
                         .ThenBy(static i => i.ValidFrom))
            {
                var current = IsCurrent(identifier.ValidFrom, identifier.ValidTo, asOf);
                var omission = isActive ? IdentifierOmission(identifier, current) : null;
                var importable = isActive && omission is null;
                if (importable)
                {
                    carried.Add(new SecurityIdentifierDto(
                        identifier.Kind, identifier.Value, identifier.IsPrimary, identifier.ValidFrom));
                }
                else if (omission is not null)
                {
                    omissions.Add(new(projection.SecurityId, omission.Value.Code,
                        $"{identifier.Kind}:{identifier.Value}", omission.Value.Detail, CarriedInCrosswalk: true));
                }

                identifierEntries.Add(new(projection.SecurityId, SecurityMasterCrosswalkSource.Identifier,
                    identifier.Kind.ToString(), identifier.Value, identifier.Provider, identifier.IsPrimary,
                    identifier.ValidFrom, identifier.ValidTo, current, importable));
            }

            // An identifier travels with the security only if the security itself is exported; a
            // security that cannot be created keeps all of its identities in the crosswalk alone.
            var securityExported = isActive && carried.Any(static identifier => identifier.IsPrimary);
            crosswalk.AddRange(securityExported
                ? identifierEntries
                : identifierEntries.Select(static entry => entry with { CarriedInSecurities = false }));

            foreach (var alias in projection.Aliases
                         .OrderBy(static a => a.AliasKind, StringComparer.Ordinal)
                         .ThenBy(static a => a.AliasValue, StringComparer.Ordinal)
                         .ThenBy(static a => a.AliasId))
            {
                crosswalk.Add(new(projection.SecurityId, SecurityMasterCrosswalkSource.Alias,
                    alias.AliasKind, alias.AliasValue, alias.Provider, IsPrimary: false,
                    alias.ValidFrom, alias.ValidTo, alias.IsEnabled && IsCurrent(alias.ValidFrom, alias.ValidTo, asOf),
                    CarriedInSecurities: false));
                if (isActive)
                {
                    omissions.Add(new(projection.SecurityId, SecurityMasterExchangeOmissionCodes.AliasNotImportable,
                        $"alias {alias.AliasKind}:{alias.AliasValue}",
                        "Aliases are not part of a security create; re-establish them on the receiver from the crosswalk.",
                        CarriedInCrosswalk: true));
                }
            }

            if (!isActive)
            {
                omissions.Add(new(projection.SecurityId, SecurityMasterExchangeOmissionCodes.SecurityInactive,
                    "status", $"The security is {projection.Status}; an import would create it as active, so it is crosswalk-only.",
                    CarriedInCrosswalk: true));
                continue;
            }

            if (!carried.Any(static identifier => identifier.IsPrimary))
            {
                omissions.Add(new(projection.SecurityId, SecurityMasterExchangeOmissionCodes.NoCurrentPrimaryIdentifier,
                    $"{projection.PrimaryIdentifierKind}:{projection.PrimaryIdentifierValue}",
                    "No currently valid, importable identifier is primary, so the security cannot be created from this package.",
                    CarriedInCrosswalk: true));
                continue;
            }

            securities.Add(new CreateSecurityRequest(
                projection.SecurityId,
                projection.AssetClass,
                projection.CommonTerms.Clone(),
                projection.AssetSpecificTerms.Clone(),
                carried,
                projection.EffectiveFrom,
                SecurityMasterExchangeSchema.ExportSourceSystem,
                actor,
                projection.SecurityId.ToString("D"),
                $"Exported from Security Master version {projection.Version}"));
        }

        var controlTotals = projections
            .Where(p => includeInactive || p.Status == SecurityStatusDto.Active)
            .GroupBy(static p => (p.AssetClass, Currency: p.Currency.ToUpperInvariant(), Status: p.Status.ToString()))
            .Select(static group => new SecurityMasterExchangeControlTotal(group.Key.AssetClass, group.Key.Currency, group.Key.Status, group.Count()))
            .OrderBy(static t => t.AssetClass, StringComparer.Ordinal)
            .ThenBy(static t => t.Currency, StringComparer.Ordinal)
            .ThenBy(static t => t.Status, StringComparer.Ordinal)
            .ToArray();

        var scope = new SecurityMasterExchangeScope(asOf, includeInactive,
            projections.Count(p => includeInactive || p.Status == SecurityStatusDto.Active));
        var notes = PackageNotes;
        var hash = ComputeContentHash(scope, securities, crosswalk, omissions, controlTotals, notes);
        return new SecurityMasterExchangePackage(
            SecurityMasterExchangeSchema.Id,
            SecurityMasterExchangeSchema.CurrentVersion,
            exportedAt,
            scope,
            hash,
            securities,
            crosswalk,
            omissions,
            controlTotals,
            notes);
    }

    /// <summary>Package-wide limitations every receiver should know before importing.</summary>
    public static IReadOnlyList<string> PackageNotes { get; } =
    [
        "Importing restamps every identifier as valid from the import time and records the importing operator and source; the original validity windows and providers are retained in the crosswalk.",
        "Only the current version of each security is exported; revision history, field provenance, conflicts and governed drafts stay with the exporting installation.",
        "Security ids are preserved, so a JSON import creates each security under the same Meridian identity it had at the source.",
        "Importing never amends an existing security: a security whose terms differ on the receiver is reported for a governed amendment instead."
    ];

    internal static bool IsCurrent(DateTimeOffset validFrom, DateTimeOffset? validTo, DateTimeOffset asOf)
        => validFrom <= asOf && (validTo is null || validTo > asOf);

    private static (string Code, string Detail)? IdentifierOmission(SecurityIdentifierDto identifier, bool current)
    {
        if (identifier.Kind == SecurityIdentifierKind.Unknown)
            return (SecurityMasterExchangeOmissionCodes.IdentifierUnknownKind, "This build does not recognise the identifier kind.");
        if (SecurityIdentifierNormalizer.IsProviderScoped(identifier.Kind))
            return (SecurityMasterExchangeOmissionCodes.IdentifierProviderScoped,
                $"Provider-scoped identifier (provider '{identifier.Provider ?? "unspecified"}'); the importer discards providers, which would change its identity.");
        if (!current)
            return (SecurityMasterExchangeOmissionCodes.IdentifierNotCurrent,
                identifier.ValidTo is { } validTo
                    ? $"Valid {identifier.ValidFrom:O} to {validTo:O}; importing would restamp it as currently valid."
                    : $"Valid from {identifier.ValidFrom:O}, after the export as-of; importing would make it valid early.");
        return null;
    }

    /// <summary>SHA-256 (lower-case hex) over the canonical serialization of every content section.</summary>
    public static string ComputeContentHash(SecurityMasterExchangePackage package)
        => ComputeContentHash(package.Scope, package.Securities, package.Crosswalk, package.Omissions, package.ControlTotals, package.Notes);

    private static string ComputeContentHash(
        SecurityMasterExchangeScope scope,
        IReadOnlyList<CreateSecurityRequest> securities,
        IReadOnlyList<SecurityMasterCrosswalkEntry> crosswalk,
        IReadOnlyList<SecurityMasterExchangeOmission> omissions,
        IReadOnlyList<SecurityMasterExchangeControlTotal> controlTotals,
        IReadOnlyList<string> notes)
    {
        var content = new SecurityMasterExchangeHashedContent(scope, securities, crosswalk, omissions, controlTotals, notes);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(content, SecurityMasterExchangeJsonContext.Default.SecurityMasterExchangeHashedContent);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}

/// <summary>The hashed sections of a package, in a fixed order.</summary>
internal sealed record SecurityMasterExchangeHashedContent(
    SecurityMasterExchangeScope Scope,
    IReadOnlyList<CreateSecurityRequest> Securities,
    IReadOnlyList<SecurityMasterCrosswalkEntry> Crosswalk,
    IReadOnlyList<SecurityMasterExchangeOmission> Omissions,
    IReadOnlyList<SecurityMasterExchangeControlTotal> ControlTotals,
    IReadOnlyList<string> Notes);

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(SecurityMasterExchangePackage))]
[JsonSerializable(typeof(SecurityMasterExchangeHashedContent))]
[JsonSerializable(typeof(SecurityMasterExchangeReconciliation))]
internal sealed partial class SecurityMasterExchangeJsonContext : JsonSerializerContext;
