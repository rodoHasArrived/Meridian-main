using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Identity of the Security Master reference-data exchange package: a portable, versioned JSON
/// document that carries instrument definitions from one Meridian installation (or any producer that
/// writes this contract) to another, together with the full identifier crosswalk and an explicit
/// account of everything the importable part cannot represent.
/// </summary>
public static class SecurityMasterExchangeSchema
{
    /// <summary>Schema identifier written to <see cref="SecurityMasterExchangePackage.Schema"/>.</summary>
    public const string Id = "meridian.security-master-exchange";

    /// <summary>The only version this build writes and reads.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Source-system label stamped on exported create requests (the importer restamps it).</summary>
    public const string ExportSourceSystem = "meridian.security-master-exchange";
}

/// <summary>
/// Where a crosswalk entry came from on the exporting installation.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityMasterCrosswalkSource>))]
public enum SecurityMasterCrosswalkSource
{
    /// <summary>An identifier recorded on the security itself.</summary>
    Identifier,

    /// <summary>An operator- or provider-maintained alias.</summary>
    Alias
}

/// <summary>
/// One external identity of one security, with its namespace, validity window and provider scope as
/// held by the exporting installation. The crosswalk is complete: it keeps the expired,
/// provider-scoped and alias identities the importable <see cref="SecurityMasterExchangePackage.Securities"/>
/// section deliberately leaves out.
/// </summary>
/// <param name="SecurityId">The exporting installation's security id.</param>
/// <param name="Source">Identifier or alias.</param>
/// <param name="Namespace">Identifier kind (for example <c>Isin</c>) or alias kind.</param>
/// <param name="Value">The external identifier as recorded.</param>
/// <param name="Provider">The provider that scopes or reported the value, when recorded.</param>
/// <param name="IsPrimary">Whether this is the security's primary identifier.</param>
/// <param name="ValidFrom">Start of validity.</param>
/// <param name="ValidTo">End of validity; null while open.</param>
/// <param name="IsCurrent">Valid at the export as-of time (and, for aliases, enabled).</param>
/// <param name="CarriedInSecurities">Whether the identifier also travels in the importable section.</param>
public sealed record SecurityMasterCrosswalkEntry(
    Guid SecurityId,
    SecurityMasterCrosswalkSource Source,
    string Namespace,
    string Value,
    string? Provider,
    bool IsPrimary,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    bool IsCurrent,
    bool CarriedInSecurities);

/// <summary>
/// One item the importable section does not carry, and why. Omissions are reported per security and
/// per field so a receiving system never has to infer what was dropped.
/// </summary>
/// <param name="SecurityId">The affected security.</param>
/// <param name="Code">Stable omission code; see <see cref="SecurityMasterExchangeOmissionCodes"/>.</param>
/// <param name="Field">The identifier, alias or field concerned.</param>
/// <param name="Detail">Plain-language reason.</param>
/// <param name="CarriedInCrosswalk">Whether the omitted identity is still present in the crosswalk.</param>
public sealed record SecurityMasterExchangeOmission(
    Guid SecurityId,
    string Code,
    string Field,
    string Detail,
    bool CarriedInCrosswalk);

/// <summary>Stable codes for <see cref="SecurityMasterExchangeOmission.Code"/>.</summary>
public static class SecurityMasterExchangeOmissionCodes
{
    /// <summary>The security is inactive; importing a create would make it active, so it is not importable.</summary>
    public const string SecurityInactive = "security-inactive";

    /// <summary>No currently valid, importable identifier is primary, so the security cannot be created.</summary>
    public const string NoCurrentPrimaryIdentifier = "no-current-primary-identifier";

    /// <summary>
    /// The identifier is expired or not yet valid. The importer restamps every identifier as valid from
    /// import time, so carrying it would reactivate a retired identity.
    /// </summary>
    public const string IdentifierNotCurrent = "identifier-not-current";

    /// <summary>The identifier is provider-scoped; the importer discards the provider, which would change its identity.</summary>
    public const string IdentifierProviderScoped = "identifier-provider-scoped";

    /// <summary>The identifier kind is not recognised by this build and is never re-persisted.</summary>
    public const string IdentifierUnknownKind = "identifier-unknown-kind";

    /// <summary>Aliases are not part of a create request; they travel only in the crosswalk.</summary>
    public const string AliasNotImportable = "alias-not-importable";

    /// <summary>A CSV rendering cannot carry the field (asset-specific terms, extra identifiers, non-ticker primary).</summary>
    public const string CsvNotRepresentable = "csv-not-representable";

    /// <summary>A text value begins with a spreadsheet formula trigger; CSV renderings leave the row out rather than alter it.</summary>
    public const string CsvFormulaText = "csv-formula-text";
}

/// <summary>
/// Count of exported securities for one asset class, native currency and status. Currencies are never
/// combined, so a package with USD and EUR instruments reports them on separate rows.
/// </summary>
public sealed record SecurityMasterExchangeControlTotal(
    string AssetClass,
    string Currency,
    string Status,
    int Count);

/// <summary>What the export selected.</summary>
/// <param name="AsOfUtc">The instant identifier currency was evaluated at.</param>
/// <param name="IncludeInactive">Whether inactive securities were included (crosswalk and omissions only).</param>
/// <param name="SecuritiesInScope">Securities the export read, active and (when included) inactive.</param>
public sealed record SecurityMasterExchangeScope(
    DateTimeOffset AsOfUtc,
    bool IncludeInactive,
    int SecuritiesInScope);

/// <summary>
/// The <c>meridian.security-master-exchange</c> v1 package. <see cref="Securities"/> is exactly the
/// list the existing Security Master JSON import accepts, so the package can be imported, planned or
/// reconciled through the governed import path; <see cref="ContentSha256"/> lets the receiver detect
/// alteration before anything is planned or imported.
/// </summary>
public sealed record SecurityMasterExchangePackage(
    string Schema,
    int SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    SecurityMasterExchangeScope Scope,
    string ContentSha256,
    IReadOnlyList<CreateSecurityRequest> Securities,
    IReadOnlyList<SecurityMasterCrosswalkEntry> Crosswalk,
    IReadOnlyList<SecurityMasterExchangeOmission> Omissions,
    IReadOnlyList<SecurityMasterExchangeControlTotal> ControlTotals,
    IReadOnlyList<string> Notes);

/// <summary>Body of the read-only reconcile request.</summary>
/// <param name="PackageContent">The package JSON exactly as received.</param>
public sealed record SecurityMasterExchangeReconcileRequest(string PackageContent);

/// <summary>How one exported security compares with the receiving Security Master.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityMasterExchangeOutcome>))]
public enum SecurityMasterExchangeOutcome
{
    /// <summary>Same security id, same asset class and terms, every exported identifier held, active.</summary>
    Matched,

    /// <summary>Same security id but at least one field, identifier or status differs.</summary>
    Differs,

    /// <summary>
    /// The security id is absent, but the exported identifiers resolve to exactly one other security:
    /// the instrument exists under a different Meridian identity.
    /// </summary>
    MatchedUnderDifferentId,

    /// <summary>The exported identifiers resolve to more than one receiving security; nothing is picked.</summary>
    Ambiguous,

    /// <summary>Neither the security id nor any exported identifier is known to the receiver.</summary>
    Missing,

    /// <summary>A receiving identity claim exists but its projection could not be read.</summary>
    ProjectionUnavailable
}

/// <summary>One reconciled security.</summary>
public sealed record SecurityMasterExchangeReconciliationRow(
    Guid SourceSecurityId,
    string? PrimaryIdentifier,
    SecurityMasterExchangeOutcome Outcome,
    Guid? DestinationSecurityId,
    IReadOnlyList<Guid> CandidateSecurityIds,
    IReadOnlyList<string> DifferingFields,
    IReadOnlyList<string> MissingIdentifiers);

/// <summary>
/// Source count against the receiving installation's count of the same securities for one asset class
/// and currency. The destination side counts only securities that were found (matched or differing),
/// using the destination's own asset class and currency, so a currency change shows up as a difference
/// on both rows rather than cancelling out.
/// </summary>
public sealed record SecurityMasterExchangeControlTotalComparison(
    string AssetClass,
    string Currency,
    int SourceCount,
    int DestinationCount)
{
    public bool Agrees => SourceCount == DestinationCount;
}

/// <summary>Read-only comparison of a package with the receiving Security Master.</summary>
public sealed record SecurityMasterExchangeReconciliation(
    DateTimeOffset ReconciledAtUtc,
    string PackageContentSha256,
    int SecuritiesCompared,
    IReadOnlyDictionary<SecurityMasterExchangeOutcome, int> OutcomeCounts,
    IReadOnlyList<SecurityMasterExchangeReconciliationRow> Rows,
    IReadOnlyList<SecurityMasterExchangeControlTotalComparison> ControlTotals,
    int OmissionsCarried)
{
    /// <summary>
    /// True only when every compared security matched and every control total agrees. Matching counts
    /// alone never make a migration complete.
    /// </summary>
    public bool IsComplete
        => Rows.All(static row => row.Outcome == SecurityMasterExchangeOutcome.Matched)
           && ControlTotals.All(static total => total.Agrees);
}
